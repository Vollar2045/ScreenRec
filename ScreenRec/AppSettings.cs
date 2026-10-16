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
    /// </summary>
    public class AppSettings
    {
        // --- Аудио ---
        public AudioMode AudioMode { get; set; } = AudioMode.Both;

        // --- Видео ---
        public int Fps { get; set; } = 30;
        public VideoSource VideoSource { get; set; } = VideoSource.PrimaryMonitor;

        // --- Формат ---
        public string Format { get; set; } = "MP4"; // "MP4" или "3GP"
        public int Bitrate { get; set; } = 8_000_000;
        public bool UseRegion { get; set; } = false;
        public int RegionX { get; set; } = 0;
        public int RegionY { get; set; } = 0;
        public int RegionWidth { get; set; } = 0;
        public int RegionHeight { get; set; } = 0;
        public AppSettings Clone()
        {
            return new AppSettings
            {
                AudioMode = this.AudioMode,
                Fps = this.Fps,
                VideoSource = this.VideoSource,
                Format = this.Format,
                Bitrate = this.Bitrate,
                UseRegion = this.UseRegion,
                RegionX = this.RegionX,
                RegionY = this.RegionY,
                RegionWidth = this.RegionWidth,
                RegionHeight = this.RegionHeight
            };
        }
    }
}