using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WinRT.Interop;

namespace ScreenRec
{
    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [ComVisible(true)]
    public interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] Guid iid);
    }

    public partial class MainWindow : Window
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;

        // --- Общие поля ---
        private AppSettings _settings = new AppSettings();

        // --- Поля захвата ---
        private Direct3D11CaptureFramePool? _framePool;
        private GraphicsCaptureSession? _session;
        private ID3D11Device? _nativeDevice;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _winrtDevice;
        private GraphicsCaptureItem? _captureItem;
        private StagingTextureHelper? _stagingHelper;
        private int _frameCount = 0;
        private bool _isRecording = false;

        // --- Media Foundation (видео) ---
        private IMFSinkWriter? _sinkWriter;
        private int _streamIndex = -1;
        private long _frameDuration = 10_000_000 / 30;
        private string? _outputFilePath;
        private int _videoWidth;
        private int _videoHeight;
        private int _encodedWidth;
        private int _encodedHeight;
        private long _recordedFrameCount = 0;

        // --- Аудио ---
        private const int AUDIO_SAMPLE_RATE = 48000;
        private const int AUDIO_CHANNELS = 2;
        private const int AUDIO_BYTES_PER_SECOND = 192000;

        private WasapiCapture? _micCapture;
        private WasapiLoopbackCapture? _systemCapture;
        private BufferedWaveProvider? _micNativeBuffer;
        private BufferedWaveProvider? _systemNativeBuffer;
        private MediaFoundationResampler? _micResampler;
        private MediaFoundationResampler? _systemResampler;

        // --- Аудио-конвейер: отдельная очередь и поток для записи в MF ---
        private Thread? _audioCaptureThread;   // читает из ресемплера → кладёт в очередь
        private Thread? _audioWriterThread;    // читает из очереди → пишет в SinkWriter
        private ConcurrentQueue<byte[]> _audioQueue = new();
        private volatile bool _audioPumpRunning = false;
        private int _audioStreamIndex = -1;
        private long _audioSampleCount = 0;

        // --- Флаги ---
        private bool _mfInitialized = false;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                MediaFactory.MFStartup();
                _mfInitialized = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка инициализации Media Foundation: {ex.Message}");
                return;
            }

            await StartPreview();
        }

        // --- Предпросмотр ---

        private async System.Threading.Tasks.Task StartPreview()
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                MessageBox.Show("Захват экрана не поддерживается.");
                return;
            }

            var creationFlags = DeviceCreationFlags.BgraSupport;
            var result = D3D11.D3D11CreateDevice(
                null, Vortice.Direct3D.DriverType.Hardware,
                creationFlags, null, out _nativeDevice);

            if (result.Failure || _nativeDevice == null)
            {
                result = D3D11.D3D11CreateDevice(
                    null, Vortice.Direct3D.DriverType.Warp,
                    creationFlags, null, out _nativeDevice);

                if (result.Failure || _nativeDevice == null)
                {
                    MessageBox.Show("Не удалось создать устройство Direct3D11.");
                    return;
                }
            }

            using (var dxgiDevice = _nativeDevice.QueryInterface<IDXGIDevice>())
            {
                _winrtDevice = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice);
            }

            POINT pt = new POINT { X = 0, Y = 0 };
            IntPtr monitorHandle = MonitorFromPoint(pt, MONITOR_DEFAULTTOPRIMARY);
            _captureItem = CreateItemForMonitor(monitorHandle);

            if (_captureItem == null)
            {
                StatusText.Text = "Не удалось получить элемент захвата";
                return;
            }

            _framePool = Direct3D11CaptureFramePool.Create(
                _winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _captureItem.Size);

            _framePool.FrameArrived += OnFrameArrived;

            _session = _framePool.CreateCaptureSession(_captureItem);
            _session.StartCapture();

            try { _session.IsBorderRequired = false; } catch { }

            StatusText.Text = "Предпросмотр активен";
        }

        private void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            var settingsWindow = new SettingsWindow(_settings) { Owner = this };

            if (settingsWindow.ShowDialog() == true)
            {
                _settings = settingsWindow.Result;
                StatusText.Text = $"Настройки обновлены. Звук: {_settings.AudioMode}";
            }
        }

        // --- Управление записью ---

        private void RecordBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecording)
                StopRecording();
            else
                StartRecording();
        }

        private void StartRecording()
        {
            if (_stagingHelper == null)
            {
                MessageBox.Show("Предпросмотр ещё не готов.");
                return;
            }

            try
            {
                // 1. Путь
                string videoFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    "ScreenRec");
                Directory.CreateDirectory(videoFolder);
                string fileName = $"recording_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4";
                _outputFilePath = Path.Combine(videoFolder, fileName);

                // 2. Размеры
                _videoWidth = _stagingHelper.Width;
                _videoHeight = _stagingHelper.Height;
                _encodedWidth = Math.Min(_videoWidth, 1920) & ~1;
                _encodedHeight = Math.Min(_videoHeight, 1080) & ~1;

                // 3. SinkWriter
                using (var attributes = MediaFactory.MFCreateAttributes(1))
                {
                    attributes.Set(MediaFoundationAttributes.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                    _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(_outputFilePath, null, attributes);
                }

                // ============================================================
                // ШАГ A: AddStream
                // ============================================================

                // A.1: Видео-поток
                using (var mediaTypeOut = MediaFactory.MFCreateMediaType())
                {
                    mediaTypeOut.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.AvgBitrate, 8_000_000);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                    MediaFactory.MFSetAttributeSize(mediaTypeOut, MediaTypeAttributeKeys.FrameSize, (uint)_encodedWidth, (uint)_encodedHeight);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.FrameRate, 30, 1);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);

                    try { mediaTypeOut.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)100); }
                    catch { }

                    _streamIndex = _sinkWriter.AddStream(mediaTypeOut);
                }

                // A.2: Аудио-поток (AAC)
                bool needAudio = _settings.AudioMode != AudioMode.None;

                if (needAudio)
                {
                    using (var audioTypeOut = MediaFactory.MFCreateMediaType())
                    {
                        audioTypeOut.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
                        audioTypeOut.Set(MediaTypeAttributeKeys.Subtype, new Guid("00001610-0000-0010-8000-00AA00389B71"));
                        audioTypeOut.Set(MediaTypeAttributeKeys.AudioNumChannels, AUDIO_CHANNELS);
                        audioTypeOut.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, AUDIO_SAMPLE_RATE);
                        audioTypeOut.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16);
                        audioTypeOut.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, 24000);
                        audioTypeOut.Set(MediaTypeAttributeKeys.AllSamplesIndependent, 0);

                        _audioStreamIndex = _sinkWriter.AddStream(audioTypeOut);
                    }
                }

                // ============================================================
                // ШАГ B: SetInputMediaType
                // ============================================================

                // B.1: Видео входной тип
                using (var mediaTypeIn = MediaFactory.MFCreateMediaType())
                {
                    mediaTypeIn.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mediaTypeIn.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Argb32);
                    mediaTypeIn.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                    MediaFactory.MFSetAttributeSize(mediaTypeIn, MediaTypeAttributeKeys.FrameSize, (uint)_videoWidth, (uint)_videoHeight);
                    MediaFactory.MFSetAttributeRatio(mediaTypeIn, MediaTypeAttributeKeys.FrameRate, 30, 1);
                    MediaFactory.MFSetAttributeRatio(mediaTypeIn, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);
                    mediaTypeIn.Set(MediaTypeAttributeKeys.DefaultStride, _videoWidth * 4);

                    _sinkWriter.SetInputMediaType(_streamIndex, mediaTypeIn, null);
                }

                // B.2: Аудио входной тип — PCM 16-bit
                if (needAudio)
                {
                    using (var audioTypeIn = MediaFactory.MFCreateMediaType())
                    {
                        audioTypeIn.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
                        audioTypeIn.Set(MediaTypeAttributeKeys.Subtype, new Guid("00000001-0000-0010-8000-00AA00389B71"));
                        audioTypeIn.Set(MediaTypeAttributeKeys.AudioNumChannels, AUDIO_CHANNELS);
                        audioTypeIn.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, AUDIO_SAMPLE_RATE);
                        audioTypeIn.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16);
                        audioTypeIn.Set(MediaTypeAttributeKeys.AudioBlockAlignment, 4);
                        audioTypeIn.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, AUDIO_BYTES_PER_SECOND);
                        audioTypeIn.Set(MediaTypeAttributeKeys.AllSamplesIndependent, 1);

                        _sinkWriter.SetInputMediaType(_audioStreamIndex, audioTypeIn, null);
                    }

                    _audioSampleCount = 0;
                    StartAudioCapture();
                }

                // ============================================================
                // ШАГ C: Запуск
                // ============================================================

                _sinkWriter.BeginWriting();
                _recordedFrameCount = 0;

                _isRecording = true;
                RecordBtn.Content = "Остановить запись";
                StatusText.Text = $"● Запись в {fileName}";

                if (_session != null)
                {
                    try { _session.IsBorderRequired = true; } catch { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Ошибка инициализации записи: {ex.Message}\n\n" +
                    $"Разрешение: {_videoWidth}x{_videoHeight} -> {_encodedWidth}x{_encodedHeight}\n\n" +
                    $"{ex.StackTrace}");

                CleanupAudio();
                CleanupSinkWriter();
                _isRecording = false;
            }
        }

        // --- Захват аудио с разделением на два потока (читатель + писатель) ---

        private void StartAudioCapture()
        {
            bool useMic = _settings.AudioMode == AudioMode.Microphone || _settings.AudioMode == AudioMode.Both;
            bool useSystem = _settings.AudioMode == AudioMode.System || _settings.AudioMode == AudioMode.Both;

            var targetFormat = new WaveFormat(AUDIO_SAMPLE_RATE, 16, AUDIO_CHANNELS);

            _audioQueue = new ConcurrentQueue<byte[]>();

            if (useMic)
            {
                _micCapture = new WasapiCapture();
                var nativeFormat = _micCapture.WaveFormat;

                System.Diagnostics.Debug.WriteLine($"Микрофон: {nativeFormat.SampleRate} Гц, " +
                    $"{nativeFormat.BitsPerSample} бит, {nativeFormat.Channels} каналов, {nativeFormat.Encoding}");

                _micNativeBuffer = new BufferedWaveProvider(nativeFormat, TimeSpan.FromMilliseconds(300))
                {
                    ReadFully = false,
                    DiscardOnBufferOverflow = true
                };

                _micResampler = new MediaFoundationResampler(_micNativeBuffer, targetFormat)
                {
                    ResamplerQuality = 20
                };

                _micCapture.DataAvailable += (s, a) =>
                {
                    if (a.BytesRecorded > 0)
                    {
                        try { _micNativeBuffer.AddSamples(a.Buffer, 0, a.BytesRecorded); }
                        catch { }
                    }
                };

                _micCapture.StartRecording();
            }
            else if (useSystem)
            {
                _systemCapture = new WasapiLoopbackCapture();
                var nativeFormat = _systemCapture.WaveFormat;

                System.Diagnostics.Debug.WriteLine($"Система: {nativeFormat.SampleRate} Гц, " +
                    $"{nativeFormat.BitsPerSample} бит, {nativeFormat.Channels} каналов, {nativeFormat.Encoding}");

                _systemNativeBuffer = new BufferedWaveProvider(nativeFormat, TimeSpan.FromMilliseconds(300))
                {
                    ReadFully = false,
                    DiscardOnBufferOverflow = true
                };

                _systemResampler = new MediaFoundationResampler(_systemNativeBuffer, targetFormat)
                {
                    ResamplerQuality = 20
                };

                _systemCapture.DataAvailable += (s, a) =>
                {
                    if (a.BytesRecorded > 0)
                    {
                        try { _systemNativeBuffer.AddSamples(a.Buffer, 0, a.BytesRecorded); }
                        catch { }
                    }
                };

                _systemCapture.StartRecording();
            }

            // Поток-читатель: забирает данные из ресемплера и складывает в очередь
            _audioPumpRunning = true;
            _audioCaptureThread = new Thread(AudioCaptureLoop) { IsBackground = true, Name = "AudioCapture" };
            _audioCaptureThread.Start();

            // Поток-писатель: забирает данные из очереди и пишет в SinkWriter
            _audioWriterThread = new Thread(AudioWriterLoop) { IsBackground = true, Name = "AudioWriter" };
            _audioWriterThread.Start();
        }

        private void AudioCaptureLoop()
        {
            // Читаем блоками по ~50 мс (9600 байт при 48 кГц / 16 бит / стерео)
            var readBuffer = new byte[9600];

            while (_audioPumpRunning)
            {
                try
                {
                    if (!_isRecording)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    IWaveProvider? source = _micResampler ?? (IWaveProvider?)_systemResampler;
                    if (source == null) { Thread.Sleep(5); continue; }

                    int bytesRead = source.Read(readBuffer.AsSpan());

                    if (bytesRead > 0)
                    {
                        // Копируем только реально прочитанные байты
                        var chunk = new byte[bytesRead];
                        Buffer.BlockCopy(readBuffer, 0, chunk, 0, bytesRead);

                        // Ограничиваем очередь, чтобы не росла бесконечно
                        if (_audioQueue.Count < 100)
                        {
                            _audioQueue.Enqueue(chunk);
                        }
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Ошибка аудио-читателя: {ex.Message}");
                    Thread.Sleep(5);
                }
            }
        }

        private void AudioWriterLoop()
        {
            while (_audioPumpRunning)
            {
                try
                {
                    if (_sinkWriter == null || _audioStreamIndex < 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    if (_audioQueue.TryDequeue(out var chunk))
                    {
                        WriteAudioBytes(chunk, chunk.Length);
                    }
                    else
                    {
                        // Очередь пуста — короткая пауза, чтобы не жечь CPU
                        Thread.Sleep(1);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Ошибка аудио-писателя: {ex.Message}");
                    Thread.Sleep(5);
                }
            }
        }

        private void WriteAudioBytes(byte[] buffer, int bytesCount)
        {
            if (_sinkWriter == null || _audioStreamIndex < 0 || bytesCount <= 0)
                return;

            using var mediaBuffer = MediaFactory.MFCreateMemoryBuffer(bytesCount);
            mediaBuffer.Lock(out IntPtr destPtr, out _, out _);
            Marshal.Copy(buffer, 0, destPtr, bytesCount);
            mediaBuffer.Unlock();
            mediaBuffer.CurrentLength = bytesCount;

            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(mediaBuffer);

            long sampleDuration = 10_000_000L * bytesCount / AUDIO_BYTES_PER_SECOND;
            sample.SampleTime = _audioSampleCount * sampleDuration;
            sample.SampleDuration = sampleDuration;

            _sinkWriter.WriteSample(_audioStreamIndex, sample);
            _audioSampleCount++;
        }

        private void CleanupAudio()
        {
            _audioPumpRunning = false;

            if (_audioCaptureThread != null)
            {
                try { _audioCaptureThread.Join(500); } catch { }
                _audioCaptureThread = null;
            }

            if (_audioWriterThread != null)
            {
                try { _audioWriterThread.Join(500); } catch { }
                _audioWriterThread = null;
            }

            if (_micCapture != null)
            {
                try { _micCapture.StopRecording(); } catch { }
                try { _micCapture.Dispose(); } catch { }
                _micCapture = null;
            }

            if (_systemCapture != null)
            {
                try { _systemCapture.StopRecording(); } catch { }
                try { _systemCapture.Dispose(); } catch { }
                _systemCapture = null;
            }

            try { _micResampler?.Dispose(); } catch { }
            try { _systemResampler?.Dispose(); } catch { }
            _micResampler = null;
            _systemResampler = null;

            _micNativeBuffer = null;
            _systemNativeBuffer = null;
            _audioQueue = new ConcurrentQueue<byte[]>();
            _audioStreamIndex = -1;
        }

        private void StopRecording()
        {
            if (!_isRecording) return;

            _isRecording = false;
            RecordBtn.Content = "Начать запись";
            StatusText.Text = "Предпросмотр активен";

            if (_session != null)
            {
                try { _session.IsBorderRequired = false; } catch { }
            }

            CleanupAudio();

            try { _sinkWriter?.Finalize(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Ошибка финализации: {ex.Message}"); }

            CleanupSinkWriter();
            StatusText.Text = $"Файл сохранён: {_outputFilePath}";
        }

        private void CleanupSinkWriter()
        {
            try { _sinkWriter?.Dispose(); } catch { }
            _sinkWriter = null;
            _streamIndex = -1;
        }

        // --- Обработка кадров ---

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            _frameCount++;
            var surface = frame.Surface;

            if (_stagingHelper == null ||
                _stagingHelper.Width != frame.ContentSize.Width ||
                _stagingHelper.Height != frame.ContentSize.Height)
            {
                _stagingHelper?.Dispose();
                _stagingHelper = new StagingTextureHelper(
                    _nativeDevice!,
                    frame.ContentSize.Width,
                    frame.ContentSize.Height);
            }

            if (_frameCount % 3 == 0)
            {
                var bitmap = _stagingHelper.CopyToBitmap(surface);
                if (bitmap != null)
                {
                    // BeginInvoke — не блокируем поток захвата, пока UI занят
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        PreviewImage.Source = bitmap;
                        if (!_isRecording)
                            StatusText.Text = $"Предпросмотр — кадров: {_frameCount}";
                    }));
                }
            }

            if (_isRecording && _sinkWriter != null)
            {
                try
                {
                    WriteFrameToSink(surface);
                    _recordedFrameCount++;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Ошибка записи кадра: {ex.Message}");
                }
            }
        }

        private void WriteFrameToSink(Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface)
        {
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            var texturePtr = access.GetInterface(typeof(ID3D11Texture2D).GUID);
            using var texture = new ID3D11Texture2D(texturePtr);

            using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                typeof(ID3D11Texture2D).GUID, texture, 0, false);

            buffer.CurrentLength = buffer.MaxLength;

            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);

            long sampleTime = _frameDuration * _recordedFrameCount;
            sample.SampleTime = sampleTime;
            sample.SampleDuration = _frameDuration;

            _sinkWriter!.WriteSample(_streamIndex, sample);
        }

        private static long PackLong(int high, int low)
        {
            return ((long)high << 32) | (uint)low;
        }

        // --- Закрытие ---

        protected override void OnClosed(EventArgs e)
        {
            if (_isRecording)
                StopRecording();

            CleanupAudio();

            _session?.Dispose();
            _session = null;
            _framePool?.Dispose();
            _framePool = null;
            _stagingHelper?.Dispose();
            _stagingHelper = null;
            _nativeDevice?.Dispose();

            if (_mfInitialized)
            {
                try { MediaFactory.MFShutdown(); } catch { }
            }

            base.OnClosed(e);
        }

        // --- GraphicsCaptureItem для монитора ---

        [ComImport]
        [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [ComVisible(true)]
        public interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        private static readonly Guid GraphicsCaptureItemGuid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

        public static GraphicsCaptureItem? CreateItemForMonitor(IntPtr hmon)
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            Guid iid = GraphicsCaptureItemGuid;
            IntPtr itemPointer = interop.CreateForMonitor(hmon, ref iid);

            if (itemPointer == IntPtr.Zero)
                return null;

            var item = WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPointer);
            Marshal.Release(itemPointer);
            return item;
        }

        // --- D3D11 device interop ---

        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
        private static extern uint CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        private static Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice CreateDirect3D11DeviceFromDXGIDevice(IDXGIDevice dxgiDevice)
        {
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var pUnknown);
            if (hr != 0)
                Marshal.ThrowExceptionForHR((int)hr);

            var device = WinRT.MarshalInterface<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>.FromAbi(pUnknown);
            Marshal.Release(pUnknown);
            return device;
        }
    }

    internal sealed class StagingTextureHelper : IDisposable
    {
        private readonly ID3D11DeviceContext _context;
        private readonly ID3D11Texture2D _stagingTexture;
        private readonly int _stride;

        public int Width { get; }
        public int Height { get; }

        public StagingTextureHelper(ID3D11Device device, int width, int height)
        {
            _context = device.ImmediateContext;
            Width = width;
            Height = height;

            var desc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            };

            _stagingTexture = device.CreateTexture2D(desc);
            _stride = width * 4;
        }

        public BitmapSource? CopyToBitmap(Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface)
        {
            try
            {
                var access = surface.As<IDirect3DDxgiInterfaceAccess>();
                var texturePtr = access.GetInterface(typeof(ID3D11Texture2D).GUID);
                using var sourceTexture = new ID3D11Texture2D(texturePtr);

                _context.CopyResource(_stagingTexture, sourceTexture);

                var mapped = _context.Map(_stagingTexture, 0, MapMode.Read);
                try
                {
                    int bufferSize = _stride * Height;
                    byte[] pixels = new byte[bufferSize];

                    unsafe
                    {
                        fixed (byte* dst = pixels)
                        {
                            Buffer.MemoryCopy(
                                mapped.DataPointer.ToPointer(),
                                dst, bufferSize, bufferSize);
                        }
                    }

                    var bitmap = BitmapSource.Create(
                        Width, Height, 96, 96,
                        PixelFormats.Bgra32, null, pixels, _stride);

                    bitmap.Freeze();
                    return bitmap;
                }
                finally
                {
                    _context.Unmap(_stagingTexture, 0);
                }
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            _stagingTexture?.Dispose();
            _context?.Dispose();
        }
    }
}