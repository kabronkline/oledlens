namespace OledLens.Models;

/// <summary>
/// Curated OLED or LCD font rendering preset.
/// </summary>
public sealed class OledPreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required OledPanelType TargetPanel { get; init; }
    public required string Tagline { get; init; }
    public required string Description { get; init; }
    public required DisplayFontSettings DisplaySettings { get; init; }
    public required GlobalFontSmoothingSettings GlobalSettings { get; init; }
}
