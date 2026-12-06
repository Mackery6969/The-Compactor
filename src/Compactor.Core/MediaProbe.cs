using System.Globalization;
using System.Text.Json;

namespace Compactor.Core;

public sealed record VideoStreamInfo(
    int Index,
    string Codec,
    int Width, int Height,               // frame size after rotation (what ffmpeg's filters see)
    int DisplayWidth, int DisplayHeight, // after rotation and pixel aspect ratio (what the viewer sees)
    long FpsNum, long FpsDen,
    bool IsHdr,
    string? ColorSpace,
    long? BitRate)
{
    public double Fps => (double)FpsNum / FpsDen;
    public int ShortSide => Math.Min(DisplayWidth, DisplayHeight);
}

public sealed record AudioStreamInfo(int Index, string Codec, int Channels, int SampleRate, long? BitRate);

public sealed record MediaInfo(string Path, long SizeBytes, double Duration, string FormatName,
    VideoStreamInfo? Video, AudioStreamInfo? Audio)
{
    public double TotalKbps => Duration > 0 ? SizeBytes * 8 / Duration / 1000 : 0;
}

public static class MediaProbe
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static readonly (long Num, long Den)[] CommonRates =
    [
        (24000, 1001), (24, 1), (25, 1), (30000, 1001), (30, 1), (48, 1), (50, 1),
        (60000, 1001), (60, 1), (90, 1), (100, 1), (120, 1), (144, 1), (240, 1),
    ];

    public static async Task<MediaInfo> ProbeAsync(string ffprobe, string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new CompactorException("File not found.");
        var r = await ProcessRunner.CaptureAsync(ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], ct);
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.StdOut))
            throw new CompactorException("Couldn't read this file. Is it a video? " + FirstLine(r.StdErr));

        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        root.TryGetProperty("format", out var format);
        string formatName = Str(format, "format_name") ?? "";
        double duration = Dbl(format, "duration") ?? 0;

        VideoStreamInfo? video = null;
        AudioStreamInfo? audio = null;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = Str(s, "codec_type") ?? "";
                if (type == "video" && video is null && !IsAttachedPicture(s))
                {
                    video = ParseVideo(s);
                    if (duration <= 0) duration = Dbl(s, "duration") ?? 0;
                }
                else if (type == "audio" && audio is null)
                {
                    audio = new AudioStreamInfo(Int(s, "index"), Str(s, "codec_name") ?? "?",
                        Int(s, "channels"), Int(s, "sample_rate"), Lng(s, "bit_rate"));
                }
            }
        }
        return new MediaInfo(path, new FileInfo(path).Length, duration, formatName, video, audio);
    }

    static VideoStreamInfo ParseVideo(JsonElement s)
    {
        int w = Int(s, "width"), h = Int(s, "height");

        int rotation = 0;
        if (s.TryGetProperty("side_data_list", out var sdl) && sdl.ValueKind == JsonValueKind.Array)
            foreach (var sd in sdl.EnumerateArray())
                if (sd.TryGetProperty("rotation", out var rv) && rv.ValueKind == JsonValueKind.Number)
                    rotation = (int)Math.Round(rv.GetDouble());
        if (rotation == 0 && s.TryGetProperty("tags", out var tags)
            && int.TryParse(Str(tags, "rotate"), NumberStyles.Integer, Inv, out var tagRot))
            rotation = tagRot;
        bool sideways = Math.Abs(rotation) % 180 == 90;
        if (sideways) (w, h) = (h, w);

        int dw = w, dh = h;
        if (ParseRatio(Str(s, "sample_aspect_ratio"), ':') is (long sn, long sd2) && sn > 0 && sd2 > 0 && sn != sd2)
        {
            double sar = (double)sn / sd2;
            if (sideways) dh = (int)Math.Round(h * sar); else dw = (int)Math.Round(w * sar);
        }

        var (fn, fd) = PickFrameRate(Str(s, "avg_frame_rate"), Str(s, "r_frame_rate"));
        string? transfer = Str(s, "color_transfer");
        bool hdr = transfer is "smpte2084" or "arib-std-b67";
        return new VideoStreamInfo(Int(s, "index"), Str(s, "codec_name") ?? "?", w, h, dw, dh, fn, fd, hdr,
            Str(s, "color_space"), Lng(s, "bit_rate"));
    }

    static (long, long) PickFrameRate(string? avg, string? r)
    {
        foreach (var candidate in new[] { avg, r })
        {
            if (ParseRatio(candidate, '/') is not (long n, long d) || n <= 0 || d <= 0) continue;
            double v = (double)n / d;
            if (v < 1 || v > 1000) continue;
            // Snap to the nearest standard rate (phones report things like 29.98 for 30000/1001).
            (long, long) best = default;
            double bestErr = double.MaxValue;
            foreach (var (cn, cd) in CommonRates)
            {
                double err = Math.Abs(v - (double)cn / cd) / v;
                if (err < bestErr) { bestErr = err; best = (cn, cd); }
            }
            return bestErr < 0.005 ? best : ((long)Math.Round(v * 1000), 1000);
        }
        return (30, 1);
    }

    static bool IsAttachedPicture(JsonElement s) =>
        s.TryGetProperty("disposition", out var d) && Int(d, "attached_pic") == 1;

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    static int Int(JsonElement e, string name) =>
        int.TryParse(Str(e, name), NumberStyles.Integer, Inv, out var i) ? i : 0;

    static long? Lng(JsonElement e, string name) =>
        long.TryParse(Str(e, name), NumberStyles.Integer, Inv, out var i) ? i : null;

    static double? Dbl(JsonElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, Inv, out var d) ? d : null;

    static (long, long)? ParseRatio(string? s, char sep)
    {
        if (s is null) return null;
        var parts = s.Split(sep);
        return parts.Length == 2
               && long.TryParse(parts[0], NumberStyles.Integer, Inv, out var a)
               && long.TryParse(parts[1], NumberStyles.Integer, Inv, out var b)
            ? (a, b)
            : null;
    }

    static string FirstLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
}
