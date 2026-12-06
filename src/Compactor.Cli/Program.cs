using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Compactor.Core;

return await Cli.RunAsync(args);

static class Cli
{
    const string Usage = """
        The Compactor: shrink videos to a target file size.

        Usage: compactor <video or folder> [more...] [options]

          -s, --size <MB>       Target size in MB (default 8)
          -m, --max <MB>        Flexible size: allow up to this much if the target would hurt quality
          -q, --floor <level>   Quality floor for --max: decent | good | high (default good)
          -c, --codec <codec>   h264 | h265 | av1 (default h264)
              --speed <speed>   fast | balanced | quality (default balanced)
              --gpu             Use the NVIDIA GPU encoder (H.264 / H.265)
              --res <lines>     Force a resolution: 2160, 1440, 1080, 720, 480, 360 ... (default auto)
              --fps <mode>      auto | keep | 30 | 24 (default auto)
              --no-audio        Drop the audio track
          -j, --jobs <n>        Encode n videos at the same time (default 1)
          -r, --recursive       Include subfolders when a folder is given
          -o, --out <path>      Output folder (or an .mp4 file name when there is one input)
          -h, --help            Show this help

        Examples:
          compactor clip.mp4                       -> clip_8MB.mp4 next to the original
          compactor clip.mp4 -s 25 -c h265
          compactor "D:\Recordings" -r -s 100 -m 500 -q good -j 2 -o "D:\Compressed"
        """;

    static readonly Lock ConsoleLock = new();

    public static async Task<int> RunAsync(string[] args)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (IOException) { }
        var o = new CompressOptions();
        var inputs = new List<string>();
        int jobs = 1;
        bool recursive = false;
        string? outPath = null;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
                switch (a.ToLowerInvariant())
                {
                    case "-h": case "--help": case "/?": Console.WriteLine(Usage); return 0;
                    case "-s": case "--size": o.TargetMB = Number(Next()); break;
                    case "-m": case "--max": o.MaxMB = Number(Next()); break;
                    case "-q": case "--floor": o.Floor = Enum.Parse<QualityFloor>(Next(), true); break;
                    case "-c": case "--codec":
                        o.Codec = Next().ToLowerInvariant() switch
                        {
                            "h264" or "avc" or "x264" => VideoCodecChoice.H264,
                            "h265" or "hevc" or "x265" => VideoCodecChoice.H265,
                            "av1" => VideoCodecChoice.AV1,
                            var x => throw new ArgumentException($"Unknown codec '{x}'."),
                        };
                        break;
                    case "--speed": o.Speed = Enum.Parse<SpeedChoice>(Next(), true); break;
                    case "--gpu": o.UseGpu = true; break;
                    case "--res":
                        string res = Next().TrimEnd('p', 'P');
                        o.Resolution = res.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : (int)Number(res);
                        break;
                    case "--fps":
                        o.FrameRate = Next().ToLowerInvariant() switch
                        {
                            "auto" => FrameRateChoice.Auto,
                            "keep" => FrameRateChoice.Keep,
                            "30" => FrameRateChoice.Max30,
                            "24" => FrameRateChoice.Max24,
                            var x => throw new ArgumentException($"Unknown --fps value '{x}'."),
                        };
                        break;
                    case "--no-audio": o.Audio = AudioChoice.Off; break;
                    case "-j": case "--jobs": jobs = Math.Clamp((int)Number(Next()), 1, 16); break;
                    case "-r": case "--recursive": recursive = true; break;
                    case "-o": case "--out": outPath = Next(); break;
                    default:
                        if (a.StartsWith('-') && !File.Exists(a) && !Directory.Exists(a))
                            throw new ArgumentException($"Unknown option '{a}'.");
                        inputs.Add(a);
                        break;
                }
            }
            if (o.TargetMB <= 0) throw new ArgumentException("--size must be more than 0.");
            if (o.MaxMB is double mx && mx < o.TargetMB) throw new ArgumentException("--max must be at least --size.");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Run 'compactor --help' for usage.");
            return 2;
        }

        if (inputs.Count == 0) { Console.WriteLine(Usage); return 2; }

        var compressor = Compressor.TryCreate();
        if (compressor is null)
        {
            Console.Error.WriteLine("ffmpeg / ffprobe not found. Install with:  winget install Gyan.FFmpeg");
            Console.Error.WriteLine("or put ffmpeg.exe and ffprobe.exe next to compactor.exe.");
            return 3;
        }
        if (o.UseGpu) await compressor.DetectGpuAsync();

        var files = VideoFiles.Expand(inputs, recursive);
        if (files.Count == 0) { Console.Error.WriteLine("No videos found."); return 2; }

        bool exactFile = outPath is not null && files.Count == 1 && !Directory.Exists(outPath)
                         && Path.GetExtension(outPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        if (jobs > 1) o.Threads = Math.Max(2, Environment.ProcessorCount / jobs);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        Console.WriteLine($"{files.Count} video(s) · target {o.TargetMB} MB" +
                          (o.MaxMB is double max ? $" (up to {max} MB for {o.Floor.ToString().ToLowerInvariant()} quality)" : "") +
                          $" · {o.Codec} {o.Speed.ToString().ToLowerInvariant()}" + (jobs > 1 ? $" · {jobs} at a time" : ""));

        var status = new ConcurrentDictionary<string, string>();
        int done = 0, failed = 0;
        var sw = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(jobs);
        using var timer = new Timer(_ => DrawStatus(status, done, files.Count), null, 500, 500);

        var tasks = files.Select(async file =>
        {
            await gate.WaitAsync(cts.Token);
            string name = Path.GetFileName(file.Path);
            try
            {
                var opts = o.Clone();
                if (exactFile) opts.OutputFile = outPath;
                else if (outPath is not null) opts.OutputFolder = Path.Combine(outPath, file.RelativeDir ?? "");
                status[name] = "starting";
                var progress = new Reporter<CompressProgress>(p => status[name] = $"{p.Fraction * 100:0}%");
                var result = await compressor.CompressAsync(file.Path, opts, progress, msg => Print($"[{name}] {msg}"), cts.Token);
                Print(result.Skipped ? $"[{name}] skipped" : $"[{name}] ✓ {result.OutputPath}  ({result.Summary})");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                Print($"[{name}] ✗ {ex.Message}");
            }
            finally
            {
                status.TryRemove(name, out _);
                Interlocked.Increment(ref done);
                gate.Release();
            }
        }).ToList();

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException)
        {
            Print("Canceled.");
            return 130;
        }
        timer.Change(Timeout.Infinite, Timeout.Infinite);
        Print($"Finished {files.Count - failed} of {files.Count} in {Fmt.Duration(sw.Elapsed.TotalSeconds)}" +
              (failed > 0 ? $", {failed} failed." : "."));
        return failed > 0 ? 1 : 0;
    }

    static double Number(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    static void Print(string line)
    {
        lock (ConsoleLock)
        {
            ClearLine();
            Console.WriteLine(line);
        }
    }

    static void DrawStatus(ConcurrentDictionary<string, string> status, int done, int total)
    {
        if (Console.IsOutputRedirected || status.IsEmpty) return;
        lock (ConsoleLock)
        {
            string line = $"[{done}/{total} done] " + string.Join("  ", status.Select(kv => $"{Trim(kv.Key, 28)} {kv.Value}"));
            ClearLine();
            Console.Write(Trim(line, Math.Max(20, Console.WindowWidth - 1)));
        }
    }

    static void ClearLine()
    {
        if (Console.IsOutputRedirected) return;
        Console.Write('\r' + new string(' ', Math.Max(0, Console.WindowWidth - 1)) + '\r');
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    sealed class Reporter<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
