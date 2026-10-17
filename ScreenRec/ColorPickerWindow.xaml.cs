using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScreenRec
{
    public partial class ColorPickerWindow : Window
    {
        public Color SelectedColor { get; private set; } = Colors.Red;

        public ColorPickerWindow(Color initialColor)
        {
            InitializeComponent();

            SelectedColor = initialColor;

            RSlider.Value = initialColor.R;
            GSlider.Value = initialColor.G;
            BSlider.Value = initialColor.B;

            UpdatePreview();
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ColorPreview == null) return; // при инициализации
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            byte r = (byte)RSlider.Value;
            byte g = (byte)GSlider.Value;
            byte b = (byte)BSlider.Value;

            SelectedColor = Color.FromRgb(r, g, b);

            ColorPreview.Fill = new SolidColorBrush(SelectedColor);

            if (RValue != null) RValue.Text = r.ToString();
            if (GValue != null) GValue.Text = g.ToString();
            if (BValue != null) BValue.Text = b.ToString();
        }

        private void OkBtn_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void CancelBtn_Click(object sender, RoutedEventArgs e)
        {
            // Возврат к исходному цвету
            SelectedColor = Colors.Transparent;
            Close();
        }
    }
}