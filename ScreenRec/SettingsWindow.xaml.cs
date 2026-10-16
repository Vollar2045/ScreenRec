using System.Windows;

namespace ScreenRec
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _workingCopy;

        public AppSettings Result { get; private set; }

        public SettingsWindow(AppSettings current)
        {
            InitializeComponent();

            _workingCopy = current.Clone();
            Result = current.Clone();

            LoadSettingsToUI();
        }

        private void LoadSettingsToUI()
        {
            switch (_workingCopy.AudioMode)
            {
                case AudioMode.None: AudioNone.IsChecked = true; break;
                case AudioMode.Microphone: AudioMic.IsChecked = true; break;
                case AudioMode.System: AudioSystem.IsChecked = true; break;
                case AudioMode.Both: AudioBoth.IsChecked = true; break;
            }

            // Устанавливаем выбранный формат
            switch (_workingCopy.Format)
            {
                case "3GP": FormatCombo.SelectedIndex = 1; break;
                case "M4V": FormatCombo.SelectedIndex = 2; break;
                default: FormatCombo.SelectedIndex = 0; break;
            }
        }

        private void SaveUIToSettings()
        {
            if (AudioMic.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.Microphone;
            else if (AudioSystem.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.System;
            else if (AudioBoth.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.Both;
            else
                _workingCopy.AudioMode = AudioMode.None;

            // Сохраняем выбранный формат
            switch (FormatCombo.SelectedIndex)
            {
                case 1: _workingCopy.Format = "3GP"; break;
                case 2: _workingCopy.Format = "M4V"; break;
                default: _workingCopy.Format = "MP4"; break;
            }
        }

        private void OkBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveUIToSettings();
            Result = _workingCopy;
            DialogResult = true;
            Close();
        }

        private void CancelBtn_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}