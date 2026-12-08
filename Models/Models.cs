using System.ComponentModel;
using System.Globalization;

namespace FlowCut.Models;

public static class Fmt
{
    public static string Time(double sec, bool millis = true)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        var t = TimeSpan.FromSeconds(sec);
        var s = $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        return millis ? s + "." + t.Milliseconds.ToString("000") : s;
    }

    public static string FileTime(double sec) => Time(sec).Replace(':', '.');

    public static string Inv(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
}

public sealed class CutSegment(double start, double end) : INotifyPropertyChanged
{
    public double Start { get => start; set { start = value; Raise(nameof(Start)); } }
    public double End { get => end; set { end = value; Raise(nameof(End)); } }
    public double Length => Math.Max(0, end - start);
    public string Range => $"{Fmt.Time(start)}  →  {Fmt.Time(end)}";
    public string LengthText => Fmt.Time(Length);

    private static readonly string[] Derived = [nameof(Length), nameof(Range), nameof(LengthText)];

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string n)
    {
        PropertyChanged?.Invoke(this, new(n));
        foreach (var d in Derived) PropertyChanged?.Invoke(this, new(d));
    }
}

public sealed class MediaInfo
{
    public string Path { get; init; } = "";
    public double Duration { get; init; }
    public double Fps { get; init; } = 25;
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Container { get; init; } = "";
    public bool HasVideo => VideoCodec != null;
    public bool HasAudio => AudioCodec != null;
}

public sealed class Clip(string path)
{
    public string Path { get; } = path;
    public MediaInfo? Info;
    public List<CutSegment> Segments = [];
    public CutSegment? Selected;
    public double[] Keyframes = [];
    public double Position;
}
public enum CutMode { Lossless, FrameAccurate }
public enum OutputKind { Video, Audio, Gif }
public enum VideoCodecChoice { MatchSource, H264, H265 }

public sealed class Extras
{
    public string? OverlayText;
    public double OverlayX = 0.5, OverlayY = 0.88;
    public double OverlaySizePercent = 6;
    public string OverlayColor = "FFFFFF";
    public bool OverlayBox = true;

    public double Speed = 1;
    public double Brightness = 0;
    public double Contrast = 1;
    public double Saturation = 1;
    public bool Grayscale;
    public int Rotate;
    public bool FlipH, FlipV;
    public double FadeIn, FadeOut;
    public bool Mute;
    public double Volume = 1;
    public bool Normalize;
    public string? MusicPath;
    public double MusicVolume = 0.5;
    public bool ReplaceAudio;

    private static bool Off(double v, double neutral = 0) => Math.Abs(v - neutral) > 0.001;

    public bool HasText => !string.IsNullOrWhiteSpace(OverlayText);
    public bool HasLook => Off(Brightness) || Off(Contrast, 1) || Off(Saturation, 1) || Grayscale;
    public bool HasTransform => Rotate != 0 || FlipH || FlipV;
    public bool HasSpeed => Off(Speed, 1);
    public bool HasFade => FadeIn > 0 || FadeOut > 0;
    public bool HasMusic => !string.IsNullOrEmpty(MusicPath);
    public bool HasAudioFx => Off(Volume, 1) || Normalize || HasMusic;

    public bool NeedsEncode => HasText || HasLook || HasTransform || HasSpeed || HasFade || HasAudioFx;

    public IEnumerable<string> ActiveNames() => new (bool on, string name)[]
    {
        (HasText, "Text overlay"), (HasSpeed, "Speed"), (HasLook, "Look"), (HasTransform, "Rotate / flip"),
        (HasFade, "Fades"), (Off(Volume, 1) || Normalize, "Audio levels"), (HasMusic, "Music"),
    }.Where(e => e.on).Select(e => e.name);
}

public sealed class ExportOptions
{
    public CutMode Mode;
    public OutputKind Kind;
    public string VideoContainer = "same";
    public string AudioFormat = "mp3";
    public bool Merge;
    public string? OutputFolder;
    public VideoCodecChoice Codec;
    public bool Hardware;
    public int Quality = 20;
    public Extras Extras = new();

    public bool NeedsEncode => Mode == CutMode.FrameAccurate || Kind != OutputKind.Video || Extras.NeedsEncode;
}

public sealed record ExportResult(IReadOnlyList<string> Files, string? Error, bool Cancelled);
