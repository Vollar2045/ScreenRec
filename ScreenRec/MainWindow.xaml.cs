using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WinRT.Interop;
using WinRT;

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

        private Direct3D11CaptureFramePool? _framePool;
        private GraphicsCaptureSession? _session;
        private ID3D11Device? _nativeDevice;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _winrtDevice;
        private GraphicsCaptureItem? _captureItem;
        private StagingTextureHelper? _stagingHelper;
        private int _frameCount = 0;
        private bool _isRecording = false;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Запрашиваем разрешение на управление рамкой захвата (один раз)
            try
            {
                var status = await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
                System.Diagnostics.Debug.WriteLine($"Статус доступа к рамке: {status}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"RequestAccessAsync не поддерживается: {ex.Message}");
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

            // Отключаем рамку для режима предпросмотра
            try
            {
                _session.IsBorderRequired = false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Не удалось отключить рамку: {ex.Message}");
            }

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
            _isRecording = true;
            RecordBtn.Content = "Остановить запись";
            StatusText.Text = "● Идёт запись";

            // Показываем рамку во время записи
            if (_session != null)
            {
                try
                {
                    _session.IsBorderRequired = true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Не удалось включить рамку: {ex.Message}");
                }
            }

            // TODO: здесь позже создадим IMFSinkWriter
        }

        private void StopRecording()
        {
            if (!_isRecording) return;

            _isRecording = false;
            RecordBtn.Content = "Начать запись";
            StatusText.Text = "Предпросмотр активен";

            // Убираем рамку после остановки записи
            if (_session != null)
            {
                try
                {
                    _session.IsBorderRequired = false;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Не удалось отключить рамку: {ex.Message}");
                }
            }

            // TODO: здесь позже закроем IMFSinkWriter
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

            // Предпросмотр — обновляем реже, чтобы не грузить UI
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

            // Запись — сюда придёт код Media Foundation
            if (_isRecording)
            {
                // TODO: отправить `surface` в IMFSinkWriter
            }
        }

        // --- Остановка при закрытии ---

        protected override void OnClosed(EventArgs e)
        {
            StopRecording();

            _session?.Dispose();
            _session = null;
            _framePool?.Dispose();
            _framePool = null;
            _stagingHelper?.Dispose();
            _stagingHelper = null;
            _nativeDevice?.Dispose();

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