namespace OledLens.Models;

/// <summary>
/// Snapshot of per-monitor DirectWrite settings and global GDI font smoothing settings.
/// </summary>
public sealed class SettingsBackup
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required DateTime CreatedUtc { get; init; }
    public bool IsOriginal { get; init; }
    public Dictionary<string, DisplayFontSettings> DisplaySettingsByKey { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public GlobalFontSmoothingSettings GlobalSettings { get; init; } = GlobalFontSmoothingSettings.WindowsDefault();

    public string CreatedLocalFormatted => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public int DisplayCount => DisplaySettingsByKey.Count;
}
