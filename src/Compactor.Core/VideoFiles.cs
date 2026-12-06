using System.Text.RegularExpressions;

namespace Compactor.Core;

/// <param name="Path">Full path of the video.</param>
/// <param name="RelativeDir">For files found inside an added folder: their subfolder relative to it
/// (so results can mirror the folder structure). Null for files added directly.</param>
public sealed record InputFile(string Path, string? RelativeDir);

public static partial class VideoFiles
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".ts", ".mts", ".m2ts",
        ".3gp", ".mpg", ".mpeg", ".ogv", ".gif", ".mxf", ".vob", ".f4v", ".asf", ".divx",
    };

    public static bool IsVideo(string path) => Extensions.Contains(Path.GetExtension(path));

    [GeneratedRegex(@"_\d+(\.\d+)?MB( \(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnOutputName();

    /// <summary>True for files this app produced (e.g. "clip_8MB.mp4"), so re-adding a folder doesn't redo them.</summary>
    public static bool IsOwnOutput(string path) => OwnOutputName().IsMatch(Path.GetFileNameWithoutExtension(path));

    /// <summary>Turns a mix of files and folders into a list of videos.</summary>
    public static List<InputFile> Expand(IEnumerable<string> paths, bool recursive)
    {
        var result = new List<InputFile>();
        foreach (var raw in paths)
        {
            string p;
            try { p = Path.GetFullPath(raw); }
            catch (Exception) { continue; }

            if (Directory.Exists(p))
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true };
                var files = Directory.EnumerateFiles(p, "*", opts)
                    .Where(f => IsVideo(f) && !IsOwnOutput(f))
                    .Order(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    string rel = Path.GetRelativePath(p, Path.GetDirectoryName(f)!);
                    result.Add(new InputFile(f, rel == "." ? "" : rel));
                }
            }
            else if (File.Exists(p))
            {
                result.Add(new InputFile(p, null));
            }
        }
        return result;
    }
}
