using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Compactor.Core;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    /// <summary>Runs a tool and captures all of its output (used for ffprobe and quick checks).</summary>
    public static async Task<ProcessResult> CaptureAsync(string exe, IEnumerable<string> args, CancellationToken ct, string? workDir = null)
    {
        using var p = Start(exe, args, workDir);
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using (ct.Register(() => KillQuietly(p)))
            await p.WaitForExitAsync(CancellationToken.None);
        string so = await outTask, se = await errTask;
        ct.ThrowIfCancellationRequested();
        return new ProcessResult(p.ExitCode, so, se);
    }

    /// <summary>Runs ffmpeg with "-progress pipe:1" and reports (seconds encoded, speed) as it goes.</summary>
    public static async Task<ProcessResult> RunFfmpegAsync(string exe, IReadOnlyList<string> args, string? workDir,
        Action<double, double>? onProgress, CancellationToken ct)
    {
        using var p = Start(exe, args, workDir);
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { /* keeps the PC responsive; optional */ }

        var tail = new LinkedList<string>();
        var outTask = Task.Run(async () =>
        {
            double outTime = 0, speed = 0;
            while (await p.StandardOutput.ReadLineAsync() is string line)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq], val = line[(eq + 1)..].Trim();
                if (key == "out_time_us" && long.TryParse(val, out var us) && us >= 0) outTime = us / 1e6;
                else if (key == "speed" && val.EndsWith('x')
                         && double.TryParse(val[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sp)) speed = sp;
                else if (key == "progress") onProgress?.Invoke(outTime, speed);
            }
        });
        var errTask = Task.Run(async () =>
        {
            while (await p.StandardError.ReadLineAsync() is string line)
                lock (tail) { tail.AddLast(line); if (tail.Count > 30) tail.RemoveFirst(); }
        });

        using (ct.Register(() => KillQuietly(p)))
        {
            await p.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(outTask, errTask);
        }
        ct.ThrowIfCancellationRequested();
        string err;
        lock (tail) err = string.Join(Environment.NewLine, tail);
        return new ProcessResult(p.ExitCode, "", err);
    }

    static Process Start(string exe, IEnumerable<string> args, string? workDir)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workDir is not null) psi.WorkingDirectory = workDir;
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new CompactorException($"Couldn't start {Path.GetFileName(exe)}.");
        ChildProcessJob.Track(p);
        return p;
    }

    static void KillQuietly(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
    }
}

/// <summary>
/// Puts every ffmpeg we start into a Windows job object that is closed when this app exits,
/// so encodes never keep running in the background after the app is closed or crashes.
/// </summary>
static class ChildProcessJob
{
    static readonly IntPtr Job = Create();

    public static void Track(Process p)
    {
        if (Job == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Job, p.Handle); } catch (Exception) { }
    }

    static IntPtr Create()
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)len);
            }
            finally { Marshal.FreeHGlobal(ptr); }
            return job;
        }
        catch (Exception) { return IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount,
                     ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
