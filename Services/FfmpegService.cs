using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FlowCut.Models;
using static FlowCut.Models.Fmt;

namespace FlowCut.Services;

public sealed class FfmpegService
{
    public string? FfmpegPath { get; private set; }
    public string? FfprobePath { get; private set; }
    public HashSet<string> Encoders { get; private set; } = new();
    public bool Available => FfmpegPath != null && FfprobePath != null;
    public bool HasHardwareEncoder => new[] { "h264_nvenc", "h264_qsv", "h264_amf" }.Any(Encoders.Contains);

    public bool Locate(string? preferred)
    {
        FfmpegPath = Find("ffmpeg.exe", preferred);
        var dir = FfmpegPath == null ? null : Path.GetDirectoryName(FfmpegPath);
        FfprobePath = dir != null && File.Exists(Path.Combine(dir, "ffprobe.exe")) ? Path.Combine(dir, "ffprobe.exe") : Find("ffprobe.exe", null);
        return Available;
    }

    private static string? Find(string exe, string? preferred)
    {
        if (!string.IsNullOrEmpty(preferred) && File.Exists(preferred)) return preferred;
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        var dirs = new List<string> { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "ffmpeg") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim('"')));
        if (!string.IsNullOrEmpty(local)) dirs.Add(Path.Combine(local, "Microsoft", "WinGet", "Links"));
        foreach (var d in dirs)
            try { var f = Path.Combine(d, exe); if (File.Exists(f)) return f; } catch { }
        if (string.IsNullOrEmpty(local)) return null;
        try
        {
            foreach (var d in Directory.EnumerateDirectories(Path.Combine(local, "Microsoft", "WinGet", "Packages"), "Gyan.FFmpeg*"))
                foreach (var hit in Directory.EnumerateFiles(d, exe, SearchOption.AllDirectories)) return hit;
        }
        catch { }
        return null;
    }

    public async Task DetectEncodersAsync()
    {
        var o = (await RunAsync(FfmpegPath!, new[] { "-hide_banner", "-encoders" }, null, default)).stdout;
        Encoders = o.Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 1).Select(p => p[1]).ToHashSet();
    }

    public async Task<MediaInfo> ProbeAsync(string path)
    {
        var (code, o, e) = await RunAsync(FfprobePath!, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, null, default);
        if (code != 0) throw new InvalidOperationException(e);
        using var doc = JsonDocument.Parse(o);
        string? vc = null, ac = null; int w = 0, h = 0; double fps = 25;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            var type = s.GetProperty("codec_type").GetString();
            if (type == "video" && vc == null && !(s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1))
            {
                vc = s.GetProperty("codec_name").GetString();
                w = s.TryGetProperty("width", out var ww) ? ww.GetInt32() : 0;
                h = s.TryGetProperty("height", out var hh) ? hh.GetInt32() : 0;
                var r = s.TryGetProperty("avg_frame_rate", out var a) ? a.GetString() : null;
                if (string.IsNullOrEmpty(r) || r.StartsWith("0/")) r = s.TryGetProperty("r_frame_rate", out var rr) ? rr.GetString() : null;
                fps = ParseRate(r) ?? 25;
            }
            else if (type == "audio" && ac == null) ac = s.GetProperty("codec_name").GetString();
        }
        var fmt = doc.RootElement.GetProperty("format");
        return new MediaInfo
        {
            Path = path, Fps = fps, VideoCodec = vc, AudioCodec = ac, Width = w, Height = h,
            Duration = double.Parse(fmt.GetProperty("duration").GetString() ?? "0", CultureInfo.InvariantCulture),
            Container = Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
        };
    }

    private static double? ParseRate(string? r)
    {
        var p = (r ?? "").Split('/');
        if (p.Length == 2 && double.TryParse(p[0], CultureInfo.InvariantCulture, out var n) && double.TryParse(p[1], CultureInfo.InvariantCulture, out var d) && d > 0) return n / d;
        return double.TryParse(r, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    public async Task<double[]> KeyframesAsync(string path, CancellationToken ct)
    {
        var list = new List<double>();
        await RunAsync(FfprobePath!, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", path }, line =>
        {
            var p = line.Split(',');
            if (p.Length >= 2 && p[1].StartsWith('K') && double.TryParse(p[0], CultureInfo.InvariantCulture, out var t)) list.Add(t);
        }, ct);
        list.Sort();
        return list.ToArray();
    }

    public async Task<string> SnapshotAsync(string input, double time, string folder)
    {
        var outPath = Unique(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(input)}-{FileTime(time)}.png"));
        var (code, _, err) = await RunAsync(FfmpegPath!, new[] { "-hide_banner", "-y", "-ss", Inv(time), "-i", input, "-frames:v", "1", outPath }, null, default);
        return code == 0 ? outPath : throw new InvalidOperationException(Tail(err));
    }

    public async Task<ExportResult> ExportAsync(MediaInfo info, IReadOnlyList<CutSegment> segments, ExportOptions o,
        IProgress<(double fraction, string text)> progress, CancellationToken ct)
    {
        var folder = o.OutputFolder ?? Path.GetDirectoryName(info.Path)!;
        Directory.CreateDirectory(folder);
        var ext = OutputExtension(info, o);
        var baseName = Path.GetFileNameWithoutExtension(info.Path);
        var temp = Path.Combine(Path.GetTempPath(), "FlowCut", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var produced = new List<string>();
        try
        {
            int n = segments.Count;
            bool merge = o.Merge && n > 1;
            var parts = new List<string>();
            for (int i = 0; i < n; i++)
            {
                var seg = segments[i];
                var target = merge ? Path.Combine(temp, $"part{i:000}.{ext}")
                    : Unique(Path.Combine(folder, $"{baseName}-{FileTime(seg.Start)}-{FileTime(seg.End)}.{ext}"));
                int idx = i;
                var sub = new Progress<double>(f => progress.Report(((idx + f) / n, $"Exporting segment {idx + 1} of {n}…")));
                var err = await CutOneAsync(info, o, seg, target, temp, sub, ct);
                if (err != null) return new ExportResult(produced, err, false);
                (merge ? parts : produced).Add(target);
            }
            if (merge)
            {
                progress.Report((0.98, "Joining segments…"));
                var list = Path.Combine(temp, "list.txt");
                File.WriteAllLines(list, parts.Select(p => "file '" + p.Replace("\\", "/").Replace("'", "'\\''") + "'"));
                var final = Unique(Path.Combine(folder, $"{baseName}-merged.{ext}"));
                var (code, _, err) = await RunAsync(FfmpegPath!, new[] { "-hide_banner", "-y", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", final }, null, ct);
                if (code != 0) return new ExportResult(produced, Tail(err), false);
                produced.Add(final);
            }
            progress.Report((1, "Done"));
            return new ExportResult(produced, null, false);
        }
        catch (OperationCanceledException)
        {
            foreach (var f in produced) try { File.Delete(f); } catch { }
            return new ExportResult([], null, true);
        }
        finally { try { Directory.Delete(temp, true); } catch { } }
    }

    private async Task<string?> CutOneAsync(MediaInfo info, ExportOptions o, CutSegment seg, string target, string temp, IProgress<double> progress, CancellationToken ct)
    {
        double outDur = seg.Length / (o.NeedsEncode && o.Extras.HasSpeed ? o.Extras.Speed : 1);
        bool hw = o.NeedsEncode && o.Kind == OutputKind.Video && o.Hardware && HasHardwareEncoder;
        string err = "Unknown error";
        for (int attempt = 0; attempt < (hw ? 2 : 1); attempt++)
        {
            var (code, _, e) = await RunAsync(FfmpegPath!, BuildArgs(info, o, seg.Start, seg.End, target, temp, hw && attempt == 0).ToArray(), line =>
            {
                if (line.StartsWith("out_time_us=") && double.TryParse(line[12..], CultureInfo.InvariantCulture, out var us) && outDur > 0)
                    progress.Report(Math.Clamp(us / 1e6 / outDur, 0, 1));
            }, ct);
            if (code == 0) return null;
            err = e;
        }
        return Tail(err);
    }

    public static string OutputExtension(MediaInfo info, ExportOptions o)
    {
        if (o.Kind == OutputKind.Gif) return "gif";
        if (o.Kind == OutputKind.Audio) return o.AudioFormat;
        if (o.VideoContainer != "same") return o.VideoContainer;
        if (!o.NeedsEncode) return string.IsNullOrEmpty(info.Container) ? "mp4" : info.Container;
        return info.Container == "mkv" ? "mkv" : "mp4";
    }

    internal List<string> BuildArgs(MediaInfo info, ExportOptions o, double start, double end, string outPath, string tempDir, bool useHw)
    {
        var a = new List<string>();
        void A(params string[] s) => a.AddRange(s);
        A("-hide_banner", "-y", "-nostdin", "-progress", "pipe:1", "-nostats");
        var x = o.Extras;
        double dur = end - start;
        var ext = Path.GetExtension(outPath).TrimStart('.').ToLowerInvariant();

        if (!o.NeedsEncode)
        {
            A("-ss", Inv(start), "-i", info.Path, "-t", Inv(dur), "-map", "0:v?");
            if (!x.Mute) A("-map", "0:a?");
            if (ext == "mkv") A("-map", "0:s?");
            A("-c", "copy", "-map_metadata", "0", "-avoid_negative_ts", "make_zero");
            if (ext is "mp4" or "mov") A("-movflags", "+faststart");
            A(outPath);
            return a;
        }

        double speed = x.HasSpeed ? x.Speed : 1, outDur = dur / speed;
        bool gif = o.Kind == OutputKind.Gif, music = x.HasMusic && !gif;
        A("-ss", Inv(start), "-t", Inv(dur), "-i", info.Path);
        if (music) A("-stream_loop", "-1", "-i", x.MusicPath!);

        var vf = new List<string>();
        if (x.HasLook)
        {
            if (Math.Abs(x.Brightness) > .001 || Math.Abs(x.Contrast - 1) > .001 || Math.Abs(x.Saturation - 1) > .001)
                vf.Add($"eq=brightness={Inv(x.Brightness)}:contrast={Inv(x.Contrast)}:saturation={Inv(x.Saturation)}");
            if (x.Grayscale) vf.Add("hue=s=0");
        }
        if (x.FlipH) vf.Add("hflip");
        if (x.FlipV) vf.Add("vflip");
        if (x.Rotate is 90 or 180 or 270) vf.Add(x.Rotate switch { 90 => "transpose=1", 180 => "hflip,vflip", _ => "transpose=2" });
        if (x.HasText)
        {
            var tf = Path.Combine(tempDir, "overlay.txt");
            File.WriteAllText(tf, x.OverlayText!, new UTF8Encoding(false));
            int size = info.Height > 0 ? Math.Max(10, (int)(info.Height * x.OverlaySizePercent / 100)) : 48;
            var px = $"max(0\\,min(w-text_w\\,w*{Inv(x.OverlayX)}-text_w/2))";
            var py = $"max(0\\,min(h-text_h\\,h*{Inv(x.OverlayY)}-text_h/2))";
            vf.Add($"drawtext=fontfile='C\\:/Windows/Fonts/segoeui.ttf':textfile='{EscapePath(tf)}':fontcolor=0x{x.OverlayColor}:fontsize={size}:x={px}:y={py}"
                   + (x.OverlayBox ? $":box=1:boxcolor=black@0.5:boxborderw={size / 3}" : ""));
        }
        if (x.HasSpeed) { vf.Add($"setpts=PTS/{Inv(speed)}"); if (speed < 1 && info.Fps > 0) vf.Add($"fps={Inv(info.Fps)}"); }
        var fadeOutAt = Inv(Math.Max(0, outDur - x.FadeOut));
        if (x.FadeIn > 0) vf.Add($"fade=t=in:st=0:d={Inv(x.FadeIn)}");
        if (x.FadeOut > 0) vf.Add($"fade=t=out:st={fadeOutAt}:d={Inv(x.FadeOut)}");

        if (o.Kind != OutputKind.Audio && info.HasVideo)
        {
            A("-map", "0:v:0");
            if (gif) vf.Add("fps=15,scale=480:-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse");
            if (vf.Count > 0) A("-vf", string.Join(",", vf));
            if (o.Kind == OutputKind.Video)
            {
                A(VideoEncoderArgs(info, o, useHw));
                if (ext is "mp4" or "mov") A("-movflags", "+faststart");
            }
        }
        else A("-vn");

        bool useSrc = info.HasAudio && !x.Mute && !gif && !(music && x.ReplaceAudio);
        var src = new List<string>();
        if (Math.Abs(x.Volume - 1) > .001) src.Add($"volume={Inv(x.Volume)}");
        if (x.Normalize) src.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
        if (x.HasSpeed) for (var s = speed; ; s /= 0.5) { if (s >= 0.5) { src.Add($"atempo={Inv(s)}"); break; } src.Add("atempo=0.5"); }
        var fades = new List<string>();
        if (x.FadeIn > 0) fades.Add($"afade=t=in:st=0:d={Inv(x.FadeIn)}");
        if (x.FadeOut > 0) fades.Add($"afade=t=out:st={fadeOutAt}:d={Inv(x.FadeOut)}");

        if (!useSrc && !music) A("-an");
        else if (!music)
        {
            A("-map", "0:a:0");
            var chain = src.Concat(fades).ToList();
            if (chain.Count > 0) A("-af", string.Join(",", chain));
            A(AudioEncoderArgs(o));
        }
        else
        {
            var mv = $"[1:a]volume={Inv(x.MusicVolume)}";
            var mix = useSrc ? $"[0:a:0]{(src.Count > 0 ? string.Join(",", src) : "anull")}[a0];{mv}[a1];[a0][a1]amix=inputs=2:duration=first:dropout_transition=0[am];" : $"{mv}[am];";
            A("-filter_complex", $"{mix}[am]{(fades.Count > 0 ? string.Join(",", fades) : "anull")}[aout]", "-map", "[aout]");
            A(AudioEncoderArgs(o));
            A("-t", Inv(outDur));
        }
        A("-sn", "-map_metadata", "0", outPath);
        return a;
    }

    private static string EscapePath(string p) => p.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");

    private static string[] AudioEncoderArgs(ExportOptions o) => (o.Kind == OutputKind.Audio ? o.AudioFormat : "") switch
    {
        "mp3" => new[] { "-c:a", "libmp3lame", "-q:a", "2" },
        "flac" => new[] { "-c:a", "flac" },
        "wav" => new[] { "-c:a", "pcm_s16le" },
        _ => new[] { "-c:a", "aac", "-b:a", "192k" },
    };

    private static readonly (string name, Func<string, string[]> args)[] HwEncoders =
    {
        ("nvenc", q => new[] { "-preset", "p5", "-rc", "vbr", "-cq", q, "-b:v", "0" }),
        ("qsv", q => new[] { "-global_quality", q, "-preset", "medium" }),
        ("amf", q => new[] { "-quality", "quality", "-rc", "cqp", "-qp_i", q, "-qp_p", q, "-qp_b", q }),
    };

    private string[] VideoEncoderArgs(MediaInfo info, ExportOptions o, bool hw)
    {
        bool h265 = o.Codec == VideoCodecChoice.H265 || (o.Codec == VideoCodecChoice.MatchSource && info.VideoCodec is "hevc" or "h265");
        var q = o.Quality.ToString(CultureInfo.InvariantCulture);
        var tag = h265 ? new[] { "-tag:v", "hvc1" } : Array.Empty<string>();
        if (hw)
            foreach (var (name, args) in HwEncoders)
            {
                var enc = $"{(h265 ? "hevc" : "h264")}_{name}";
                if (Encoders.Contains(enc)) return new[] { "-c:v", enc }.Concat(args(q)).Concat(tag).ToArray();
            }
        return h265
            ? new[] { "-c:v", "libx265", "-preset", "medium", "-crf", (o.Quality + 4).ToString(), "-pix_fmt", "yuv420p", "-tag:v", "hvc1" }
            : new[] { "-c:v", "libx264", "-preset", "medium", "-crf", q, "-pix_fmt", "yuv420p" };
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var d = Path.GetDirectoryName(path)!; var n = Path.GetFileNameWithoutExtension(path); var e = Path.GetExtension(path);
        for (int i = 1; ; i++) { var p = Path.Combine(d, $"{n} ({i}){e}"); if (!File.Exists(p)) return p; }
    }

    private static string Tail(string s) => s.Length > 1200 ? s[^1200..] : s;

    private static async Task<(int code, string stdout, string stderr)> RunAsync(string exe, string[] args, Action<string>? onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var err = new StringBuilder();
        var errTask = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) != null) lock (err) err.AppendLine(l); });
        var sb = new StringBuilder();
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null) { if (onLine != null) onLine(line); else sb.AppendLine(line); }
        await p.WaitForExitAsync();
        await errTask;
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, sb.ToString(), err.ToString());
    }
}
