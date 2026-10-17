using System.Windows;

namespace ScreenRec
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _workingCopy;
        public AppSettings WorkingCopy => _workingCopy;

        // Временные координаты области (пока пользователь не нажал ОК)
        private int _tempRegionX = 0;
        private int _tempRegionY = 0;
        private int _tempRegionWidth = 0;
        private int _tempRegionHeight = 0;

        public SettingsWindow(AppSettings current)
        {
            InitializeComponent();
            _workingCopy = current.Clone();
            LoadSettingsToUI();
        }

        private void LoadSettingsToUI()
        {
            // --- Аудио ---
            switch (_workingCopy.AudioMode)
            {
                case AudioMode.None: AudioNone.IsChecked = true; break;
                case AudioMode.Microphone: AudioMic.IsChecked = true; break;
                case AudioMode.System: AudioSystem.IsChecked = true; break;
                case AudioMode.Both: AudioBoth.IsChecked = true; break;
            }

            // --- Формат ---
            switch (_workingCopy.Format)
            {
                case "3GP": FormatCombo.SelectedIndex = 1; break;
                case "M4V": FormatCombo.SelectedIndex = 2; break;
                default: FormatCombo.SelectedIndex = 0; break;
            }

            // --- Видео ---
            if (_workingCopy.UseRegion && _workingCopy.RegionWidth > 0)
            {
                VideoRegion.IsChecked = true;
                _tempRegionX = _workingCopy.RegionX;
                _tempRegionY = _workingCopy.RegionY;
                _tempRegionWidth = _workingCopy.RegionWidth;
                _tempRegionHeight = _workingCopy.RegionHeight;
                RegionInfoText.Text = $"{_tempRegionWidth}×{_tempRegionHeight} @ ({_tempRegionX}, {_tempRegionY})";
            }
            else
            {
                VideoFullScreen.IsChecked = true;
                RegionInfoText.Text = "Область не выбрана";
            }
            FpsCombo.SelectedIndex = _workingCopy.Fps == 60 ? 1 : 0;
            CursorCheckBox.IsChecked = _workingCopy.CaptureCursor;
        }

        private void SaveUIToSettings()
        {
            // --- Аудио ---
            if (AudioMic.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.Microphone;
            else if (AudioSystem.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.System;
            else if (AudioBoth.IsChecked == true)
                _workingCopy.AudioMode = AudioMode.Both;
            else
                _workingCopy.AudioMode = AudioMode.None;

            // --- Формат ---
            switch (FormatCombo.SelectedIndex)
            {
                case 1: _workingCopy.Format = "3GP"; break;
                case 2: _workingCopy.Format = "M4V"; break;
                default: _workingCopy.Format = "MP4"; break;
            }

            // --- Видео ---
            if (VideoRegion.IsChecked == true)
            {
                _workingCopy.UseRegion = true;
                _workingCopy.RegionX = _tempRegionX;
                _workingCopy.RegionY = _tempRegionY;
                _workingCopy.RegionWidth = _tempRegionWidth;
                _workingCopy.RegionHeight = _tempRegionHeight;
            }
            else
            {
                _workingCopy.UseRegion = false;
                _workingCopy.RegionX = 0;
                _workingCopy.RegionY = 0;
                _workingCopy.RegionWidth = 0;
                _workingCopy.RegionHeight = 0;
            }
            _workingCopy.Fps = FpsCombo.SelectedIndex == 1 ? 60 : 30;
            _workingCopy.CaptureCursor = CursorCheckBox.IsChecked == true;
        }
        // --- Обработчики вкладки "Видео" ---

        private void VideoFullScreen_Checked(object sender, RoutedEventArgs e)
        {
            if (SelectRegionBtn != null)
                SelectRegionBtn.IsEnabled = false;
        }

        private void VideoRegion_Checked(object sender, RoutedEventArgs e)
        {
            if (SelectRegionBtn != null)
                SelectRegionBtn.IsEnabled = true;
        }

        private void SelectRegionBtn_Click(object sender, RoutedEventArgs e)
        {
            // Скрываем окно настроек, чтобы не мешало выделять область
            this.Hide();
            System.Threading.Thread.Sleep(250);

            var selector = new RegionSelectorWindow();
            var result = selector.ShowDialog();

            // Возвращаем окно настроек
            this.Show();
            this.Activate();

            if (result == true && selector.Confirmed)
            {
                _tempRegionX = selector.ResultX;
                _tempRegionY = selector.ResultY;
                _tempRegionWidth = selector.ResultWidth;
                _tempRegionHeight = selector.ResultHeight;

                RegionInfoText.Text = $"{_tempRegionWidth}×{_tempRegionHeight} @ ({_tempRegionX}, {_tempRegionY})";
            }
        }

        // --- Кнопки диалога ---

        private void OkBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveUIToSettings();
            Close();
        }

        private void CancelBtn_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void CloseSafely(bool dialogResult)
        {
            try
            {
                DialogResult = dialogResult;
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                Close();
            }
        }
    }
}