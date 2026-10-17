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

    public class AppSettings
    {
        public AudioMode AudioMode { get; set; } = AudioMode.Both;
        public int Fps { get; set; } = 30;
        public VideoSource VideoSource { get; set; } = VideoSource.PrimaryMonitor;

        public bool UseRegion { get; set; } = false;
        public int RegionX { get; set; } = 0;
        public int RegionY { get; set; } = 0;
        public int RegionWidth { get; set; } = 0;
        public int RegionHeight { get; set; } = 0;
        public bool CaptureCursor { get; set; } = true;
        public string AnnotationText { get; set; } = "";
        public double AnnotationXPercent { get; set; } = 0.1;
        public double AnnotationYPercent { get; set; } = 0.1;
        public int AnnotationFontSize { get; set; } = 36;
        public string AnnotationColor { get; set; } = "#FFFF0000";
        public string Format { get; set; } = "MP4";
        public int Bitrate { get; set; } = 8_000_000;

        public AppSettings Clone()
        {
            return new AppSettings
            {
                AudioMode = this.AudioMode,
                Fps = this.Fps,
                VideoSource = this.VideoSource,
                UseRegion = this.UseRegion,
                RegionX = this.RegionX,
                RegionY = this.RegionY,
                RegionWidth = this.RegionWidth,
                RegionHeight = this.RegionHeight,
                CaptureCursor = this.CaptureCursor,
                AnnotationText = this.AnnotationText,
                AnnotationXPercent = this.AnnotationXPercent,
                AnnotationYPercent = this.AnnotationYPercent,
                AnnotationFontSize = this.AnnotationFontSize,
                AnnotationColor = this.AnnotationColor,
                Format = this.Format,
                Bitrate = this.Bitrate
            };
        }
    }
}