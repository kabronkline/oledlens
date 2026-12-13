namespace OledLens.Models;

/// <summary>
/// Combined OS DirectWrite/GDI font configuration and optional DDC/CI monitor hardware settings
/// evaluated as one candidate during a camera calibration sweep.
/// </summary>
public sealed class CalibrationCandidateConfig
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required DisplayFontSettings DisplaySettings { get; init; }
    public required GlobalFontSmoothingSettings GlobalSettings { get; init; }
    public MonitorHardwareSettings? HardwareSettings { get; init; }

    public string ParameterSummary
    {
        get
        {
            string os = $"{DisplaySettings.EffectiveModeSummary} · Γ {DisplaySettings.GammaFormatted} · EC {DisplaySettings.GrayscaleEnhancedContrastFormatted}";
            return HardwareSettings is { IsSupported: true } hw
                ? $"{os} | OSD: {hw.Summary}"
                : os;
        }
    }
}
