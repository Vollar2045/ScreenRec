using NAudio.MediaFoundation;
using System;
using System.IO;
using System.Runtime.InteropServices;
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

        // --- Поля захвата ---
        private Direct3D11CaptureFramePool? _framePool;
        private GraphicsCaptureSession? _session;
        private ID3D11Device? _nativeDevice;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _winrtDevice;
        private GraphicsCaptureItem? _captureItem;
        private StagingTextureHelper? _stagingHelper;
        private int _frameCount = 0;
        private bool _isRecording = false;

        // --- Поля Media Foundation ---
        private IMFSinkWriter? _sinkWriter;
        private int _streamIndex;
        private long _frameDuration = 10_000_000 / 30; // 30 FPS
        private string? _outputFilePath;
        private int _videoWidth;    // реальное разрешение экрана
        private int _videoHeight;
        private int _encodedWidth;  // разрешение, в котором пишем (<= 1920x1080)
        private int _encodedHeight;
        private long _recordedFrameCount = 0;

        // --- Флаги для отладки ---
        private bool _mfInitialized = false;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Инициализация Media Foundation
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

        // --- Инициализация предпросмотра ---

        private async System.Threading.Tasks.Task StartPreview()
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                MessageBox.Show("Захват экрана не поддерживается на этом устройстве.");
                StatusText.Text = "Захват экрана не поддерживается";
                return;
            }

            var creationFlags = DeviceCreationFlags.BgraSupport;
            var result = D3D11.D3D11CreateDevice(
                null,
                Vortice.Direct3D.DriverType.Hardware,
                creationFlags,
                null,
                out _nativeDevice);

            if (result.Failure || _nativeDevice == null)
            {
                result = D3D11.D3D11CreateDevice(
                    null,
                    Vortice.Direct3D.DriverType.Warp,
                    creationFlags,
                    null,
                    out _nativeDevice);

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
                // 1. Создаём путь
                string videoFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                    "ScreenRec");
                Directory.CreateDirectory(videoFolder);
                string fileName = $"recording_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.mp4";
                _outputFilePath = Path.Combine(videoFolder, fileName);

                // 2. Размеры: реальное разрешение экрана и разрешение кодирования
                _videoWidth = _stagingHelper.Width;
                _videoHeight = _stagingHelper.Height;
                _encodedWidth = Math.Min(_videoWidth, 1920);
                _encodedHeight = Math.Min(_videoHeight, 1080);

                // Выравниваем по чётным (H.264 требует чётных размеров)
                _encodedWidth &= ~1;
                _encodedHeight &= ~1;

                // 3. Создаём SinkWriter с разрешением аппаратных трансформов
                using (var attributes = MediaFactory.MFCreateAttributes(1))
                {
                    attributes.Set(MediaFoundationAttributes.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                    _sinkWriter = MediaFactory.MFCreateSinkWriterFromURL(_outputFilePath, null, attributes);
                }

                // 4. Настраиваем выходной тип (H.264)
                using (var mediaTypeOut = MediaFactory.MFCreateMediaType())
                {
                    mediaTypeOut.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.AvgBitrate, 8_000_000);
                    mediaTypeOut.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);

                    // Используем специальные функции для размеров и частоты
                    MediaFactory.MFSetAttributeSize(mediaTypeOut, MediaTypeAttributeKeys.FrameSize, (uint)_encodedWidth, (uint)_encodedHeight);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.FrameRate, 30, 1);
                    MediaFactory.MFSetAttributeRatio(mediaTypeOut, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);

                    try
                    {
                        mediaTypeOut.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)100);
                    }
                    catch { }

                    _streamIndex = _sinkWriter.AddStream(mediaTypeOut);
                }

                // 5. Настраиваем входной тип (BGRA)
                using (var mediaTypeIn = MediaFactory.MFCreateMediaType())
                {
                    mediaTypeIn.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                    mediaTypeIn.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Argb32);
                    mediaTypeIn.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);

                    // Тоже используем функции для размеров и частоты
                    MediaFactory.MFSetAttributeSize(mediaTypeIn, MediaTypeAttributeKeys.FrameSize, (uint)_videoWidth, (uint)_videoHeight);
                    MediaFactory.MFSetAttributeRatio(mediaTypeIn, MediaTypeAttributeKeys.FrameRate, 30, 1);
                    MediaFactory.MFSetAttributeRatio(mediaTypeIn, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);

                    mediaTypeIn.Set(MediaTypeAttributeKeys.DefaultStride, _videoWidth * 4);

                    _sinkWriter.SetInputMediaType(_streamIndex, mediaTypeIn, null);
                }

                // 6. Начинаем писать
                _sinkWriter.BeginWriting();
                _recordedFrameCount = 0;

                _isRecording = true;
                RecordBtn.Content = "Остановить запись";
                StatusText.Text = $"● Запись в {fileName} ({_encodedWidth}x{_encodedHeight})";

                if (_session != null)
                {
                    try { _session.IsBorderRequired = true; } catch { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Ошибка инициализации записи: {ex.Message}\n\n" +
                    $"Разрешение экрана: {_videoWidth}x{_videoHeight}\n" +
                    $"Разрешение кодирования: {_encodedWidth}x{_encodedHeight}\n\n" +
                    $"{ex.StackTrace}");

                CleanupSinkWriter();
                _isRecording = false;
            }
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

            try
            {
                _sinkWriter?.Finalize();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка финализации: {ex.Message}");
            }

            CleanupSinkWriter();
            StatusText.Text = $"Файл сохранён: {_outputFilePath}";
        }

        private void CleanupSinkWriter()
        {
            try { _sinkWriter?.Dispose(); }
            catch { }
            _sinkWriter = null;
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

            // Предпросмотр
            if (_frameCount % 3 == 0)
            {
                var bitmap = _stagingHelper.CopyToBitmap(surface);
                if (bitmap != null)
                {
                    Dispatcher.Invoke(() =>
                    {
                        PreviewImage.Source = bitmap;
                        if (!_isRecording)
                            StatusText.Text = $"Предпросмотр — кадров: {_frameCount}";
                    });
                }
            }

            // Запись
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
            // Получаем ID3D11Texture2D из surface
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            var texturePtr = access.GetInterface(typeof(ID3D11Texture2D).GUID);
            using var texture = new ID3D11Texture2D(texturePtr);

            // Создаём DXGI-буфер из текстуры (без копирования на CPU)
            using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                typeof(ID3D11Texture2D).GUID,
                texture,
                0,
                false);

            buffer.CurrentLength = buffer.MaxLength;

            // Создаём IMFSample
            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);

            long sampleTime = _frameDuration * _recordedFrameCount;
            sample.SampleTime = sampleTime;
            sample.SampleDuration = _frameDuration;

            _sinkWriter!.WriteSample(_streamIndex, sample);
        }

        // --- Утилиты ---

        private static long PackLong(int high, int low)
        {
            return ((long)high << 32) | (uint)low;
        }

        // --- Остановка при закрытии ---

        protected override void OnClosed(EventArgs e)
        {
            if (_isRecording)
                StopRecording();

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

        // --- Получение GraphicsCaptureItem для монитора ---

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

        // --- Конвертация нативного D3D11 устройства в WinRT ---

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
                                dst,
                                bufferSize,
                                bufferSize);
                        }
                    }

                    var bitmap = BitmapSource.Create(
                        Width, Height,
                        96, 96,
                        PixelFormats.Bgra32,
                        null,
                        pixels,
                        _stride);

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