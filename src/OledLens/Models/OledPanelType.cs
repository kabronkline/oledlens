namespace OledLens.Models;

/// <summary>
/// Categorizes display type &amp; legacy preset matching. Paired with SubpixelLayout + physical PPI/PPD.
/// </summary>
public enum OledPanelType
{
    Unknown = 0,
    QdOled = 1,
    Woled = 2,
    HighPpiOled = 3,
    RgbLcd = 4,
    BgrLcd = 5,
    StripeOled = 6
}

/// <summary>
/// Physical subpixel arrangement independent of panel pixel density.
/// </summary>
public enum SubpixelLayout
{
    Unknown = 0,
    RgbStripe = 1,
    BgrStripe = 2,
    QdOledTriangle = 3,
    QdOledVStripe = 4,
    WoledRwbg = 5,
    WoledRgwb = 6,
    WoledRgbStripe = 7,
    PenTileDiamond = 8
}

public static class OledPanelTypeExtensions
{
    public static string ToDisplayName(this OledPanelType panelType) => panelType switch
    {
        OledPanelType.QdOled => "QD-OLED (Triangular RGB)",
        OledPanelType.Woled => "WOLED (RWBG / RGWB)",
        OledPanelType.HighPpiOled => "High-PPI OLED (≥ 60 PPD)",
        OledPanelType.StripeOled => "2026 Stripe OLED (RGB / V-Stripe)",
        OledPanelType.RgbLcd => "Standard RGB LCD",
        OledPanelType.BgrLcd => "BGR LCD",
        _ => "Unknown / Custom"
    };

    public static string ToShortSubpixelDescription(this OledPanelType panelType) => panelType switch
    {
        OledPanelType.QdOled => "Triangular RGB subpixels — RGB ClearType causes top/bottom green-magenta fringing; grayscale AA recommended.",
        OledPanelType.Woled => "4-subpixel RWBG/RGWB stripe — standard RGB ClearType causes color tinting; grayscale AA recommended.",
        OledPanelType.HighPpiOled => "High angular density (≥ 60 PPD) — grayscale AA provides razor-sharp text with zero color fringing.",
        OledPanelType.StripeOled => "2026 LG RGB-Stripe WOLED or Samsung V-Stripe QD-OLED — vertical R-G-B pillars support ClearType again (verify order with fringe test).",
        OledPanelType.RgbLcd => "Standard vertical RGB stripe — full RGB ClearType produces crisp subpixel text.",
        OledPanelType.BgrLcd => "Reversed vertical BGR stripe — BGR ClearType (PixelStructure = 2) avoids inverted fringes.",
        _ => "Confirm panel behavior with the iPhone Camera or A/B Calibration Wizard."
    };

    public static IReadOnlyList<OledPanelType> AllTypes { get; } =
    [
        OledPanelType.Unknown,
        OledPanelType.QdOled,
        OledPanelType.Woled,
        OledPanelType.StripeOled,
        OledPanelType.HighPpiOled,
        OledPanelType.RgbLcd,
        OledPanelType.BgrLcd
    ];

    public static string ToDisplayName(this SubpixelLayout layout) => layout switch
    {
        SubpixelLayout.RgbStripe => "RGB Vertical Stripe (LCD)",
        SubpixelLayout.BgrStripe => "BGR Vertical Stripe (LCD)",
        SubpixelLayout.QdOledTriangle => "QD-OLED Triangular RGB",
        SubpixelLayout.QdOledVStripe => "Samsung V-Stripe QD-OLED (2026)",
        SubpixelLayout.WoledRwbg => "LG WOLED RWBG",
        SubpixelLayout.WoledRgwb => "LG WOLED RGWB",
        SubpixelLayout.WoledRgbStripe => "LG RGB-Stripe WOLED (2026)",
        SubpixelLayout.PenTileDiamond => "Laptop PenTile / Diamond",
        _ => "Unknown Layout"
    };

    public static bool SupportsStandardClearType(this SubpixelLayout layout) => layout is
        SubpixelLayout.RgbStripe or
        SubpixelLayout.BgrStripe or
        SubpixelLayout.QdOledVStripe or
        SubpixelLayout.WoledRgbStripe;

    public static OledPanelType ToPanelType(this SubpixelLayout layout, double pixelsPerDegree)
    {
        if (layout is SubpixelLayout.QdOledVStripe or SubpixelLayout.WoledRgbStripe)
        {
            return OledPanelType.StripeOled;
        }
        if (pixelsPerDegree >= 60.0 && layout is SubpixelLayout.QdOledTriangle or SubpixelLayout.WoledRwbg or SubpixelLayout.WoledRgwb or SubpixelLayout.PenTileDiamond)
        {
            return OledPanelType.HighPpiOled;
        }
        return layout switch
        {
            SubpixelLayout.QdOledTriangle => OledPanelType.QdOled,
            SubpixelLayout.WoledRwbg or SubpixelLayout.WoledRgwb => OledPanelType.Woled,
            SubpixelLayout.PenTileDiamond => OledPanelType.HighPpiOled,
            SubpixelLayout.RgbStripe => OledPanelType.RgbLcd,
            SubpixelLayout.BgrStripe => OledPanelType.BgrLcd,
            _ => OledPanelType.Unknown
        };
    }

    public static IReadOnlyList<SubpixelLayout> AllLayouts { get; } =
    [
        SubpixelLayout.Unknown,
        SubpixelLayout.QdOledTriangle,
        SubpixelLayout.WoledRwbg,
        SubpixelLayout.WoledRgwb,
        SubpixelLayout.WoledRgbStripe,
        SubpixelLayout.QdOledVStripe,
        SubpixelLayout.PenTileDiamond,
        SubpixelLayout.RgbStripe,
        SubpixelLayout.BgrStripe
    ];
}
