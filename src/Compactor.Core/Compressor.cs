using System.Globalization;
using System.Text;
using static System.FormattableString;

namespace Compactor.Core;

/// <param name="Stage">What is happening right now, e.g. "Pass 2 of 2: encoding".</param>
/// <param name="Fraction">Overall progress for this file, 0 to 1.</param>
/// <param name="Speed">Encoding speed as a multiple of real time (0 when unknown).</param>
public sealed record CompressProgress(string Stage, double Fraction, double Speed);

public sealed record CompressResult(string? OutputPath, long OutputBytes, bool Skipped, string Summary);

public sealed class Compressor(string ffmpeg, string ffprobe)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Lock NamingLock = new();
    static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    public string Ffmpeg { get; } = ffmpeg;
    public string Ffprobe { get; } = ffprobe;
    public GpuSupport Gpu { get; set; } = GpuSupport.None;

    /// <summary>Finds ffmpeg and ffprobe; null if either is missing.</summary>
    public static Compressor? TryCreate()
    {
        var ff = ToolLocator.Find("ffmpeg");
        var fp = ToolLocator.Find("ffprobe");
        return ff is null || fp is null ? null : new Compressor(ff, fp);
    }

    /// <summary>Removes work folders left behind if the app was killed mid-encode.</summary>
    public static void CleanupStaleTemp()
    {
        try
        {
            var root = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TheCompactor"));
            if (!root.Exists) return;
            foreach (var dir in root.EnumerateDirectories())
                if (dir.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-12))
                    try { dir.Delete(true); } catch (Exception) { /* in use by another instance */ }
        }
        catch (Exception) { }
    }

    public async Task DetectGpuAsync(CancellationToken ct = default)
    {
        var h264 = TestEncoderAsync("h264_nvenc", ct);
        var hevc = TestEncoderAsync("hevc_nvenc", ct);
        Gpu = new GpuSupport(await h264, await hevc);
    }

    async Task<bool> TestEncoderAsync(string encoder, CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.CaptureAsync(Ffmpeg,
                ["-hide_banner", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=black:s=256x144:d=0.2",
                 "-c:v", encoder, "-f", "null", "-"], ct);
            return r.ExitCode == 0;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    public Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default) =>
        MediaProbe.ProbeAsync(Ffprobe, path, ct);

    /// <summary>Compresses one video. Throws <see cref="CompactorException"/> with a readable message on failure.</summary>
    public Task<CompressResult> CompressAsync(string input, CompressOptions options,
        IProgress<CompressProgress>? progress = null, Action<string>? log = null, CancellationToken ct = default) =>
        new Job(this, options, progress, log, ct).RunAsync(input);

    sealed class Job(Compressor c, CompressOptions o, IProgress<CompressProgress>? progress, Action<string>? log, CancellationToken ct)
    {
        MediaInfo m = null!;
        string tmp = "";
        string stage = "";
        double stageFrom, stageTo;

        // Current encode settings (they can change between attempts).
        EncoderKind enc;
        VideoPlan vp = null!;
        long bitrate;
        bool capped, tonemap, tagBt709;
        string? audioFile;

        void Info(string s) => log?.Invoke(s);

        void Stage(string name, double from, double to)
        {
            stage = name; stageFrom = from; stageTo = to;
            progress?.Report(new CompressProgress(name, from, 0));
        }

        void Sub(double fraction, double speed) =>
            progress?.Report(new CompressProgress(stage, stageFrom + (stageTo - stageFrom) * Math.Clamp(fraction, 0, 1), speed));

        public async Task<CompressResult> RunAsync(string input)
        {
            Stage("Reading file", 0, 0.01);
            m = await MediaProbe.ProbeAsync(c.Ffprobe, input, ct);
            var v = m.Video ?? throw new CompactorException("This file has no video stream.");
            if (m.Duration < 0.1) throw new CompactorException("Couldn't tell how long this video is.");

            Info($"Source: {v.DisplayWidth}×{v.DisplayHeight} @ {Fmt.Fps(v.Fps)} · {Fmt.Duration(m.Duration)} · " +
                 $"{Fmt.Size(m.SizeBytes)} ({Fmt.Kbps(m.TotalKbps)}) · {v.Codec}{(v.IsHdr ? " HDR" : "")}" +
                 (m.Audio is null ? " · no audio" : $" + {m.Audio.Codec}"));

            long target = o.TargetBytes;
            if (m.SizeBytes <= target && EncodePlanner.IsShareable(m))
                return Skipped($"Already {Fmt.Size(m.SizeBytes)}, under the target. Nothing to do.");

            enc = EncodePlanner.ResolveEncoder(o, c.Gpu);
            if (o.UseGpu && !enc.IsGpu())
                Info(o.Codec == VideoCodecChoice.AV1
                    ? "This GPU can't encode AV1, using the CPU instead."
                    : "NVIDIA encoder not available, using the CPU instead.");

            tmp = Path.Combine(Path.GetTempPath(), "TheCompactor", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                Stage("Analyzing content", 0.01, 0.05);
                double complexity = await MeasureComplexityAsync();

                if (o.MaxBytes is long max)
                {
                    long flexible = EncodePlanner.ResolveFlexibleTarget(m, o, enc, complexity);
                    string floor = o.Floor.ToString().ToLowerInvariant();
                    if (flexible <= target)
                        Info($"Flexible size: {Fmt.Size(target)} is enough for {floor} quality.");
                    else
                    {
                        if (flexible >= m.SizeBytes && m.SizeBytes <= max && EncodePlanner.IsShareable(m))
                            return Skipped($"Already {Fmt.Size(m.SizeBytes)}: within your max, and shrinking it would fall below {floor} quality.");
                        flexible = Math.Min(flexible, Math.Max(target, (long)(m.SizeBytes * 0.95)));
                        Info(flexible >= max
                            ? $"Flexible size: even your max ({Fmt.Size(max)}) is tight for {floor} quality, so using all of it."
                            : $"Flexible size: raised the target to {Fmt.Size(flexible)} to keep {floor} quality.");
                        target = flexible;
                    }
                }

                var audio = EncodePlanner.PlanAudio(m, o, target * 8.0 / m.Duration / 1000);
                var plan = EncodePlanner.Build(m, o, enc, complexity, target, audio, null);
                if (plan.VideoBps < EncodePlanner.MinVideoBps && audio.Enabled)
                {
                    Info("The budget is too tight for audio, so the audio track is dropped.");
                    audio = AudioPlan.None;
                    plan = EncodePlanner.Build(m, o, enc, complexity, target, audio, null);
                }
                if (plan.VideoBps < EncodePlanner.MinVideoBps)
                    throw new CompactorException(
                        $"{Fmt.Size(target)} is too small for a {Fmt.Duration(m.Duration)} video. " +
                        $"Try at least {EncodePlanner.MinimumMB(m).ToString("0.#", Inv)} MB.");

                long audioBytes = 0;
                if (audio.Enabled)
                {
                    Stage("Encoding audio", 0.05, 0.09);
                    (audioFile, audioBytes) = await EncodeAudioAsync(audio);
                    if (audioFile is null) audio = AudioPlan.None;
                    plan = EncodePlanner.Build(m, o, enc, complexity, target, audio, audioBytes);
                }

                Info($"Plan: {plan.Video.Describe()} · {enc.Display()} at {Fmt.Kbps(plan.VideoBps / 1000.0)}" +
                     (plan.QualityCapped ? " max (plenty of room, so encoding by quality)" : "") + $" · {audio}");

                var (file, size) = await EncodeVideoAsync(plan, audio, audioBytes, target);
                string outPath = PlaceOutput(input, file, size);
                Stage("Done", 1, 1);
                Info($"Done: {Path.GetFileName(outPath)}, {Fmt.Size(size)} ({size * 100.0 / target:0.#}% of the target)");
                return new CompressResult(outPath, size, false,
                    $"{Fmt.Size(size)} · {vp.Width}×{vp.Height} @ {Fmt.Fps(vp.Fps)} · {enc.Display()} · {audio}");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch (Exception) { }
            }
        }

        CompressResult Skipped(string message)
        {
            Info(message);
            return new CompressResult(null, m.SizeBytes, true, message);
        }

        List<string> BaseArgs() => ["-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-progress", "pipe:1", "-nostats"];

        Task<ProcessResult> RunFfmpegAsync(List<string> args, double mediaSeconds) =>
            ProcessRunner.RunFfmpegAsync(c.Ffmpeg, args, tmp, (t, speed) => Sub(t / mediaSeconds, speed), ct);

        // ------------------------------------------------------------ analysis

        /// <summary>
        /// Encodes a few short samples at a fixed quality and measures the bitrate. Busy footage
        /// (games, sports, confetti) needs more bits than a talking head, so it gets a lower resolution.
        /// </summary>
        async Task<double> MeasureComplexityAsync()
        {
            try
            {
                var v = m.Video!;
                double seg = 2.0;
                var starts = new List<double>();
                if (m.Duration <= 12) { starts.Add(0); seg = Math.Min(m.Duration, 10); }
                else
                {
                    int k = Math.Clamp((int)(m.Duration / 15), 3, 6);
                    for (int i = 0; i < k; i++) starts.Add(Math.Max(0, (i + 0.5) * m.Duration / k - seg / 2));
                }

                var (w, h) = EncodePlanner.Dimensions(v, Math.Min(360, v.ShortSide));
                var (fn, fd) = EncodePlanner.FpsCandidates(v, FrameRateChoice.Max30)[0];
                string probe = Path.Combine(tmp, "probe.mkv");

                var a = BaseArgs();
                foreach (var s in starts)
                    a.AddRange(["-ss", s.ToString("0.###", Inv), "-t", seg.ToString("0.###", Inv), "-i", m.Path]);
                var fc = new StringBuilder();
                for (int i = 0; i < starts.Count; i++)
                    fc.Append(Invariant($"[{i}:{v.Index}]fps={fn}/{fd},scale={w}:{h}:flags=bilinear,setsar=1,format=yuv420p[v{i}];"));
                for (int i = 0; i < starts.Count; i++) fc.Append(Invariant($"[v{i}]"));
                fc.Append(Invariant($"concat=n={starts.Count}:v=1:a=0[out]"));
                a.AddRange(["-filter_complex", fc.ToString(), "-map", "[out]",
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "26", "-an", "-f", "matroska", probe]);

                double total = seg * starts.Count;
                var r = await RunFfmpegAsync(a, total);
                if (r.ExitCode != 0 || !File.Exists(probe))
                {
                    Info("Content check failed, assuming typical content.");
                    return 1;
                }

                double kbps = new FileInfo(probe).Length * 8 / total / 1000;
                double fps = (double)fn / fd;
                double normalized = kbps * Math.Pow(30 / fps, 0.7) * Math.Pow(640.0 * 360 / (w * h), 0.75);
                double complexity = Math.Clamp(Math.Sqrt(normalized / EncodePlanner.ProbeReferenceKbps), 0.5, 2.0);
                string label = complexity switch
                {
                    < 0.75 => "simple, little motion",
                    < 1.2 => "typical",
                    < 1.6 => "busy",
                    _ => "very busy, lots of motion and detail",
                };
                Info($"Content complexity: {complexity:0.00} ({label})");
                return complexity;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Info($"Content check failed ({ex.Message}), assuming typical content.");
                return 1;
            }
        }

        // ------------------------------------------------------------ audio

        async Task<(string? File, long Bytes)> EncodeAudioAsync(AudioPlan a)
        {
            string file = Path.Combine(tmp, "audio.mp4");
            var args = BaseArgs();
            args.AddRange(["-i", m.Path, "-map", Invariant($"0:{m.Audio!.Index}"), "-vn", "-sn", "-dn",
                           "-map_metadata", "-1", "-map_chapters", "-1", "-ac", a.Channels.ToString(Inv)]);
            if (a.IsOpus)
                args.AddRange(["-c:a", "libopus", "-b:a", Invariant($"{a.Kbps}k"), "-vbr", "on",
                               "-frame_duration", a.FrameMs.ToString(Inv), "-application", "audio"]);
            else
            {
                args.AddRange(["-c:a", "aac", "-b:a", Invariant($"{a.Kbps}k")]);
                if (m.Audio.SampleRate > 48000) args.AddRange(["-ar", "48000"]);
            }
            args.Add(file);

            var r = await RunFfmpegAsync(args, m.Duration);
            if (r.ExitCode != 0 || !File.Exists(file))
            {
                Info("Couldn't convert the audio, continuing without it. " + LastLines(r.StdErr, 1));
                return (null, 0);
            }
            return (file, new FileInfo(file).Length);
        }

        // ------------------------------------------------------------ video

        async Task<(string File, long Size)> EncodeVideoAsync(EncodePlan plan, AudioPlan audio, long audioBytes, long target)
        {
            var v = m.Video!;
            vp = plan.Video;
            bitrate = plan.VideoBps;
            capped = plan.QualityCapped;
            tonemap = v.IsHdr;
            // Untagged HD video is BT.709; say so, or players may assume SD colors after we downscale.
            tagBt709 = !tonemap && string.IsNullOrEmpty(v.ColorSpace) && v.ShortSide >= 720;

            bool havePass1 = false, triedUndershoot = false;
            string? best = null;
            long bestSize = 0;
            VideoPlan bestPlan = vp;
            EncoderKind bestEnc = enc;
            long? lastOver = null;

            for (int attempt = 1; attempt <= 6; attempt++)
            {
                bool twoPass = enc.IsTwoPass() && !capped;
                string retry = attempt == 1 ? "" : $" (retry {attempt - 1})";
                if (twoPass && !havePass1)
                {
                    Stage($"Pass 1 of 2: analyzing{retry}", 0.09, 0.33);
                    await RunVideoPassAsync(1, null);
                    havePass1 = true;
                }

                string outFile = Path.Combine(tmp, Invariant($"video{attempt}.mp4"));
                Stage(twoPass ? $"Pass 2 of 2: encoding{retry}" : $"Encoding{retry}", twoPass ? 0.33 : 0.09, 1.0);
                await RunVideoPassAsync(twoPass ? 2 : 0, outFile);

                long size = new FileInfo(outFile).Length;
                Info($"Attempt {attempt}: {vp.Describe()} at {Fmt.Kbps(bitrate / 1000.0)}{(capped ? " max" : "")} " +
                     $"→ {Fmt.Size(size)} ({size * 100.0 / target:0.0}% of target)");

                double fixedBytes = audioBytes + EncodePlanner.EstimateOverhead(m.Duration, vp.Fps, audio);
                double scale = (target * 0.985 - fixedBytes) / Math.Max(1, size - fixedBytes);

                if (size <= target)
                {
                    if (best is null || size > bestSize)
                    {
                        if (best is not null) TryDelete(best);
                        (best, bestSize, bestPlan, bestEnc) = (outFile, size, vp, enc);
                    }
                    else TryDelete(outFile);

                    if (capped || triedUndershoot || size >= target * 0.92) break;
                    // Came out well under: spend the leftover space on quality.
                    triedUndershoot = true;
                    bitrate = (long)(bitrate * Math.Clamp(scale, 1.0, 1.6));
                    continue;
                }

                TryDelete(outFile);
                if (best is not null) break; // an earlier attempt already fits
                if (capped)
                {
                    capped = false;
                    Info("Quality-based encode came out too big, switching to exact two-pass.");
                    continue;
                }
                if (enc.IsGpu() && attempt >= 2)
                {
                    enc = enc.CpuEquivalent();
                    havePass1 = false;
                    bitrate = plan.VideoBps;
                    Info("The GPU encoder keeps overshooting at this size, switching to the CPU encoder.");
                    continue;
                }
                if (lastOver is long prev && size > prev * 0.97)
                {
                    var lower = EncodePlanner.StepDown(m, o, vp);
                    if (lower is null) break;
                    Info($"The encoder can't make {vp.Describe()} any smaller, dropping to {lower.Describe()}.");
                    vp = lower;
                    havePass1 = false;
                }
                lastOver = size;
                bitrate = (long)(bitrate * Math.Clamp(scale, 0.3, 0.97));
            }

            if (best is null)
                throw new CompactorException(
                    $"Couldn't get this video under {Fmt.Size(target)}. Try a bigger target, a lower resolution, or audio off.");
            vp = bestPlan;
            enc = bestEnc;
            return (best, bestSize);
        }

        async Task RunVideoPassAsync(int pass, string? outFile)
        {
            var r = await RunFfmpegAsync(BuildVideoArgs(pass, outFile), m.Duration);
            if (r.ExitCode != 0 && tonemap)
            {
                Info("HDR tone-mapping failed on this file, encoding without it (colors may look flat).");
                tonemap = false;
                r = await RunFfmpegAsync(BuildVideoArgs(pass, outFile), m.Duration);
            }
            if (r.ExitCode != 0)
                throw new CompactorException("ffmpeg failed: " + LastLines(r.StdErr, 3));
        }

        /// <param name="pass">1 = analysis pass, 2 = final pass, 0 = single pass.</param>
        List<string> BuildVideoArgs(int pass, string? outFile)
        {
            var v = m.Video!;
            bool withAudio = pass != 1 && audioFile is not null;
            var a = BaseArgs();
            a.AddRange(["-i", m.Path]);
            if (withAudio) a.AddRange(["-i", audioFile!]);
            a.AddRange(["-map", Invariant($"0:{v.Index}")]);
            if (withAudio) a.AddRange(["-map", "1:a:0", "-c:a", "copy"]);
            else a.Add("-an");
            // Drop subtitles, data tracks, chapters and metadata (which also removes phone GPS tags).
            a.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1"]);
            a.AddRange(["-vf", BuildFilter()]);
            a.AddRange(EncoderArgs(pass));
            int gop = (int)Math.Clamp(Math.Round(vp.Fps * 10), 30, 600); // a keyframe at least every ~10 s
            a.AddRange(["-g", gop.ToString(Inv)]);
            if (tonemap || tagBt709)
                a.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);
            if (pass == 1) a.AddRange(["-f", "null", NullDevice]);
            else a.AddRange(["-movflags", "+faststart", outFile!]);
            return a;
        }

        string BuildFilter()
        {
            var f = new List<string> { Invariant($"fps={vp.FpsNum}/{vp.FpsDen}") };
            if (vp.NeedsScale) f.Add(Invariant($"scale={vp.Width}:{vp.Height}:flags=lanczos"));
            if (tonemap)
                f.Add("zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709," +
                      "tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
            f.Add("setsar=1");
            f.Add(enc.TenBit() ? "format=yuv420p10le" : "format=yuv420p");
            return string.Join(',', f);
        }

        List<string> EncoderArgs(int pass)
        {
            string br = bitrate.ToString(Inv), buf = (bitrate * 2).ToString(Inv);
            string passNo = pass.ToString(Inv);
            string? threads = o.Threads > 0 ? o.Threads.ToString(Inv) : null;
            var a = new List<string>();
            switch (enc)
            {
                case EncoderKind.X264:
                    a.AddRange(["-c:v", "libx264", "-preset",
                        o.Speed switch { SpeedChoice.Fast => "veryfast", SpeedChoice.Balanced => "medium", _ => "slower" },
                        "-x264-params", "aq-mode=3"]); // aq-mode 3 protects dark scenes from banding
                    if (capped) a.AddRange(["-crf", "18", "-maxrate", br, "-bufsize", buf]);
                    else
                    {
                        a.AddRange(["-b:v", br]);
                        if (pass > 0) a.AddRange(["-pass", passNo, "-passlogfile", "x264pass"]);
                    }
                    if (threads is not null) a.AddRange(["-threads", threads]);
                    break;

                case EncoderKind.X265:
                {
                    var p = new List<string> { "aq-mode=3", "log-level=error" };
                    if (!capped && pass > 0)
                    {
                        p.Add("pass=" + passNo);
                        p.Add("stats=x265pass.log");
                        if (pass == 1) p.Add("slow-firstpass=0");
                    }
                    if (threads is not null) p.Add("pools=" + threads);
                    a.AddRange(["-c:v", "libx265", "-preset",
                        o.Speed switch { SpeedChoice.Fast => "fast", SpeedChoice.Balanced => "medium", _ => "slow" },
                        "-tag:v", "hvc1", "-x265-params", string.Join(':', p)]);
                    if (capped) a.AddRange(["-crf", "20", "-maxrate", br, "-bufsize", buf]);
                    else a.AddRange(["-b:v", br]);
                    break;
                }

                case EncoderKind.Aom:
                    a.AddRange(["-c:v", "libaom-av1", "-cpu-used",
                        o.Speed switch { SpeedChoice.Fast => "8", SpeedChoice.Balanced => "6", _ => "4" },
                        "-row-mt", "1", "-tiles", vp.Width * vp.Height >= 1280 * 720 ? "2x2" : "1x1"]);
                    if (capped) a.AddRange(["-crf", "28", "-b:v", br]); // constrained quality: crf, capped at b:v
                    else
                    {
                        a.AddRange(["-b:v", br]);
                        if (pass > 0) a.AddRange(["-pass", passNo, "-passlogfile", "aompass"]);
                    }
                    if (threads is not null) a.AddRange(["-threads", threads]);
                    break;

                default: // NVENC (single run; the GPU does its own internal two-pass)
                {
                    bool hevc = enc == EncoderKind.NvencHevc;
                    a.AddRange(["-c:v", hevc ? "hevc_nvenc" : "h264_nvenc", "-preset",
                        o.Speed switch { SpeedChoice.Fast => "p4", SpeedChoice.Balanced => "p6", _ => "p7" },
                        "-tune", "hq", "-rc", "vbr", "-multipass", "fullres", "-spatial-aq", "1", "-temporal-aq", "1",
                        "-rc-lookahead", "32", "-bf", "3"]);
                    if (hevc) a.AddRange(["-tag:v", "hvc1"]);
                    if (capped) a.AddRange(["-cq", hevc ? "23" : "21", "-b:v", "0", "-maxrate", br, "-bufsize", buf]);
                    else a.AddRange(["-b:v", br, "-maxrate", (bitrate * 3 / 2).ToString(Inv), "-bufsize", buf]);
                    break;
                }
            }
            return a;
        }

        // ------------------------------------------------------------ output

        string PlaceOutput(string input, string file, long size)
        {
            lock (NamingLock) // parallel jobs may want the same name
            {
                if (!string.IsNullOrWhiteSpace(o.OutputFile))
                {
                    string exact = Path.GetFullPath(o.OutputFile);
                    Directory.CreateDirectory(Path.GetDirectoryName(exact)!);
                    File.Move(file, exact, overwrite: true);
                    return exact;
                }

                string dir = string.IsNullOrWhiteSpace(o.OutputFolder)
                    ? Path.GetDirectoryName(Path.GetFullPath(input))!
                    : o.OutputFolder;
                Directory.CreateDirectory(dir);
                double labelMB = o.Flexible ? Math.Ceiling(size / 1e6) : o.TargetMB;
                string stem = $"{Path.GetFileNameWithoutExtension(input)}_{labelMB.ToString("0.##", Inv)}MB";
                string path = Path.Combine(dir, stem + ".mp4");
                for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, Invariant($"{stem} ({n}).mp4"));
                File.Move(file, path);
                return path;
            }
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception) { }
        }

        static string LastLines(string s, int n) =>
            string.Join(" | ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(n));
    }
}
