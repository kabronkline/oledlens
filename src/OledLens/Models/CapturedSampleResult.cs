using System.Windows.Media.Imaging;

namespace OledLens.Models;

/// <summary>
/// Represents a single analyzed camera photo bound to the OS &amp; monitor configuration active during capture.
/// </summary>
public sealed class CapturedSampleResult
{
    public required CalibrationCandidateConfig CandidateConfig { get; init; }
    public required string ImagePath { get; init; }
    public required CaptureMetadata Metadata { get; init; }
    public required OpticalMetrics Metrics { get; init; }
    public BitmapSource? ThumbnailBitmap { get; init; }
    public DateTime CapturedLocalTime { get; init; } = DateTime.Now;

    public string ScoreFormatted => $"{Metrics.OverallScore:0.0}";
    public string FringingFormatted => $"{Metrics.ChromaticFringingScore:0.0}";
    public string AcutanceFormatted => $"{Metrics.AcutanceScore:0.0}";
    public string RingingFormatted => $"{Metrics.RingingFreedomScore:0.0}";
    public string ConfidenceFormatted => $"{Metrics.CaptureConfidence * 100:0}%";
}
