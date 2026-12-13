using System.Windows.Media.Imaging;

namespace OledLens.Models;

/// <summary>
/// Ranked aggregate result for a candidate OS + Monitor configuration across one or more camera captures.
/// </summary>
public sealed class OptimizationLeaderboardEntry
{
    public required int Rank { get; init; }
    public required CalibrationCandidateConfig Config { get; init; }
    public required int CaptureCount { get; init; }
    public required double WeightedOverallScore { get; init; }
    public required double AvgFringingScore { get; init; }
    public required double AvgAcutanceScore { get; init; }
    public required double AvgRingingFreedomScore { get; init; }
    public required double AvgContrastBalanceScore { get; init; }
    public required double AvgConfidence { get; init; }
    public BitmapSource? BestThumbnail { get; init; }
    public required string SummaryNotes { get; init; }
    public required string LensBreakdown { get; init; }

    public string OverallFormatted => $"{WeightedOverallScore:0.0}";
    public string FringingFormatted => $"{AvgFringingScore:0.0}";
    public string AcutanceFormatted => $"{AvgAcutanceScore:0.0}";
    public string RingingFormatted => $"{AvgRingingFreedomScore:0.0}";
    public string BalanceFormatted => $"{AvgContrastBalanceScore:0.0}";
    public string ConfidenceFormatted => $"{AvgConfidence * 100:0}%";
}
