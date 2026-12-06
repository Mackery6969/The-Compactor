namespace Compactor.Core;

/// <summary>Human-friendly formatting for sizes, durations and bitrates.</summary>
public static class Fmt
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1e9:0.00} GB",
        >= 1_000_000 => $"{bytes / 1e6:0.00} MB",
        _ => $"{bytes / 1e3:0} KB",
    };

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string Kbps(double kbps) => kbps >= 1000 ? $"{kbps / 1000:0.0#} Mbps" : $"{kbps:0} kbps";

    public static string Fps(double fps) => $"{fps:0.##} fps";
}
