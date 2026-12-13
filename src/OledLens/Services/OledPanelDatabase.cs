using OledLens.Models;

namespace OledLens.Services;

/// <summary>
/// EDID manufacturer decoding, PNP+ProductCode panel classification (including 2026 RGB-stripe OLEDs),
/// physical PPI/PPD density modeling, and scientifically accurate presets.
/// </summary>
public static class OledPanelDatabase
{
    private static readonly Dictionary<(string Mfg, ushort ProductCode), (SubpixelLayout Layout, string ModelName)> KnownEdidIds = new()
    {
        [("GSM", 0x780A)] = (SubpixelLayout.WoledRgwb, "LG 39\" UltraGear OLED (3440×1440)"),
        [("GSM", 0x5C6F)] = (SubpixelLayout.WoledRwbg, "LG 27GR95QE WOLED"),
        [("DEL", 0xA21C)] = (SubpixelLayout.QdOledTriangle, "Alienware AW3423DWF QD-OLED"),
        [("DEL", 0xA224)] = (SubpixelLayout.QdOledTriangle, "Alienware AW3225QF QD-OLED"),
        [("MSI", 0x3CE0)] = (SubpixelLayout.QdOledTriangle, "MSI MPG 321URX QD-OLED"),
        [("AUS", 0x32EB)] = (SubpixelLayout.WoledRgwb, "ASUS ROG Swift PG32UCDP WOLED")
    };

    // 2026 RGB-Stripe WOLED & V-Stripe QD-OLED models where vertical RGB pillars support ClearType again
    private static readonly (string Token, SubpixelLayout Layout)[] StripeOledTokens =
    [
        ("PG27UCWM", SubpixelLayout.WoledRgbStripe),
        ("PG32UCWM", SubpixelLayout.WoledRgbStripe),
        ("RGB-STRIPE OLED", SubpixelLayout.WoledRgbStripe),
        ("V-STRIPE", SubpixelLayout.QdOledVStripe),
        ("QD-OLED V", SubpixelLayout.QdOledVStripe)
    ];

    // Strict model tokens only (never generic "LG ULTRAGEAR", "LG TV", or bare "S90"/"S95" which false-positive on IPS/LCDs)
    private static readonly string[] QdOledTokens =
    [
        "QD-OLED", "QDOLED", "ODYSSEY OLED",
        "AW3423", "AW2725DF", "AW3225QF", "AW3425DW",
        "321URX", "321UPX", "271QRX", "271QPX", "341CQP", "491CQP", "322URX", "272URX",
        "FO32U2", "FO27Q3", "FO27Q2", "MO34WQC", "MO27Q2",
        "PG32UCDM", "PG27UCDM", "PG34WCDM", "XG27ACDNG", "XG27UCDMG",
        "G85SB", "G80SD", "G60SD", "G95SC", "G93SC",
        "S95B", "S95C", "S95D", "S95F", "S90C", "S90D", "S90F"
    ];

    private static readonly string[] WoledTokens =
    [
        "WOLED", "LG OLED",
        "27GR95QE", "27GS95QE", "27GX790", "32GS95UE", "32GS95UV", "34GS95QE", "39GS95QE", "45GR95QE", "45GS95QE",
        "PG32UCDP", "PG27AQDM", "PG27AQDP", "PG39WCDM", "PG42UQ", "PG48UQ",
        "XG27AQDMG", "XG27AQDPG",
        "XENEON 27QHD240", "XENEON FLEX", "45WQHD240",
        "AG276QZD", "AG456UCZD", "27M2N8500", "32M2N8900"
    ];

    /// <summary>
    /// Decodes a 16-bit EDID manufacturer ID (big-endian packed 5-bit letters) to its 3-letter PNP code.
    /// </summary>
    public static string DecodeEdidManufacturerId(ushort edidManufactureId)
    {
        if (edidManufactureId == 0)
        {
            return string.Empty;
        }

        ushort bigEndian = (ushort)((edidManufactureId >> 8) | (edidManufactureId << 8));
        char c1 = (char)('A' + ((bigEndian >> 10) & 0x1F) - 1);
        char c2 = (char)('A' + ((bigEndian >> 5) & 0x1F) - 1);
        char c3 = (char)('A' + (bigEndian & 0x1F) - 1);

        if (c1 is < 'A' or > 'Z' || c2 is < 'A' or > 'Z' || c3 is < 'A' or > 'Z')
        {
            return string.Empty;
        }

        return new string([c1, c2, c3]);
    }

    public static (OledPanelType PanelType, SubpixelLayout Layout, string Reason) DetectPanel(
        string friendlyName,
        string manufacturerCode,
        ushort productCodeRaw = 0,
        uint rawPpi = 96,
        double pixelsPerDegree = 46.0,
        bool hasEdidOledSignature = false,
        string outputTechnology = "")
    {
        string upperName = (friendlyName ?? string.Empty).ToUpperInvariant();
        string upperMfg = (manufacturerCode ?? string.Empty).ToUpperInvariant();

        // 1. Exact (PNP, ProductCode) match
        if (!string.IsNullOrEmpty(upperMfg) && productCodeRaw != 0 &&
            KnownEdidIds.TryGetValue((upperMfg, productCodeRaw), out var edidMatch))
        {
            OledPanelType pt = edidMatch.Layout.ToPanelType(pixelsPerDegree);
            return (pt, edidMatch.Layout, $"Matched EDID ID {upperMfg}/0x{productCodeRaw:X4} ({edidMatch.ModelName}, {rawPpi} PPI).");
        }

        // 2. 2026 RGB-Stripe WOLED / V-Stripe QD-OLED tokens
        foreach (var (token, layout) in StripeOledTokens)
        {
            if (upperName.Contains(token, StringComparison.Ordinal))
            {
                return (OledPanelType.StripeOled, layout, $"Matched 2026 Stripe OLED token '{token}' ({rawPpi} PPI).");
            }
        }

        // 3. Strict QD-OLED model tokens
        foreach (string token in QdOledTokens)
        {
            if (upperName.Contains(token, StringComparison.Ordinal))
            {
                SubpixelLayout layout = SubpixelLayout.QdOledTriangle;
                OledPanelType pt = layout.ToPanelType(pixelsPerDegree);
                return (pt, layout, $"Matched QD-OLED model token '{token}' ({rawPpi} PPI / ~{pixelsPerDegree:0} PPD).");
            }
        }

        // 4. Strict WOLED model tokens
        foreach (string token in WoledTokens)
        {
            if (upperName.Contains(token, StringComparison.Ordinal))
            {
                SubpixelLayout layout = SubpixelLayout.WoledRgwb;
                OledPanelType pt = layout.ToPanelType(pixelsPerDegree);
                return (pt, layout, $"Matched WOLED model token '{token}' ({rawPpi} PPI / ~{pixelsPerDegree:0} PPD).");
            }
        }

        // 5. Explicit "OLED" in EDID string
        if (upperName.Contains("OLED", StringComparison.Ordinal))
        {
            SubpixelLayout layout = upperMfg == "SAM"
                ? SubpixelLayout.QdOledTriangle
                : (upperMfg == "GSM" ? SubpixelLayout.WoledRgwb : SubpixelLayout.QdOledTriangle);
            return (layout.ToPanelType(pixelsPerDegree), layout, $"Matched 'OLED' in EDID name ({upperMfg}, {rawPpi} PPI).");
        }

        // 6. Model-independent EDID CTA-861 HDR OLED signature (near-zero min luminance + high ABL ratio)
        if (hasEdidOledSignature)
        {
            bool isEmbedded = outputTechnology.Contains("Internal", StringComparison.OrdinalIgnoreCase);
            SubpixelLayout layout = isEmbedded ? SubpixelLayout.PenTileDiamond
                : (upperMfg == "GSM" ? SubpixelLayout.WoledRgwb : SubpixelLayout.QdOledTriangle);
            return (layout.ToPanelType(pixelsPerDegree), layout, $"Verified OLED via EDID HDR luminance signature ({rawPpi} PPI / ~{pixelsPerDegree:0} PPD).");
        }

        // 7. Embedded laptop high-PPI panels
        if (outputTechnology.Contains("Internal", StringComparison.OrdinalIgnoreCase) && rawPpi >= 180)
        {
            return (OledPanelType.HighPpiOled, SubpixelLayout.PenTileDiamond, $"Internal high-DPI panel ({rawPpi} PPI); grayscale AA recommended.");
        }

        return (OledPanelType.Unknown, SubpixelLayout.Unknown,
            $"No OLED EDID signature matched ({rawPpi} PPI / ~{pixelsPerDegree:0} PPD) — verify with the iPhone Camera or fringe test.");
    }

    /// <summary>
    /// Returns scientifically accurate presets where EnhancedContrastLevel == GrayscaleEnhancedContrastLevel
    /// so Chrome/Edge/Firefox (which read EC) match Direct2D/WPF (which read GEC), and GDI stays ClearType
    /// unless explicitly toggled so Tahoma/Verdana/Arial ≤ 16px do not become jagged.
    /// </summary>
    public static IReadOnlyList<OledPreset> GetPresets() =>
    [
        new OledPreset
        {
            Id = "qdoled-grayscale",
            Name = "QD-OLED — Crisp Grayscale",
            TargetPanel = OledPanelType.QdOled,
            Tagline = "Zero top/bottom color fringes",
            Description = "Sets PixelStructure=0 and ClearTypeLevel=0 so Chrome, Edge, VS Code, Direct2D, and WPF render pure grayscale. Contrast 1.50 firms dark-on-white stems (light mode only); keeps GDI ClearType so ≤16px Tahoma/Arial stay smooth.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 0,
                ClearTypeLevel = 0,
                GammaLevel = 1800,
                EnhancedContrastLevel = 150,
                GrayscaleEnhancedContrastLevel = 150,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "woled-balanced",
            Name = "WOLED — Balanced Grayscale",
            TargetPanel = OledPanelType.Woled,
            Tagline = "Pure grayscale + γ 1.90",
            Description = "Disables subpixel ClearType (Flat + 0%). Gamma 1.90 slightly thickens white-on-black text (+1.5% ink) while making dark-on-white slightly lighter; EC=GEC=1.50 restores crisp dark-on-white stems.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 0,
                ClearTypeLevel = 0,
                GammaLevel = 1900,
                EnhancedContrastLevel = 150,
                GrayscaleEnhancedContrastLevel = 150,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "stripe-oled-cleartype",
            Name = "2026 Stripe OLED — RGB ClearType",
            TargetPanel = OledPanelType.StripeOled,
            Tagline = "LG RGB-Stripe / V-Stripe",
            Description = "For 2026 LG RGB-Stripe WOLED (PG27UCWM/PG32UCWM) and Samsung V-Stripe QD-OLED panels with vertical R-G-B pillars where ClearType works again without triangular/white fringing.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 1,
                ClearTypeLevel = 100,
                GammaLevel = 1800,
                EnhancedContrastLevel = 75,
                GrayscaleEnhancedContrastLevel = 75,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "woled-soft-cleartype",
            Name = "WOLED — Softened ClearType (WPF/FF)",
            TargetPanel = OledPanelType.Woled,
            Tagline = "45% in WPF/Firefox; 100% in Chrome",
            Description = "Note: Chrome, Edge, and Electron ignore ClearTypeLevel and still render full-strength 100% RGB fringing. This 45% level softens subpixel tinting only in WPF, Direct2D, and Firefox.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 1,
                ClearTypeLevel = 45,
                GammaLevel = 1900,
                EnhancedContrastLevel = 120,
                GrayscaleEnhancedContrastLevel = 120,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "dark-mode-anti-halation-sdr",
            Name = "SDR Dark-Mode Anti-Halation (γ 1.60)",
            TargetPanel = OledPanelType.Unknown,
            Tagline = "Reduces white-on-black glow",
            Description = "Lowers gamma to 1.60 (~3.4% lighter white-on-black stems to tame OLED halation) and sets EC=GEC=1.25 to keep dark-on-white text crisp.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 0,
                ClearTypeLevel = 0,
                GammaLevel = 1600,
                EnhancedContrastLevel = 125,
                GrayscaleEnhancedContrastLevel = 125,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "dark-mode-anti-halation-hdr",
            Name = "HDR Dark-Mode Anti-Halation (γ 1.40)",
            TargetPanel = OledPanelType.HighPpiOled,
            Tagline = "Counters Win11 HDR sRGB lift",
            Description = "In Windows 11 HDR, piecewise sRGB lifts faint edge pixels up to 3.8× brighter than γ 2.2. Gamma 1.40 trims dark-mode blooming while EC=GEC=1.50 supports light pages.",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 0,
                ClearTypeLevel = 0,
                GammaLevel = 1400,
                EnhancedContrastLevel = 150,
                GrayscaleEnhancedContrastLevel = 150,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        },
        new OledPreset
        {
            Id = "standard-rgb-lcd",
            Name = "Standard RGB LCD (Secondary)",
            TargetPanel = OledPanelType.RgbLcd,
            Tagline = "Classic LCD ClearType",
            Description = "Full RGB subpixel ClearType for a secondary IPS/VA/TN LCD monitor (note: Chrome/Edge follow your primary display's key only).",
            DisplaySettings = new DisplayFontSettings
            {
                PixelStructure = 1,
                ClearTypeLevel = 100,
                GammaLevel = 1800,
                EnhancedContrastLevel = 50,
                GrayscaleEnhancedContrastLevel = 100,
                TextContrastLevel = 1
            },
            GlobalSettings = new GlobalFontSmoothingSettings
            {
                FontSmoothingEnabled = true,
                FontSmoothingType = 2,
                FontSmoothingOrientation = 1,
                FontSmoothingGamma = 1400
            }
        }
    ];

    public static OledPreset? GetRecommendedPreset(OledPanelType panelType, bool isHdrEnabled = false)
    {
        var presets = GetPresets();
        if (isHdrEnabled && panelType != OledPanelType.StripeOled && panelType != OledPanelType.RgbLcd)
        {
            return presets.FirstOrDefault(p => p.Id == "dark-mode-anti-halation-hdr");
        }

        return panelType switch
        {
            OledPanelType.QdOled => presets.FirstOrDefault(p => p.Id == "qdoled-grayscale"),
            OledPanelType.Woled => presets.FirstOrDefault(p => p.Id == "woled-balanced"),
            OledPanelType.StripeOled => presets.FirstOrDefault(p => p.Id == "stripe-oled-cleartype"),
            OledPanelType.HighPpiOled => presets.FirstOrDefault(p => p.Id == "dark-mode-anti-halation-sdr"),
            OledPanelType.RgbLcd => presets.FirstOrDefault(p => p.Id == "standard-rgb-lcd"),
            OledPanelType.BgrLcd => presets.FirstOrDefault(p => p.Id == "standard-rgb-lcd"),
            _ => presets.FirstOrDefault(p => p.Id == "woled-balanced")
        };
    }
}
