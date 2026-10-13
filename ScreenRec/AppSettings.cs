namespace ScreenRec
{
    public enum AudioMode
    {
        None,
        Microphone,
        System,
        Both
    }

    public enum VideoSource
    {
        PrimaryMonitor,
        SelectedWindow,
        SelectedArea
    }

    /// <summary>
    /// Общий контейнер настроек приложения.
    /// Сюда добавляем новые поля по мере расширения функционала.
    /// </summary>
    public class AppSettings
    {
        // --- Аудио ---
        public AudioMode AudioMode { get; set; } = AudioMode.None;

        // --- Видео (задел на будущее) ---
        public int Fps { get; set; } = 30;
        public VideoSource VideoSource { get; set; } = VideoSource.PrimaryMonitor;

        // --- Формат (задел на будущее) ---
        public string Format { get; set; } = "MP4";
        public int Bitrate { get; set; } = 8_000_000;

        /// <summary>
        /// Создаёт копию объекта — удобно для отката изменений при отмене.
        /// </summary>
        public AppSettings Clone()
        {
            return new AppSettings
            {
                AudioMode = this.AudioMode,
                Fps = this.Fps,
                VideoSource = this.VideoSource,
                Format = this.Format,
                Bitrate = this.Bitrate
            };
        }
    }
}