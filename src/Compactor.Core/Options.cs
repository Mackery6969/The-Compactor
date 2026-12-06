namespace Compactor.Core;

public enum VideoCodecChoice { H264, H265, AV1 }
public enum SpeedChoice { Fast, Balanced, Quality }
public enum AudioChoice { Auto, Off }
public enum FrameRateChoice { Auto, Keep, Max30, Max24 }

/// <summary>Used by flexible size mode: the lowest quality you are willing to accept.</summary>
public enum QualityFloor { Decent, Good, High }

public sealed class CompressOptions
{
    /// <summary>The size to aim for, in MB (1 MB = 1,000,000 bytes, so it is also under the limit
    /// on sites that count 1 MB as 1,048,576 bytes).</summary>
    public double TargetMB { get; set; } = 8;

    /// <summary>Flexible mode: if hitting <see cref="TargetMB"/> would push quality below
    /// <see cref="Floor"/>, allow the file to grow up to this many MB. Null = strict target.</summary>
    public double? MaxMB { get; set; }

    public QualityFloor Floor { get; set; } = QualityFloor.Good;
    public VideoCodecChoice Codec { get; set; } = VideoCodecChoice.H264;
    public SpeedChoice Speed { get; set; } = SpeedChoice.Balanced;
    public bool UseGpu { get; set; }
    public AudioChoice Audio { get; set; } = AudioChoice.Auto;

    /// <summary>Force the short side in pixels (720 = 720p). Null = automatic.</summary>
    public int? Resolution { get; set; }

    public FrameRateChoice FrameRate { get; set; } = FrameRateChoice.Auto;

    /// <summary>CPU threads per encode. 0 = let the encoder decide (best when encoding one at a time).</summary>
    public int Threads { get; set; }

    /// <summary>Folder for results. Null or empty = next to the original.</summary>
    public string? OutputFolder { get; set; }

    /// <summary>Exact output file path. Overrides <see cref="OutputFolder"/>.</summary>
    public string? OutputFile { get; set; }

    public long TargetBytes => ToBytes(TargetMB);
    public long? MaxBytes => MaxMB is double m && m > TargetMB ? ToBytes(m) : null;
    public bool Flexible => MaxBytes is not null;

    public CompressOptions Clone() => (CompressOptions)MemberwiseClone();
    public static long ToBytes(double mb) => (long)Math.Round(mb * 1_000_000);
}

/// <summary>An error with a message that is safe and useful to show to the user.</summary>
public sealed class CompactorException(string message) : Exception(message);
