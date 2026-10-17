using System;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D1 = Vortice.Direct2D1;

namespace ScreenRec
{
    internal sealed class AnnotationRenderer : IDisposable
    {
        private readonly ID2D1Factory1 _d2dFactory;
        private readonly IDWriteFactory _dwriteFactory;
        private readonly ID3D11Device _d3dDevice;
        private readonly ID3D11DeviceContext _context;
        private readonly ID2D1Device _d2dDevice;
        private readonly ID2D1DeviceContext _d2dContext;

        private ID2D1SolidColorBrush? _brush;
        private IDWriteTextFormat? _textFormat;
        private ID2D1Bitmap1? _targetBitmap;

        private string _text = "";
        private float _x, _y;
        private float _fontSize = 36;
        private Vortice.Mathematics.Color4 _color = new Vortice.Mathematics.Color4(1, 0, 0, 1);

        public AnnotationRenderer(ID3D11Device device)
        {
            _d3dDevice = device;
            _context = device.ImmediateContext;

            _d2dFactory = D2D1.D2D1.D2D1CreateFactory<ID2D1Factory1>();
            _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
            _d2dContext = _d2dDevice.CreateDeviceContext();
        }

        public void UpdateSettings(string text, float x, float y, float fontSize, string colorHex)
        {
            _text = text ?? "";
            _x = x;
            _y = y;
            _fontSize = fontSize;

            try
            {
                if (colorHex.Length == 9 && colorHex[0] == '#')
                {
                    byte a = Convert.ToByte(colorHex.Substring(1, 2), 16);
                    byte r = Convert.ToByte(colorHex.Substring(3, 2), 16);
                    byte g = Convert.ToByte(colorHex.Substring(5, 2), 16);
                    byte b = Convert.ToByte(colorHex.Substring(7, 2), 16);
                    _color = new Vortice.Mathematics.Color4(r / 255f, g / 255f, b / 255f, a / 255f);
                }
            }
            catch { }

            _brush?.Dispose();
            _brush = _d2dContext.CreateSolidColorBrush(_color);

            // Защита от нулевого или отрицательного размера
            if (_fontSize <= 0) _fontSize = 36; // или любое значение по умолчанию

            _textFormat?.Dispose();
            _textFormat = _dwriteFactory.CreateTextFormat(
                "Segoe UI",
                null,
                Vortice.DirectWrite.FontWeight.Bold,
                Vortice.DirectWrite.FontStyle.Normal,
                Vortice.DirectWrite.FontStretch.Normal,
                _fontSize,
                "ru-RU" // или "en-US"
            );
        }

        public void Render(ID3D11Texture2D targetTexture)
        {
            if (string.IsNullOrEmpty(_text) || _brush == null || _textFormat == null)
                return;

            using var dxgiSurface = targetTexture.QueryInterface<IDXGISurface>();

            var props = new BitmapProperties1
            {
                PixelFormat = new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                DpiX = 96,
                DpiY = 96,
                BitmapOptions = BitmapOptions.Target
            };

            _targetBitmap?.Dispose();
            _targetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(dxgiSurface, props);

            _d2dContext.Target = _targetBitmap;

            _d2dContext.BeginDraw();          

            // Рисуем текст
            var rect = new Rect(_x, _y, targetTexture.Description.Width, targetTexture.Description.Height);
            _d2dContext.DrawText(_text, _textFormat, rect, _brush);

            _d2dContext.EndDraw();
            _context.Flush();
        }

        public void Dispose()
        {
            _brush?.Dispose();
            _textFormat?.Dispose();
            _targetBitmap?.Dispose();
            _d2dContext?.Dispose();
            _d2dDevice?.Dispose();
            _d2dFactory?.Dispose();
            _dwriteFactory?.Dispose();
        }
    }
}