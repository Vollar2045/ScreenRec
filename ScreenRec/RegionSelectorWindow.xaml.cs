using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ScreenRec
{
    public partial class RegionSelectorWindow : Window
    {
        private Point _startPoint;
        private bool _isSelecting = false;

        public int ResultX { get; private set; }
        public int ResultY { get; private set; }
        public int ResultWidth { get; private set; }
        public int ResultHeight { get; private set; }
        public bool Confirmed { get; private set; } = false;

        public RegionSelectorWindow()
        {
            InitializeComponent();

            // Растягиваем окно на весь виртуальный экран (все мониторы)
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;

            MouseLeftButtonDown += OnMouseDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseUp;
            KeyDown += OnKeyDown;
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            _startPoint = e.GetPosition(this);
            _isSelecting = true;

            Canvas.SetLeft(SelectionRect, _startPoint.X);
            Canvas.SetTop(SelectionRect, _startPoint.Y);
            SelectionRect.Width = 0;
            SelectionRect.Height = 0;
            SelectionRect.Visibility = Visibility.Visible;
            SizeText.Visibility = Visibility.Visible;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isSelecting) return;

            var current = e.GetPosition(this);

            double x = Math.Min(_startPoint.X, current.X);
            double y = Math.Min(_startPoint.Y, current.Y);
            double w = Math.Abs(current.X - _startPoint.X);
            double h = Math.Abs(current.Y - _startPoint.Y);

            Canvas.SetLeft(SelectionRect, x);
            Canvas.SetTop(SelectionRect, y);
            SelectionRect.Width = w;
            SelectionRect.Height = h;

            Canvas.SetLeft(SizeText, x + 5);
            Canvas.SetTop(SizeText, y - 25);
            SizeText.Text = $"{(int)w} × {(int)h}";
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isSelecting) return;
            _isSelecting = false;

            var end = e.GetPosition(this);

            double x = Math.Min(_startPoint.X, end.X);
            double y = Math.Min(_startPoint.Y, end.Y);
            double w = Math.Abs(end.X - _startPoint.X);
            double h = Math.Abs(end.Y - _startPoint.Y);

            if (w < 32 || h < 32)
            {
                // Слишком маленькая область — просто закрываем без подтверждения
                Confirmed = false;
                CloseSafely();
                return;
            }

            ResultX = (int)x;
            ResultY = (int)y;
            ResultWidth = ((int)w) & ~1;
            ResultHeight = ((int)h) & ~1;

            Confirmed = true;
            CloseSafely();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Confirmed = false;
                CloseSafely();
            }
        }

        /// <summary>
        /// Закрывает окно, пытаясь установить DialogResult только если оно
        /// было открыто как диалоговое. Иначе просто Close().
        /// </summary>
        private void CloseSafely()
        {
            try
            {
                // Если окно открыто как диалог — DialogResult установится.
                // Если нет — бросит исключение, которое мы просто проглотим.
                DialogResult = Confirmed;
            }
            catch (InvalidOperationException)
            {
                // Окно открыто через Show(), а не ShowDialog() — ничего страшного
            }
            finally
            {
                Close();
            }
        }
    }
}