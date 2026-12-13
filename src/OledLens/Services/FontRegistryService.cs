using System.Text.RegularExpressions;
using Microsoft.Win32;
using OledLens.Models;

namespace OledLens.Services;

public sealed record RegistryInspectorEntry(string Scope, string KeyPath, string ValueName, string ValueData);

public interface IFontRegistryService
{
    DisplayFontSettings ReadDisplaySettings(string displayKey);
    GlobalFontSmoothingSettings ReadGlobalSmoothingSettings();
    void ApplyDisplaySettings(string displayKey, DisplayFontSettings settings);
    void RestoreDisplaySettings(string displayKey, DisplayFontSettings snapshot);
    void ClearDisplayOverrides(string displayKey);
    bool HasHklmOverrides(string displayKey, out string summary);
    void ApplyGlobalSmoothing(GlobalFontSmoothingSettings settings);
    IReadOnlyList<string> GetConfiguredDisplayKeys();
    IReadOnlyList<RegistryInspectorEntry> GetRegistryInspectorEntries(IEnumerable<string> activeDisplayKeys);
}

/// <summary>
/// Reads and writes per-monitor DirectWrite settings (Avalon.Graphics\DISPLAY#) with HKLM fallback visibility
/// and global GDI font smoothing settings (Control Panel\Desktop + SystemParametersInfo).
/// </summary>
public sealed partial class FontRegistryService : IFontRegistryService
{
    public const string AvalonGraphicsRoot = @"SOFTWARE\Microsoft\Avalon.Graphics";
    public const string DesktopKeyPath = @"Control Panel\Desktop";

    private static readonly string[] DisplayValueNames =
    [
        "PixelStructure",
        "ClearTypeLevel",
        "GammaLevel",
        "EnhancedContrastLevel",
        "GrayscaleEnhancedContrastLevel",
        "TextContrastLevel"
    ];

    [GeneratedRegex(@"^DISPLAY\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisplayKeyRegex();

    public static bool IsValidDisplayKey(string? keyName)
        => !string.IsNullOrWhiteSpace(keyName) && DisplayKeyRegex().IsMatch(keyName);

    public DisplayFontSettings ReadDisplaySettings(string displayKey)
    {
        if (!IsValidDisplayKey(displayKey))
        {
            throw new ArgumentException($"Invalid display key '{displayKey}'. Expected DISPLAY#.", nameof(displayKey));
        }

        string subKeyPath = $@"{AvalonGraphicsRoot}\{displayKey}";
        using RegistryKey? hkcuKey = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        using RegistryKey? hklmKey = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false);

        var presentValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int ReadEffective(string valueName, int defaultVal, bool allowHklmFallback)
        {
            if (hkcuKey is not null && TryReadInt(hkcuKey, valueName, out int hkcuVal))
            {
                presentValues.Add(valueName);
                sources[valueName] = "HKCU";
                return hkcuVal;
            }
            if (allowHklmFallback && hklmKey is not null && TryReadInt(hklmKey, valueName, out int hklmVal))
            {
                sources[valueName] = "HKLM";
                return hklmVal;
            }
            sources[valueName] = "Default";
            return defaultVal;
        }

        // Verified lab defaults: Gamma=1800, EC=50, GEC=100, ClearTypeLevel=100, PixelStructure=1, TextContrastLevel=1.
        // DirectWrite falls back to HKLM for PixelStructure, GammaLevel, ClearTypeLevel, EnhancedContrastLevel (not GEC).
        var settings = new DisplayFontSettings
        {
            PixelStructure = ReadEffective("PixelStructure", 1, allowHklmFallback: true),
            ClearTypeLevel = ReadEffective("ClearTypeLevel", 100, allowHklmFallback: true),
            GammaLevel = ReadEffective("GammaLevel", 1800, allowHklmFallback: true),
            EnhancedContrastLevel = ReadEffective("EnhancedContrastLevel", 50, allowHklmFallback: true),
            GrayscaleEnhancedContrastLevel = ReadEffective("GrayscaleEnhancedContrastLevel", 100, allowHklmFallback: false),
            TextContrastLevel = ReadEffective("TextContrastLevel", 1, allowHklmFallback: false),
            KeyExistedInRegistry = hkcuKey is not null,
            PresentHkcuValues = presentValues,
            ValueSources = sources
        };

        return settings.ValidateAndClamp();
    }

    public bool HasHklmOverrides(string displayKey, out string summary)
    {
        summary = string.Empty;
        if (!IsValidDisplayKey(displayKey)) return false;

        using RegistryKey? hklmKey = Registry.LocalMachine.OpenSubKey($@"{AvalonGraphicsRoot}\{displayKey}", writable: false);
        if (hklmKey is null) return false;

        var parts = new List<string>();
        if (TryReadInt(hklmKey, "PixelStructure", out int ps))
            parts.Add($"PixelStructure={ps} ({(ps == 2 ? "BGR" : ps == 1 ? "RGB" : "Flat")})");
        if (TryReadInt(hklmKey, "GammaLevel", out int gm))
            parts.Add($"Gamma={gm / 1000.0:0.00}");
        if (TryReadInt(hklmKey, "ClearTypeLevel", out int ct))
            parts.Add($"ClearType={ct}%");
        if (TryReadInt(hklmKey, "EnhancedContrastLevel", out int ec))
            parts.Add($"EC={ec / 100.0:0.00}");

        if (parts.Count == 0) return false;
        summary = string.Join(", ", parts);
        return true;
    }

    public GlobalFontSmoothingSettings ReadGlobalSmoothingSettings()
    {
        var settings = GlobalFontSmoothingSettings.WindowsDefault();

        using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(DesktopKeyPath, writable: false))
        {
            if (key is not null)
            {
                string? smoothingStr = key.GetValue("FontSmoothing")?.ToString();
                if (!string.IsNullOrWhiteSpace(smoothingStr))
                {
                    settings.FontSmoothingEnabled = smoothingStr != "0";
                }

                settings.FontSmoothingType = ReadInt(key, "FontSmoothingType", settings.FontSmoothingType);
                settings.FontSmoothingOrientation = ReadInt(key, "FontSmoothingOrientation", settings.FontSmoothingOrientation);
                settings.FontSmoothingGamma = ReadInt(key, "FontSmoothingGamma", settings.FontSmoothingGamma);
            }
        }

        uint spiBool = 0;
        if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETFONTSMOOTHING, 0, ref spiBool, 0))
        {
            settings.FontSmoothingEnabled = spiBool != 0;
        }

        uint spiVal = 0;
        if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETFONTSMOOTHINGTYPE, 0, ref spiVal, 0) && spiVal is 1 or 2)
        {
            settings.FontSmoothingType = (int)spiVal;
        }

        if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETFONTSMOOTHINGORIENTATION, 0, ref spiVal, 0) && spiVal is 0 or 1)
        {
            settings.FontSmoothingOrientation = (int)spiVal;
        }

        if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETFONTSMOOTHINGCONTRAST, 0, ref spiVal, 0) && spiVal is >= 1000 and <= 2200)
        {
            settings.FontSmoothingGamma = (int)spiVal;
        }

        return settings.ValidateAndClamp();
    }

    public void ApplyDisplaySettings(string displayKey, DisplayFontSettings settings)
    {
        if (!IsValidDisplayKey(displayKey))
        {
            throw new ArgumentException($"Invalid display key '{displayKey}'. Expected DISPLAY#.", nameof(displayKey));
        }

        DisplayFontSettings clamped = settings.ValidateAndClamp();
        string subKeyPath = $@"{AvalonGraphicsRoot}\{displayKey}";

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
        key.SetValue("PixelStructure", clamped.PixelStructure, RegistryValueKind.DWord);
        key.SetValue("ClearTypeLevel", clamped.ClearTypeLevel, RegistryValueKind.DWord);
        key.SetValue("GammaLevel", clamped.GammaLevel, RegistryValueKind.DWord);
        key.SetValue("EnhancedContrastLevel", clamped.EnhancedContrastLevel, RegistryValueKind.DWord);
        key.SetValue("GrayscaleEnhancedContrastLevel", clamped.GrayscaleEnhancedContrastLevel, RegistryValueKind.DWord);
        key.SetValue("TextContrastLevel", clamped.TextContrastLevel, RegistryValueKind.DWord);

        BroadcastFontSettingChange();
    }

    public void RestoreDisplaySettings(string displayKey, DisplayFontSettings snapshot)
    {
        if (!IsValidDisplayKey(displayKey))
        {
            throw new ArgumentException($"Invalid display key '{displayKey}'. Expected DISPLAY#.", nameof(displayKey));
        }

        if (!snapshot.KeyExistedInRegistry)
        {
            ClearDisplayOverrides(displayKey);
            return;
        }

        string subKeyPath = $@"{AvalonGraphicsRoot}\{displayKey}";
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);

        bool trackIndividualValues = snapshot.PresentHkcuValues.Count > 0;
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["PixelStructure"] = snapshot.PixelStructure,
            ["ClearTypeLevel"] = snapshot.ClearTypeLevel,
            ["GammaLevel"] = snapshot.GammaLevel,
            ["EnhancedContrastLevel"] = snapshot.EnhancedContrastLevel,
            ["GrayscaleEnhancedContrastLevel"] = snapshot.GrayscaleEnhancedContrastLevel,
            ["TextContrastLevel"] = snapshot.TextContrastLevel
        };

        foreach (var (name, val) in map)
        {
            if (trackIndividualValues && !snapshot.PresentHkcuValues.Contains(name))
            {
                key.DeleteValue(name, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(name, val, RegistryValueKind.DWord);
            }
        }

        BroadcastFontSettingChange();
    }

    public void ClearDisplayOverrides(string displayKey)
    {
        if (!IsValidDisplayKey(displayKey))
        {
            throw new ArgumentException($"Invalid display key '{displayKey}'. Expected DISPLAY#.", nameof(displayKey));
        }

        using RegistryKey? root = Registry.CurrentUser.OpenSubKey(AvalonGraphicsRoot, writable: true);
        root?.DeleteSubKeyTree(displayKey, throwOnMissingSubKey: false);

        BroadcastFontSettingChange();
    }

    public void ApplyGlobalSmoothing(GlobalFontSmoothingSettings settings)
    {
        GlobalFontSmoothingSettings clamped = settings.ValidateAndClamp();

        // Update INI without broadcasting on the first 3 calls; emit 1 broadcast on the 4th call.
        NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETFONTSMOOTHING,
            clamped.FontSmoothingEnabled ? 1u : 0u,
            IntPtr.Zero,
            NativeMethods.SPIF_UPDATEINIFILE);

        NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETFONTSMOOTHINGTYPE,
            0,
            new IntPtr(clamped.FontSmoothingType),
            NativeMethods.SPIF_UPDATEINIFILE);

        NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETFONTSMOOTHINGORIENTATION,
            0,
            new IntPtr(clamped.FontSmoothingOrientation),
            NativeMethods.SPIF_UPDATEINIFILE);

        NativeMethods.SystemParametersInfo(
            NativeMethods.SPI_SETFONTSMOOTHINGCONTRAST,
            0,
            new IntPtr(clamped.FontSmoothingGamma),
            NativeMethods.SPIF_UPDATEINIFILE | NativeMethods.SPIF_SENDCHANGE);

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(DesktopKeyPath, writable: true);
        key.SetValue("FontSmoothing", clamped.FontSmoothingEnabled ? "2" : "0", RegistryValueKind.String);
        key.SetValue("FontSmoothingType", clamped.FontSmoothingType, RegistryValueKind.DWord);
        key.SetValue("FontSmoothingOrientation", clamped.FontSmoothingOrientation, RegistryValueKind.DWord);
        key.SetValue("FontSmoothingGamma", clamped.FontSmoothingGamma, RegistryValueKind.DWord);
    }

    public IReadOnlyList<string> GetConfiguredDisplayKeys()
    {
        using RegistryKey? root = Registry.CurrentUser.OpenSubKey(AvalonGraphicsRoot, writable: false);
        if (root is null)
        {
            return [];
        }

        return root.GetSubKeyNames()
            .Where(IsValidDisplayKey)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<RegistryInspectorEntry> GetRegistryInspectorEntries(IEnumerable<string> activeDisplayKeys)
    {
        var entries = new List<RegistryInspectorEntry>();
        var allKeys = new SortedSet<string>(activeDisplayKeys.Where(IsValidDisplayKey), StringComparer.OrdinalIgnoreCase);
        foreach (string existing in GetConfiguredDisplayKeys())
        {
            allKeys.Add(existing);
        }

        foreach (string displayKey in allKeys)
        {
            string fullPath = $@"HKCU\{AvalonGraphicsRoot}\{displayKey}";
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"{AvalonGraphicsRoot}\{displayKey}", writable: false);
            if (key is null)
            {
                entries.Add(new RegistryInspectorEntry(displayKey, fullPath, "(Key not created)", "Falls back to HKLM or DirectWrite defaults"));
            }
            else
            {
                foreach (string valueName in DisplayValueNames)
                {
                    object? val = key.GetValue(valueName);
                    entries.Add(new RegistryInspectorEntry(
                        displayKey,
                        fullPath,
                        valueName,
                        val?.ToString() ?? "(not set)"));
                }
            }

            // Include HKLM fallback visibility
            string hklmFullPath = $@"HKLM\{AvalonGraphicsRoot}\{displayKey}";
            using RegistryKey? hklmKey = Registry.LocalMachine.OpenSubKey($@"{AvalonGraphicsRoot}\{displayKey}", writable: false);
            if (hklmKey is not null)
            {
                foreach (string valueName in DisplayValueNames)
                {
                    object? val = hklmKey.GetValue(valueName);
                    if (val is not null)
                    {
                        entries.Add(new RegistryInspectorEntry(
                            $"{displayKey} (HKLM)",
                            hklmFullPath,
                            valueName,
                            val.ToString() ?? ""));
                    }
                }
            }
        }

        using RegistryKey? desktopKey = Registry.CurrentUser.OpenSubKey(DesktopKeyPath, writable: false);
        string desktopFullPath = $@"HKCU\{DesktopKeyPath}";
        foreach (string valueName in new[]
        {
            "FontSmoothing",
            "FontSmoothingType",
            "FontSmoothingOrientation",
            "FontSmoothingGamma"
        })
        {
            object? val = desktopKey?.GetValue(valueName);
            entries.Add(new RegistryInspectorEntry(
                "Global (GDI)",
                desktopFullPath,
                valueName,
                val?.ToString() ?? "(not set)"));
        }

        return entries;
    }

    private static bool TryReadInt(RegistryKey key, string valueName, out int value)
    {
        value = 0;
        object? raw = key.GetValue(valueName);
        if (raw is null) return false;
        if (raw is int i) { value = i; return true; }
        return int.TryParse(raw.ToString(), out value);
    }

    private static int ReadInt(RegistryKey key, string valueName, int fallback)
        => TryReadInt(key, valueName, out int parsed) ? parsed : fallback;

    private static void BroadcastFontSettingChange()
    {
        // WPF HwndTarget.OnSettingChange inspects wParam for font-smoothing SPI codes (e.g. SPI_SETFONTSMOOTHING = 0x004B),
        // and Chromium/Firefox also reset cached antialiasing flags on WM_SETTINGCHANGE.
        _ = NativeMethods.SendMessageTimeout(
            NativeMethods.HWND_BROADCAST,
            NativeMethods.WM_SETTINGCHANGE,
            new UIntPtr(NativeMethods.SPI_SETFONTSMOOTHING),
            IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG,
            250,
            out _);
    }
}
