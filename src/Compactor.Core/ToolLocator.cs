namespace Compactor.Core;

/// <summary>Finds ffmpeg / ffprobe: next to the app first, then on PATH.</summary>
public static class ToolLocator
{
    public static string? Find(string name)
    {
        string exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        string baseDir = AppContext.BaseDirectory;

        foreach (var dir in new[] { baseDir, Path.Combine(baseDir, "ffmpeg"), Path.Combine(baseDir, "ffmpeg", "bin") })
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p)) return p;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var raw in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string p;
            try { p = Path.Combine(raw.Trim('"'), exe); }
            catch (ArgumentException) { continue; }
            if (File.Exists(p)) return ResolveShim(p, exe);
        }

        if (OperatingSystem.IsWindows())
        {
            var links = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Links", exe);
            if (File.Exists(links)) return links;
        }
        return null;
    }

    // Package managers like Chocolatey and Scoop put tiny launcher "shims" on PATH that start the
    // real exe as a child process. Running the real exe directly makes cancel and priority reliable.
    static string ResolveShim(string found, string exe)
    {
        try
        {
            var shimFile = Path.ChangeExtension(found, ".shim"); // Scoop: path = "C:\...\ffmpeg.exe"
            if (File.Exists(shimFile))
            {
                foreach (var line in File.ReadLines(shimFile))
                {
                    var t = line.Trim();
                    int eq = t.IndexOf('=');
                    if (eq > 0 && t[..eq].Trim().Equals("path", StringComparison.OrdinalIgnoreCase))
                    {
                        var target = t[(eq + 1)..].Trim().Trim('"');
                        if (File.Exists(target)) return target;
                    }
                }
            }

            var dir = Path.GetDirectoryName(found)!; // Chocolatey: ...\chocolatey\bin -> ...\chocolatey\lib\ffmpeg*\...
            var parent = Directory.GetParent(dir);
            if (parent is not null
                && Path.GetFileName(dir).Equals("bin", StringComparison.OrdinalIgnoreCase)
                && parent.Name.Equals("chocolatey", StringComparison.OrdinalIgnoreCase))
            {
                var lib = Path.Combine(parent.FullName, "lib");
                var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true };
                if (Directory.Exists(lib))
                    foreach (var pkg in Directory.EnumerateDirectories(lib, "ffmpeg*"))
                        foreach (var f in Directory.EnumerateFiles(pkg, exe, opts))
                            return f;
            }
        }
        catch (Exception) { /* fall back to the shim, it still works */ }
        return found;
    }
}
