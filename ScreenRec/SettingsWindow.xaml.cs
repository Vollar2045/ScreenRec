using System.Windows;

namespace ScreenRec
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _workingCopy;

        /// <summary>
        /// Итоговые настройки, которые вернутся в главное окно после нажатия "ОК".
        /// </summary>
        public AppSettings Result { get; private set; }

        public SettingsWindow(AppSettings current)
        {
            InitializeComponent();

            // Работаем с копией, чтобы можно было отменить изменения
            _workingCopy = current.Clone();
            Result = current.Clone();

            LoadSettingsToUI();
        }

        private void LoadSettingsToUI()
        {
            // Загружаем текущий режим аудио в RadioButton-ы
            switch (_workingCopy.AudioMode)
            {
                case AudioMode.None:
                    AudioNone.IsChecked = true;
                    break;
                case AudioMode.Microphone:
                    AudioMic.IsChecked = true;
                    break;
                case AudioMode.System:
                    AudioSystem.IsChecked = true;
                    break;
                case AudioMode.Both:
                    AudioBoth.IsChecked = true;
                    break;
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