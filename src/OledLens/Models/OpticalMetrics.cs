namespace OledLens.Models;

/// <summary>
/// Quantitative optical readability scores computed from a camera capture of rendered text.
/// </summary>
public sealed class OpticalMetrics
{
    public double OverallScore { get; init; }
    public double ChromaticFringingScore { get; init; }
    public double HorizontalFringingIndex { get; init; }
    public double VerticalFringingIndex { get; init; }
    public double AcutanceScore { get; init; }
    public double RingingFreedomScore { get; init; }
    public double ContrastBalanceScore { get; init; }
    public double UniformityScore { get; init; }
    public double FocusConfidence { get; init; }
    public double CaptureConfidence { get; init; }
    public double ClippedPixelFraction { get; init; }
    public bool TargetBeaconsLocked { get; init; }
    public List<string> DiagnosticNotes { get; init; } = [];
}
