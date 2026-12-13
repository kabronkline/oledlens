namespace OledLens.Models;

/// <summary>
/// Camera &amp; EXIF metadata extracted from an iPhone or local capture for optical weighting and diagnostics.
/// </summary>
public sealed class CaptureMetadata
{
    public string Source { get; init; } = "Unknown";
    public string CameraModel { get; init; } = string.Empty;
    public string LensModel { get; init; } = string.Empty;
    public string LensCategory { get; init; } = "Unknown";
    public double FocalLengthMm { get; init; }
    public int FocalLength35Mm { get; init; }
    public double FNumber { get; init; }
    public int IsoSpeed { get; init; }
    public double ExposureTimeSec { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public DateTime CapturedUtc { get; init; } = DateTime.UtcNow;
    public bool BandingRiskWarning { get; init; }
    public List<string> CaptureWarnings { get; init; } = [];

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(LensCategory) && LensCategory != "Unknown")
            {
                parts.Add(LensCategory);
            }
            if (FocalLength35Mm > 0)
            {
                parts.Add($"{FocalLength35Mm}mm eq");
            }
            if (IsoSpeed > 0)
            {
                parts.Add($"ISO {IsoSpeed}");
            }
            if (ExposureTimeSec > 0)
            {
                parts.Add(ExposureTimeSec < 1.0
                    ? $"1/{Math.Max(1, (int)Math.Round(1.0 / ExposureTimeSec))}s"
                    : $"{ExposureTimeSec:0.0}s");
            }
            if (ImageWidth > 0 && ImageHeight > 0)
            {
                parts.Add($"{ImageWidth}×{ImageHeight}");
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : Source;
        }
    }
}
