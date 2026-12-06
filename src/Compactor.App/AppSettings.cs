using System.Text.Json;
using System.Text.Json.Serialization;
using Compactor.Core;

namespace Compactor.App;

/// <summary>Remembers your choices between runs (%AppData%\TheCompactor\settings.json).</summary>
sealed class AppSettings
{
    public double TargetMB { get; set; } = 8;
    public bool FlexibleEnabled { get; set; }
    public double MaxMB { get; set; } = 50;
    public QualityFloor Floor { get; set; } = QualityFloor.Good;
    public VideoCodecChoice Codec { get; set; } = VideoCodecChoice.H264;
    public SpeedChoice Speed { get; set; } = SpeedChoice.Balanced;
    public bool UseGpu { get; set; }
    public int Resolution { get; set; } // 0 = auto
    public FrameRateChoice FrameRate { get; set; } = FrameRateChoice.Auto;
    public AudioChoice Audio { get; set; } = AudioChoice.Auto;
    public string OutputFolder { get; set; } = "";
    public int Jobs { get; set; } = 1;
    public bool IncludeSubfolders { get; set; } = true;
    public bool ShowDetails { get; set; } = true;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TheCompactor", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch (Exception) { /* corrupt or old settings: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception) { /* not worth bothering the user about */ }
    }
}
