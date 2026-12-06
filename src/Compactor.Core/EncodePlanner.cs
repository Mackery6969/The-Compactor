namespace Compactor.Core;

public enum EncoderKind { X264, X265, Aom, NvencH264, NvencHevc }

public static class EncoderKindExtensions
{
    public static bool IsGpu(this EncoderKind k) => k is EncoderKind.NvencH264 or EncoderKind.NvencHevc;
    public static bool IsTwoPass(this EncoderKind k) => !k.IsGpu();
    public static bool TenBit(this EncoderKind k) => k is EncoderKind.X265 or EncoderKind.Aom;

    public static EncoderKind CpuEquivalent(this EncoderKind k) => k switch
    {
        EncoderKind.NvencH264 => EncoderKind.X264,
        EncoderKind.NvencHevc => EncoderKind.X265,
        _ => k,
    };

    public static string Display(this EncoderKind k) => k switch
    {
        EncoderKind.X264 => "H.264",
        EncoderKind.X265 => "H.265",
        EncoderKind.Aom => "AV1",
        EncoderKind.NvencH264 => "H.264 (GPU)",
        EncoderKind.NvencHevc => "H.265 (GPU)",
        _ => k.ToString(),
    };
}

public sealed record GpuSupport(bool H264, bool Hevc)
{
    public static readonly GpuSupport None = new(false, false);
    public bool Any => H264 || Hevc;
}

public sealed record AudioPlan(string Codec, int Kbps, int Channels)
{
    public static readonly AudioPlan None = new("none", 0, 0);
    public bool Enabled => Codec != "none";
    public bool IsOpus => Codec == "libopus";
    /// <summary>Longer Opus frames are more efficient at low bitrates and mean fewer packets to store.</summary>
    public double FrameMs => !IsOpus ? 20 : Kbps <= 16 ? 120 : Kbps <= 32 ? 60 : 20;
    public double PacketsPerSecond => !Enabled ? 0 : IsOpus ? 1000 / FrameMs : 48000 / 1024.0;

    public override string ToString() => Enabled
        ? $"{(IsOpus ? "Opus" : "AAC")} {Kbps} kbps {(Channels == 1 ? "mono" : "stereo")}"
        : "no audio";
}

public sealed record VideoPlan(int Width, int Height, long FpsNum, long FpsDen, bool NeedsScale)
{
    public double Fps => (double)FpsNum / FpsDen;
    public double PixelRate => (double)Width * Height * Fps;
    public string Describe() => $"{Width}×{Height} @ {Fmt.Fps(Fps)}";
}

public sealed record EncodePlan(EncoderKind Encoder, AudioPlan Audio, VideoPlan Video, long VideoBps,
    long TargetBytes, long OverheadBytes, bool QualityCapped)
{
    public double BitsPerPixel => VideoBps / Video.PixelRate;
}

/// <summary>
/// Decides how to spend a size budget: how much goes to audio, and which resolution / frame rate
/// gives the best-looking video for the bits that are left.
/// </summary>
public static class EncodePlanner
{
    /// <summary>Bits per pixel below which H.264 starts to look blocky on typical content.</summary>
    public const double BaseBpp = 0.032;

    /// <summary>Above this many bits per pixel, extra bits are wasted, so we encode by quality instead
    /// (the file then usually comes out smaller than the target).</summary>
    public const double CeilingBpp = 0.25;

    /// <summary>Below this the video is unwatchable mush; we refuse rather than produce garbage.</summary>
    public const double MinVideoBps = 2500;

    /// <summary>Bitrate a "typical" clip gets from the quick complexity check (x264 veryfast, CRF 26, 360p30).</summary>
    public const double ProbeReferenceKbps = 400;

    static readonly int[] SideTiers = [2160, 1440, 1080, 900, 720, 540, 480, 360, 270, 240, 180, 144];
    static readonly int[] AudioTiers = [8, 12, 16, 24, 32, 48, 64, 96, 128];

    public static EncoderKind ResolveEncoder(CompressOptions o, GpuSupport gpu)
    {
        if (o.UseGpu)
        {
            if (o.Codec == VideoCodecChoice.H264 && gpu.H264) return EncoderKind.NvencH264;
            if (o.Codec == VideoCodecChoice.H265 && gpu.Hevc) return EncoderKind.NvencHevc;
        }
        return o.Codec switch
        {
            VideoCodecChoice.H265 => EncoderKind.X265,
            VideoCodecChoice.AV1 => EncoderKind.Aom,
            _ => EncoderKind.X264,
        };
    }

    /// <summary>How many bits an encoder needs relative to x264 for the same quality (lower = more efficient).</summary>
    public static double Efficiency(EncoderKind k, SpeedChoice s)
    {
        double codec = k switch
        {
            EncoderKind.X265 => 0.72,
            EncoderKind.Aom => 0.62,
            EncoderKind.NvencH264 => 1.35,
            EncoderKind.NvencHevc => 0.95,
            _ => 1.0,
        };
        double speed = s switch { SpeedChoice.Fast => 1.15, SpeedChoice.Balanced => 1.05, _ => 1.0 };
        return codec * speed;
    }

    public static double Threshold(EncoderKind k, SpeedChoice s, double complexity) =>
        BaseBpp * Efficiency(k, s) * complexity;

    public static double SafetyMargin(EncoderKind k) => k.IsGpu() ? 0.04 : 0.02;

    /// <summary>MP4 stores an index entry for every frame and audio packet, plus one for every switch
    /// between audio and video data (measured: ~12 B/frame, ~4.5 B/audio packet, ~16 B per switch).
    /// For long videos at small sizes this is a noticeable chunk of the budget, so it is reserved up front.</summary>
    public static long EstimateOverhead(double duration, double fps, AudioPlan audio)
    {
        double perSecond = fps * 12 + audio.PacketsPerSecond * 4.5;
        if (audio.Enabled) perSecond += Math.Min(fps, audio.PacketsPerSecond) * 16;
        return (long)(8_000 + duration * perSecond);
    }

    public static bool IsShareable(MediaInfo m)
    {
        string ext = Path.GetExtension(m.Path).ToLowerInvariant();
        return (ext is ".mp4" or ".m4v" or ".mov" or ".webm")
               && (m.Video?.Codec is "h264" or "hevc" or "av1" or "vp9" or "vp8");
    }

    // ---------------------------------------------------------------- audio

    public static AudioPlan PlanAudio(MediaInfo m, CompressOptions o, double totalKbps)
    {
        if (m.Audio is null || o.Audio == AudioChoice.Off) return AudioPlan.None;

        // Audio gets a bigger share when the budget is tight: bad sound is more annoying than soft video.
        int kbps = totalKbps switch
        {
            >= 1500 => 128,
            >= 800 => 96,
            >= 400 => 64,
            >= 250 => 48,
            >= 150 => 32,
            >= 90 => 24,
            >= 50 => 16,
            >= 30 => 12,
            _ => 8,
        };

        // Never spend more than the source had.
        if (m.Audio.BitRate is long br && br > 0)
        {
            int src = (int)(br / 1000);
            int cap = AudioTiers.FirstOrDefault(t => t >= src, 128);
            kbps = Math.Min(kbps, Math.Max(cap, 16));
        }

        int channels = Math.Min(Math.Max(m.Audio.Channels, 1), kbps <= 24 ? 1 : 2);
        if (channels == 1 && kbps > 64) kbps = 64;

        // AAC plays absolutely everywhere; Opus sounds far better at low bitrates.
        return new AudioPlan(kbps >= 96 ? "aac" : "libopus", kbps, channels);
    }

    // ---------------------------------------------------------------- video

    public static List<(long Num, long Den)> FpsCandidates(VideoStreamInfo v, FrameRateChoice choice)
    {
        long n = v.FpsNum, d = v.FpsDen;
        int k0 = 1;
        while (n / (double)(d * k0) > 60.5) k0++; // never output more than 60 fps
        (long Num, long Den) top = (n, d * k0);

        switch (choice)
        {
            case FrameRateChoice.Keep: return [top];
            case FrameRateChoice.Max30: return [Cap(top, 30)];
            case FrameRateChoice.Max24: return [Cap(top, 24)];
        }

        // Whole-number divisions of the source rate keep motion even (60 -> 30 -> 20 -> 15 ...).
        double topFps = (double)top.Num / top.Den;
        var list = new List<(long, long)>();
        for (int k = 1; k <= 12; k++)
        {
            if (k > 1 && topFps / k < 9.5) break;
            list.Add((top.Num, top.Den * k));
        }
        return list;
    }

    static (long, long) Cap((long Num, long Den) f, double cap)
    {
        double v = (double)f.Num / f.Den;
        if (v <= cap * 1.05) return f;
        for (int k = 2; k <= 8; k++)
        {
            double x = v / k;
            if (x <= cap * 1.05) return x >= cap * 0.8 ? (f.Num, f.Den * k) : ((long)cap, 1);
        }
        return ((long)cap, 1);
    }

    public static List<int> SideCandidates(VideoStreamInfo v, int? forced)
    {
        int src = v.ShortSide;
        if (forced is int f) return [Math.Min(f, src)];
        var list = new List<int> { src };
        foreach (var t in SideTiers)
            if (t < src * 0.97) list.Add(t);
        return list;
    }

    public static (int W, int H) Dimensions(VideoStreamInfo v, int shortSide)
    {
        double dw = v.DisplayWidth, dh = v.DisplayHeight;
        if (shortSide >= Math.Min(dw, dh)) return (Even(dw), Even(dh));
        return dw >= dh
            ? (Even(dw * shortSide / dh), Even(shortSide))
            : (Even(shortSide), Even(dh * shortSide / dw));
    }

    static int Even(double x) => Math.Max(2, (int)Math.Round(x / 2) * 2);

    public static VideoPlan MakePlan(VideoStreamInfo v, int side, long fpsNum, long fpsDen)
    {
        var (w, h) = Dimensions(v, side);
        return new VideoPlan(w, h, fpsNum, fpsDen, w != v.Width || h != v.Height);
    }

    /// <summary>How good a resolution / frame rate combo looks, assuming it has enough bits.
    /// Resolution matters most; frame rate up to 30 matters a lot, above 30 less; under ~24 looks choppy.</summary>
    static double Value(VideoPlan p)
    {
        double val = Math.Log2((double)p.Width * p.Height)
                     + Math.Log2(Math.Min(p.Fps, 30))
                     + 0.6 * Math.Log2(Math.Max(p.Fps, 30) / 30);
        if (p.Fps < 23) val -= 1;
        return val;
    }

    /// <summary>Picks the best-looking resolution / frame rate that still gets enough bits per pixel.</summary>
    public static VideoPlan ChooseVideo(MediaInfo m, CompressOptions o, double videoBps, double threshold) =>
        TryChooseVideo(m, o, videoBps, threshold, 0, 0)
        ?? SmallestPlan(m, o); // nothing is "enough": go as small as allowed and do our best

    /// <summary>Like <see cref="ChooseVideo"/>, but only options with at least <paramref name="minSide"/>
    /// lines and <paramref name="minFps"/> frames per second; null when none of them get enough bits.</summary>
    public static VideoPlan? TryChooseVideo(MediaInfo m, CompressOptions o, double videoBps, double threshold,
        int minSide, double minFps)
    {
        var v = m.Video!;
        VideoPlan? best = null;
        double bestValue = double.NegativeInfinity;
        foreach (var side in SideCandidates(v, o.Resolution))
        {
            if (side < minSide) continue;
            foreach (var (fn, fd) in FpsCandidates(v, o.FrameRate))
            {
                if ((double)fn / fd < minFps - 0.01) continue;
                var p = MakePlan(v, side, fn, fd);
                if (videoBps / p.PixelRate < threshold) continue;
                double val = Value(p);
                if (val > bestValue) { bestValue = val; best = p; }
            }
        }
        return best;
    }

    static VideoPlan SmallestPlan(MediaInfo m, CompressOptions o)
    {
        var v = m.Video!;
        int side = SideCandidates(v, o.Resolution).Min();
        var (fn, fd) = FpsCandidates(v, o.FrameRate).MinBy(f => (double)f.Num / f.Den);
        return MakePlan(v, side, fn, fd);
    }

    /// <summary>The next option down, used when the encoder physically can't shrink the current one further.</summary>
    public static VideoPlan? StepDown(MediaInfo m, CompressOptions o, VideoPlan current)
    {
        var v = m.Video!;
        VideoPlan? best = null;
        double bestValue = double.NegativeInfinity;
        foreach (var side in SideCandidates(v, o.Resolution))
        foreach (var (fn, fd) in FpsCandidates(v, o.FrameRate))
        {
            var p = MakePlan(v, side, fn, fd);
            if (p.PixelRate > current.PixelRate * 0.75) continue;
            double val = Value(p);
            if (val > bestValue) { bestValue = val; best = p; }
        }
        return best;
    }

    /// <summary>Splits the budget and picks the video settings for a given target size.</summary>
    public static EncodePlan Build(MediaInfo m, CompressOptions o, EncoderKind enc, double complexity,
        long targetBytes, AudioPlan audio, long? actualAudioBytes)
    {
        var v = m.Video!;
        double dur = m.Duration;
        double audioBytes = actualAudioBytes ?? audio.Kbps * 125.0 * dur * 1.02;
        double threshold = Threshold(enc, o.Speed, complexity);
        double safety = SafetyMargin(enc);

        var first = FpsCandidates(v, o.FrameRate)[0];
        double fps = (double)first.Num / first.Den;
        VideoPlan video = null!;
        long overhead = 0;
        double videoBps = 0;
        for (int i = 0; i < 2; i++) // overhead depends on the frame rate we pick, so settle it in two rounds
        {
            overhead = EstimateOverhead(dur, fps, audio);
            videoBps = (targetBytes * (1 - safety) - audioBytes - overhead) * 8 / dur;
            VideoPlan? pick = null;
            if (o.Flexible)
            {
                // Flexible mode grew the budget to meet the quality floor, so hold the floor:
                // at least its resolution, at its bits-per-pixel. (If even the max couldn't
                // afford that, this finds nothing and we fall back to plain best effort.)
                // 5% slack: the flexible size was sized from estimated audio, this uses the real audio.
                var (floorSide, floorFps, multiplier) = FloorSpec(o.Floor);
                var (fn, fd) = FpsCandidates(v, o.FrameRate == FrameRateChoice.Auto ? floorFps : o.FrameRate)[0];
                pick = TryChooseVideo(m, o, Math.Max(videoBps, 1), threshold * multiplier * 0.95,
                    Math.Min(o.Resolution ?? floorSide, v.ShortSide), (double)fn / fd);
            }
            video = pick ?? ChooseVideo(m, o, Math.Max(videoBps, 1), threshold);
            fps = video.Fps;
        }
        bool capped = videoBps / video.PixelRate >= CeilingBpp * Efficiency(enc, o.Speed) * complexity;
        return new EncodePlan(enc, audio, video, (long)videoBps, targetBytes, overhead, capped);
    }

    // ---------------------------------------------------------------- flexible size

    public static (int Side, FrameRateChoice Fps, double Multiplier) FloorSpec(QualityFloor f) => f switch
    {
        QualityFloor.Decent => (720, FrameRateChoice.Max30, 1.0),
        QualityFloor.Good => (1080, FrameRateChoice.Max30, 1.4),
        _ => (int.MaxValue, FrameRateChoice.Keep, 2.0),
    };

    /// <summary>
    /// Flexible mode: the smallest size between the target and the max that still meets the quality
    /// floor. Returns the target if it is already enough, the max if even that falls short.
    /// </summary>
    public static long ResolveFlexibleTarget(MediaInfo m, CompressOptions o, EncoderKind enc, double complexity)
    {
        long target = o.TargetBytes;
        if (o.MaxBytes is not long max) return target;
        var v = m.Video!;
        var (floorSide, floorFps, multiplier) = FloorSpec(o.Floor);
        int side = Math.Min(o.Resolution ?? floorSide, v.ShortSide);
        var (fn, fd) = FpsCandidates(v, o.FrameRate == FrameRateChoice.Auto ? floorFps : o.FrameRate)[0];
        var floorPlan = MakePlan(v, side, fn, fd);
        double neededBps = Threshold(enc, o.Speed, complexity) * multiplier * floorPlan.PixelRate;
        double safety = SafetyMargin(enc);

        long size = target;
        for (int i = 0; i < 3; i++) // audio quality depends on the size we settle on
        {
            var audio = PlanAudio(m, o, size * 8.0 / m.Duration / 1000);
            double audioBytes = audio.Kbps * 125.0 * m.Duration * 1.02;
            long overhead = EstimateOverhead(m.Duration, floorPlan.Fps, audio);
            double needed = (neededBps * m.Duration / 8 + audioBytes + overhead) / (1 - safety);
            size = Math.Clamp((long)needed, target, max);
        }
        return size;
    }

    /// <summary>Quick estimate for the UI, before the content has been analyzed.</summary>
    public static EncodePlan? Preview(MediaInfo m, CompressOptions o, GpuSupport gpu, double complexity = 1)
    {
        if (m.Video is null || m.Duration < 0.1) return null;
        var enc = ResolveEncoder(o, gpu);
        long target = o.Flexible ? ResolveFlexibleTarget(m, o, enc, complexity) : o.TargetBytes;
        var audio = PlanAudio(m, o, target * 8.0 / m.Duration / 1000);
        var plan = Build(m, o, enc, complexity, target, audio, null);
        if (plan.VideoBps < MinVideoBps && audio.Enabled)
            plan = Build(m, o, enc, complexity, target, AudioPlan.None, null);
        return plan;
    }

    /// <summary>Smallest target (MB) that can hold this video at all.</summary>
    public static double MinimumMB(MediaInfo m)
    {
        double bytes = (MinVideoBps * 2 * m.Duration / 8 + EstimateOverhead(m.Duration, 10, AudioPlan.None)) / 0.97;
        return Math.Ceiling(bytes / 100_000) / 10;
    }
}
