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
using System.Windows.Threading;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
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

    [ComImport]
    [Guid("7C39D3B9-9C4E-4A15-9A9A-2D13F0B3F1A3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IGraphicsCaptureSession6
    {
        void put_MinUpdateInterval(TimeSpan value);
        TimeSpan get_MinUpdateInterval();
    }

    internal sealed class VideoFrame
    {
        public ID3D11Texture2D Texture { get; }
        public long SampleTime { get; }
        public long SampleDuration { get; }

        public VideoFrame(ID3D11Texture2D texture, long sampleTime, long sampleDuration)
        {
            Texture = texture;
            SampleTime = sampleTime;
            SampleDuration = sampleDuration;
        }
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

        private AppSettings _settings = new AppSettings();

        // --- Захват ---
        private Direct3D11CaptureFramePool? _framePool;
        private GraphicsCaptureSession? _session;
        private ID3D11Device? _nativeDevice;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _winrtDevice;
        private GraphicsCaptureItem? _captureItem;
        private StagingTextureHelper? _stagingHelper;
        private int _frameCount = 0;
        private bool _isRecording = false;

        // --- Media Foundation ---
        private IMFSinkWriter? _sinkWriter;
        private int _streamIndex = -1;
        private long _frameDuration = 333333;
        private string? _outputFilePath;
        private int _videoWidth;
        private int _videoHeight;
        private int _encodedWidth;
        private int _encodedHeight;

        // --- Секундомер ---
        private System.Diagnostics.Stopwatch _recordingClock = new();
        private long _lastVideoSampleTime = 0;
        private System.Windows.Threading.DispatcherTimer? _timerTick;

        // --- Аудио ---
        private const int AUDIO_SAMPLE_RATE = 48000;
        private const int AUDIO_CHANNELS = 2;
        private const int AUDIO_BYTES_PER_SECOND = 192000;

        private readonly byte[] _silenceChunk = new byte[1920];
        private long _lastAudioSampleTime = 0;
        private long _audioExpectedRealtime = 0;

        private WasapiCapture? _micCapture;
        private WasapiLoopbackCapture? _systemCapture;

        private const int MAX_AUDIO_QUEUE = 50;
        private const int MAX_VIDEO_QUEUE = 20;

        private BlockingCollection<byte[]> _audioQueueMic = new(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
        private BlockingCollection<byte[]> _audioQueueSystem = new(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
        private BlockingCollection<VideoFrame> _videoQueue = new(new ConcurrentQueue<VideoFrame>(), MAX_VIDEO_QUEUE);

        private Thread? _audioWriterThread;
        private Thread? _videoWriterThread;
        private volatile bool _audioPumpRunning = false;
        private volatile bool _videoPumpRunning = false;
        private volatile bool _isFinalizing = false;
        private int _audioStreamIndex = -1;

        private int _captureFpsCounter = 0;
        private System.Diagnostics.Stopwatch _captureFpsClock = System.Diagnostics.Stopwatch.StartNew();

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

            _timerTick = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _timerTick.Tick += TimerTick_Tick;

            await StartPreview();
        }

        private void TimerTick_Tick(object? sender, EventArgs e)
        {
            if (_isRecording)
            {
                var elapsed = _recordingClock.Elapsed;
                TimerText.Text = $"● {elapsed:mm\\:ss}";
            }
            else
            {
                TimerText.Text = "";
            }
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
                10,
                _captureItem.Size);

            _framePool.FrameArrived += OnFrameArrived;

            _session = _framePool.CreateCaptureSession(_captureItem);

            try
            {
                var sessionPtr = Marshal.GetIUnknownForObject(_session);
                var iid = new Guid("7C39D3B9-9C4E-4A15-9A9A-2D13F0B3F1A3");
                var hr = Marshal.QueryInterface(sessionPtr, ref iid, out IntPtr session6Ptr);

                if (hr == 0 && session6Ptr != IntPtr.Zero)
                {
                    var session6 = (IGraphicsCaptureSession6)Marshal.GetObjectForIUnknown(session6Ptr);
                    session6.put_MinUpdateInterval(TimeSpan.Zero);
                    System.Diagnostics.Debug.WriteLine("MinUpdateInterval установлен в 0.");
                    Marshal.Release(session6Ptr);
                }

                Marshal.Release(sessionPtr);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MinUpdateInterval не поддерживается: {ex.Message}");
            }

            _session.StartCapture();

            try { _session.IsBorderRequired = false; } catch { }

            StatusText.Text = "Предпросмотр активен";
        }

        private void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            var settingsWindow = new SettingsWindow(_settings) { Owner = this };
            settingsWindow.ShowDialog();

            // Забираем _workingCopy напрямую — там все сохранённые изменения
            _settings = settingsWindow.WorkingCopy;

            StatusText.Text = $"Настройки обновлены. Звук: {_settings.AudioMode}";

            System.Diagnostics.Debug.WriteLine($"ПОСЛЕ НАСТРОЕК: UseRegion={_settings.UseRegion}, " +
                $"Region=({_settings.RegionX},{_settings.RegionY},{_settings.RegionWidth}x{_settings.RegionHeight})");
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
            System.Diagnostics.Debug.WriteLine($"=== НАСТРОЙКИ ===");
            System.Diagnostics.Debug.WriteLine($"UseRegion = {_settings.UseRegion}");
            System.Diagnostics.Debug.WriteLine($"Region: X={_settings.RegionX}, Y={_settings.RegionY}, W={_settings.RegionWidth}, H={_settings.RegionHeight}");
            System.Diagnostics.Debug.WriteLine($"Format = {_settings.Format}");
            try
            {
                string videoFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    "ScreenRec");
                Directory.CreateDirectory(videoFolder);

                string extension = _settings.Format switch
                {
                    "3GP" => ".3gp",
                    "M4V" => ".m4v",
                    _ => ".mp4"
                };

                string fileName = $"recording_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{extension}";
                _outputFilePath = Path.Combine(videoFolder, fileName);

                // --- Размеры: область или весь экран ---
                if (_settings.UseRegion && _settings.RegionWidth > 0 && _settings.RegionHeight > 0)
                {
                    _videoWidth = _settings.RegionWidth;
                    _videoHeight = _settings.RegionHeight;
                }
                else
                {
                    _videoWidth = _stagingHelper.Width;
                    _videoHeight = _stagingHelper.Height;
                }

                _encodedWidth = Math.Min(_videoWidth, 1920) & ~1;
                _encodedHeight = Math.Min(_videoHeight, 1080) & ~1;
                System.Diagnostics.Debug.WriteLine($"VIDEO SIZE: {_videoWidth}×{_videoHeight} -> {_encodedWidth}×{_encodedHeight}");
                using (var attributes = MediaFactory.MFCreateAttributes(1))
                {
                    attributes.Set(MediaFoundationAttributes.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                    attributes.Set(MediaFoundationAttributes.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
                    _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(_outputFilePath, null, attributes);
                }

                // A.1: Видео-поток
                using (var mediaTypeOut = MediaFactory.MFCreateMediaType())
                {
                    mediaTypeOut.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);

                    int videoBitrate = _settings.Format == "3GP" ? 2_000_000 : 8_000_000;
                    mediaTypeOut.Set(MediaTypeAttributeKeys.AvgBitrate, videoBitrate);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
                    MediaFactory.MFSetAttributeSize(mediaTypeOut, MediaTypeAttributeKeys.FrameSize, (uint)_encodedWidth, (uint)_encodedHeight);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.FrameRate, 30, 1);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);

                    try { mediaTypeOut.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)100); }
                    catch { }

                    _streamIndex = _sinkWriter.AddStream(mediaTypeOut);
                }

                // A.2: Аудио-поток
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

                // B.2: Аудио входной тип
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

                    _audioQueueMic = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
                    _audioQueueSystem = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
                    StartAudioCapture();
                }

                _videoQueue = new BlockingCollection<VideoFrame>(new ConcurrentQueue<VideoFrame>(), MAX_VIDEO_QUEUE);

                // C: Запуск
                _recordingClock.Restart();
                _lastVideoSampleTime = 0;
                _lastAudioSampleTime = 0;
                _audioExpectedRealtime = 0;
                _isFinalizing = false;

                _sinkWriter.BeginWriting();
                _isRecording = true;

                _videoPumpRunning = true;
                _videoWriterThread = new Thread(VideoWriterLoop) { IsBackground = true, Name = "VideoWriter" };
                _videoWriterThread.Start();

                RecordBtn.Content = "Остановить запись";
                StatusText.Text = $"● Запись в {fileName} ({_videoWidth}x{_videoHeight})";

                _timerTick?.Start();

                if (_session != null)
                {
                    try { _session.IsBorderRequired = true; } catch { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Ошибка инициализации записи: {ex.Message}\n\n" +
                    $"{ex.StackTrace}");

                CleanupAudio();
                CleanupVideo();
                CleanupSinkWriter();
                _isRecording = false;
                _timerTick?.Stop();
            }
        }

        // --- Поток-писатель видео ---

        private void VideoWriterLoop()
        {
            while (_videoPumpRunning)
            {
                try
                {
                    if (_sinkWriter == null)
                    {
                        Thread.Sleep(2);
                        continue;
                    }

                    if (_videoQueue.TryTake(out var frame, 10))
                    {
                        try
                        {
                            using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                                typeof(ID3D11Texture2D).GUID, frame.Texture, 0, false);

                            buffer.CurrentLength = buffer.MaxLength;

                            using var sample = MediaFactory.MFCreateSample();
                            sample.AddBuffer(buffer);

                            sample.SampleTime = frame.SampleTime;
                            sample.SampleDuration = frame.SampleDuration;

                            _sinkWriter.WriteSample(_streamIndex, sample);
                        }
                        finally
                        {
                            frame.Texture.Dispose();
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Ошибка видео-писателя: {ex.Message}");
                    Thread.Sleep(5);
                }
            }
        }

        private void CleanupVideo()
        {
            _videoPumpRunning = false;

            if (_videoWriterThread != null)
            {
                try { _videoWriterThread.Join(500); } catch { }
                _videoWriterThread = null;
            }

            while (_videoQueue.TryTake(out var frame))
            {
                try { frame.Texture.Dispose(); } catch { }
            }
            _videoQueue.Dispose();
            _videoQueue = new BlockingCollection<VideoFrame>(new ConcurrentQueue<VideoFrame>(), MAX_VIDEO_QUEUE);
        }

        // --- Захват аудио ---

        private void StartAudioCapture()
        {
            bool useMic = _settings.AudioMode == AudioMode.Microphone || _settings.AudioMode == AudioMode.Both;
            bool useSystem = _settings.AudioMode == AudioMode.System || _settings.AudioMode == AudioMode.Both;

            if (useMic)
            {
                _micCapture = new WasapiCapture();
                var fmt = _micCapture.WaveFormat;
                System.Diagnostics.Debug.WriteLine($"Микрофон: {fmt.SampleRate} Гц, " +
                    $"{fmt.BitsPerSample} бит, {fmt.Channels} каналов, {fmt.Encoding}");

                _micCapture.DataAvailable += OnMicDataAvailable;
                _micCapture.StartRecording();
            }

            if (useSystem)
            {
                _systemCapture = new WasapiLoopbackCapture();
                var fmt = _systemCapture.WaveFormat;
                System.Diagnostics.Debug.WriteLine($"Система: {fmt.SampleRate} Гц, " +
                    $"{fmt.BitsPerSample} бит, {fmt.Channels} каналов, {fmt.Encoding}");

                _systemCapture.DataAvailable += OnSystemDataAvailable;
                _systemCapture.StartRecording();
            }

            _audioPumpRunning = true;
            _audioWriterThread = new Thread(AudioWriterLoop) { IsBackground = true, Name = "AudioWriter" };
            _audioWriterThread.Start();
        }

        private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (!_isRecording || e.BytesRecorded == 0) return;
            try
            {
                var pcm16 = ConvertFloat32ToPcm16(e.Buffer, e.BytesRecorded);
                if (pcm16.Length > 0)
                {
                    if (!_audioQueueMic.TryAdd(pcm16))
                    {
                        if (_audioQueueMic.TryTake(out var _)) { }
                        _audioQueueMic.TryAdd(pcm16);
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Mic: {ex.Message}"); }
        }

        private void OnSystemDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (!_isRecording || e.BytesRecorded == 0) return;
            try
            {
                var pcm16 = ConvertFloat32ToPcm16(e.Buffer, e.BytesRecorded);
                if (pcm16.Length > 0)
                {
                    if (!_audioQueueSystem.TryAdd(pcm16))
                    {
                        if (_audioQueueSystem.TryTake(out var _)) { }
                        _audioQueueSystem.TryAdd(pcm16);
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Sys: {ex.Message}"); }
        }

        private static byte[] ConvertFloat32ToPcm16(byte[] input, int bytesRecorded)
        {
            int sampleCount = bytesRecorded / 4;
            byte[] output = new byte[sampleCount * 2];

            for (int i = 0; i < sampleCount; i++)
            {
                float sample = BitConverter.ToSingle(input, i * 4);
                if (sample > 1.0f) sample = 1.0f;
                else if (sample < -1.0f) sample = -1.0f;

                short s = (short)(sample * 32767f);
                output[i * 2] = (byte)(s & 0xFF);
                output[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return output;
        }

        private void AudioWriterLoop()
        {
            bool useMic = _settings.AudioMode == AudioMode.Microphone || _settings.AudioMode == AudioMode.Both;
            bool useSystem = _settings.AudioMode == AudioMode.System || _settings.AudioMode == AudioMode.Both;

            while (_audioPumpRunning || _isFinalizing)
            {
                try
                {
                    if (_sinkWriter == null || _audioStreamIndex < 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    // --- Финализация ---
                    if (_isFinalizing)
                    {
                        bool wrote = false;

                        if (useMic && useSystem)
                        {
                            bool gotMic = _audioQueueMic.TryTake(out var m2);
                            bool gotSys = _audioQueueSystem.TryTake(out var s2);

                            if (gotMic && m2 != null) { WriteAudioBytes(m2, m2.Length); wrote = true; }
                            if (gotSys && s2 != null) { WriteAudioBytes(s2, s2.Length); wrote = true; }
                        }
                        else
                        {
                            var q = useMic ? _audioQueueMic : _audioQueueSystem;
                            if (q.TryTake(out var chunk2))
                            {
                                WriteAudioBytes(chunk2, chunk2.Length);
                                wrote = true;
                            }
                        }

                        if (!wrote) break;
                        continue;
                    }

                    // --- Обычный режим ---
                    if (useMic && useSystem)
                    {
                        byte[] micChunk = _audioQueueMic.TryTake(out var m) ? m : _silenceChunk;
                        byte[] sysChunk = _audioQueueSystem.TryTake(out var s) ? s : _silenceChunk;

                        int maxLen = Math.Max(micChunk.Length, sysChunk.Length);
                        int mixLen = (maxLen / 4) * 4;
                        if (mixLen <= 0) { Thread.Sleep(2); continue; }

                        byte[] mixed = new byte[mixLen];
                        for (int i = 0; i + 1 < mixLen; i += 2)
                        {
                            short a = (i + 1 < micChunk.Length) ? BitConverter.ToInt16(micChunk, i) : (short)0;
                            short b = (i + 1 < sysChunk.Length) ? BitConverter.ToInt16(sysChunk, i) : (short)0;
                            int sum = a + b;
                            if (sum > short.MaxValue) sum = short.MaxValue;
                            if (sum < short.MinValue) sum = short.MinValue;
                            short mixedSample = (short)sum;
                            mixed[i] = (byte)(mixedSample & 0xFF);
                            mixed[i + 1] = (byte)((mixedSample >> 8) & 0xFF);
                        }

                        WriteAudioBytes(mixed, mixed.Length);
                        PreciseAudioSleep(mixLen);
                    }
                    else
                    {
                        var queue = useMic ? _audioQueueMic : _audioQueueSystem;

                        if (queue.TryTake(out var chunk, 10))
                        {
                            WriteAudioBytes(chunk, chunk.Length);
                            PreciseAudioSleep(chunk.Length);
                        }
                        else
                        {
                            WriteAudioBytes(_silenceChunk, _silenceChunk.Length);
                            PreciseAudioSleep(_silenceChunk.Length);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"AudioWriter: {ex.Message}");
                    Thread.Sleep(5);
                }
            }
        }

        private void PreciseAudioSleep(int bytesCount)
        {
            long chunkDuration = 10_000_000L * bytesCount / AUDIO_BYTES_PER_SECOND;

            _audioExpectedRealtime += chunkDuration;

            long realtime = _recordingClock.ElapsedTicks * 10_000_000L / System.Diagnostics.Stopwatch.Frequency;

            long sleepTicks100ns = _audioExpectedRealtime - realtime;

            if (sleepTicks100ns > 0)
            {
                int sleepMs = (int)(sleepTicks100ns / 10_000);
                if (sleepMs > 0) Thread.Sleep(sleepMs);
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

            sample.SampleTime = _lastAudioSampleTime;
            sample.SampleDuration = sampleDuration;
            _lastAudioSampleTime += sampleDuration;

            _sinkWriter.WriteSample(_audioStreamIndex, sample);
        }

        private void CleanupAudio()
        {
            _audioPumpRunning = false;

            if (_audioWriterThread != null)
            {
                try { _audioWriterThread.Join(500); } catch { }
                _audioWriterThread = null;
            }

            if (_micCapture != null)
            {
                try { _micCapture.StopRecording(); } catch { }
                try { _micCapture.DataAvailable -= OnMicDataAvailable; } catch { }
                try { _micCapture.Dispose(); } catch { }
                _micCapture = null;
            }

            if (_systemCapture != null)
            {
                try { _systemCapture.StopRecording(); } catch { }
                try { _systemCapture.DataAvailable -= OnSystemDataAvailable; } catch { }
                try { _systemCapture.Dispose(); } catch { }
                _systemCapture = null;
            }

            _audioQueueMic.Dispose();
            _audioQueueSystem.Dispose();
            _audioQueueMic = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
            _audioQueueSystem = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), MAX_AUDIO_QUEUE);
            _audioStreamIndex = -1;
        }

        private void StopRecording()
        {
            if (!_isRecording) return;

            _isRecording = false;
            RecordBtn.Content = "Начать запись";
            StatusText.Text = "Предпросмотр активен";

            _timerTick?.Stop();
            TimerText.Text = "";

            if (_session != null)
            {
                try { _session.IsBorderRequired = false; } catch { }
            }

            if (_micCapture != null) { try { _micCapture.StopRecording(); } catch { } }
            if (_systemCapture != null) { try { _systemCapture.StopRecording(); } catch { } }

            _isFinalizing = true;

            if (_audioWriterThread != null)
            {
                try { _audioWriterThread.Join(3000); } catch { }
                _audioWriterThread = null;
            }

            _isFinalizing = false;

            CleanupVideo();

            // Дописываем тишину (попытка убрать шум в конце)
            try
            {
                for (int i = 0; i < 30; i++)
                {
                    WriteAudioBytes(_silenceChunk, _silenceChunk.Length);
                }
                Thread.Sleep(200);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка дописи тишины: {ex.Message}");
            }

            try { _sinkWriter?.Finalize(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Ошибка финализации: {ex.Message}"); }

            CleanupAudio();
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

            _captureFpsCounter++;
            if (_captureFpsClock.ElapsedMilliseconds >= 1000)
            {
                _captureFpsCounter = 0;
                _captureFpsClock.Restart();
            }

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

            int previewInterval = _isRecording ? 12 : 6;
            if (_frameCount % previewInterval == 0)
            {
                var bitmap = _stagingHelper.CopyToBitmap(surface);
                if (bitmap != null)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        PreviewImage.Source = bitmap;
                        if (!_isRecording)
                            StatusText.Text = $"Предпросмотр — кадров: {_frameCount}";
                    }));
                }
            }

            if (_isRecording && _sinkWriter != null)
            {
                long currentSampleTime = _recordingClock.ElapsedTicks * 10_000_000L / System.Diagnostics.Stopwatch.Frequency;

                if (currentSampleTime - _lastVideoSampleTime >= _frameDuration)
                {
                    try
                    {
                        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
                        var texturePtr = access.GetInterface(typeof(ID3D11Texture2D).GUID);
                        var sourceTexture = new ID3D11Texture2D(texturePtr);

                        ID3D11Texture2D frameTexture;

                        if (_settings.UseRegion && _settings.RegionWidth > 0 && _settings.RegionHeight > 0)
                        {
                            // Вырезаем область
                            frameTexture = StagingTextureHelper.CreateRegionTexture(
                                _nativeDevice!,
                                sourceTexture,
                                _settings.RegionX,
                                _settings.RegionY,
                                _videoWidth,
                                _videoHeight);
                        }
                        else
                        {
                            // Весь экран
                            var desc = sourceTexture.Description;
                            desc.Usage = ResourceUsage.Default;
                            desc.BindFlags = BindFlags.ShaderResource;
                            desc.CPUAccessFlags = CpuAccessFlags.None;
                            desc.MiscFlags = ResourceOptionFlags.None;

                            frameTexture = _nativeDevice!.CreateTexture2D(desc);
                            _nativeDevice.ImmediateContext.CopyResource(frameTexture, sourceTexture);
                        }

                        sourceTexture.Dispose();

                        var frameToQueue = new VideoFrame(frameTexture, _lastVideoSampleTime + _frameDuration, _frameDuration);

                        if (!_videoQueue.TryAdd(frameToQueue))
                        {
                            if (_videoQueue.TryTake(out var old)) { try { old.Texture.Dispose(); } catch { } }
                            _videoQueue.TryAdd(frameToQueue);
                        }

                        _lastVideoSampleTime += _frameDuration;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Ошибка постановки кадра: {ex.Message}");
                    }
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_isRecording)
                StopRecording();

            CleanupVideo();
            CleanupAudio();

            _timerTick?.Stop();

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

        public static ID3D11Texture2D CreateRegionTexture(
            ID3D11Device device,
            ID3D11Texture2D source,
            int srcX, int srcY, int srcWidth, int srcHeight)
        {
            var desc = source.Description;
            desc.Width = (uint)srcWidth;
            desc.Height = (uint)srcHeight;
            desc.Usage = ResourceUsage.Default;
            desc.BindFlags = BindFlags.ShaderResource;
            desc.CPUAccessFlags = CpuAccessFlags.None;
            desc.MiscFlags = ResourceOptionFlags.None;

            var dst = device.CreateTexture2D(desc);

            var box = new Box
            {
                Left = srcX,
                Top = srcY,
                Front = 0,
                Right = (srcX + srcWidth),
                Bottom = (srcY + srcHeight),
                Back = 1
            };

            device.ImmediateContext.CopySubresourceRegion(
                dst, 0, 0, 0, 0,
                source, 0,
                box);

            return dst;
        }

        public void Dispose()
        {
            _stagingTexture?.Dispose();
            _context?.Dispose();
        }
    }
}