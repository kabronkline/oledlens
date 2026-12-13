using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class OledPanelDatabaseTests
{
    [Fact]
    public void DecodeEdidManufacturerId_DecodesKnownPnpCodes()
    {
        Assert.Equal("GSM", OledPanelDatabase.DecodeEdidManufacturerId(0x6D1E));
        Assert.Equal("SAM", OledPanelDatabase.DecodeEdidManufacturerId(0x2D4C));
        Assert.Equal(string.Empty, OledPanelDatabase.DecodeEdidManufacturerId(0));
    }

    [Fact]
    public void DetectPanel_DoesNotFalsePositiveOnGenericIpsOrLcdOrLarge4KTv()
    {
        // Generic LG IPS UltraGear without OLED EDID product code or HDR signature
        var (ipsPanel, ipsLayout, _) = OledPanelDatabase.DetectPanel("LG ULTRAGEAR", "GSM", 0x1111, rawPpi: 109, pixelsPerDegree: 53.0, hasEdidOledSignature: false);
        Assert.Equal(OledPanelType.Unknown, ipsPanel);
        Assert.Equal(SubpixelLayout.Unknown, ipsLayout);

        // Generic LG LCD TV
        var (lcdTvPanel, _, _) = OledPanelDatabase.DetectPanel("LG TV SSCR2", "GSM", 0x2222, rawPpi: 80, pixelsPerDegree: 39.0, hasEdidOledSignature: false);
        Assert.Equal(OledPanelType.Unknown, lcdTvPanel);

        // 55" 4K OLED TV (~80 PPI / ~39 PPD) must NOT be misclassified as HighPpiOled
        var (oledTvPanel, oledTvLayout, _) = OledPanelDatabase.DetectPanel("LG OLED55C4", "GSM", 0x3333, rawPpi: 80, pixelsPerDegree: 39.0, hasEdidOledSignature: true);
        Assert.Equal(OledPanelType.Woled, oledTvPanel);
        Assert.Equal(SubpixelLayout.WoledRgwb, oledTvLayout);
    }

    [Theory]
    [InlineData("LG ULTRAGEAR+", "GSM", 0x780A, 95u, 46.5, false, OledPanelType.Woled, SubpixelLayout.WoledRgwb)]
    [InlineData("AW3423DWF", "DEL", 0xA21C, 109u, 53.0, true, OledPanelType.QdOled, SubpixelLayout.QdOledTriangle)]
    [InlineData("MPG 321URX", "MSI", 0x3CE0, 138u, 67.4, true, OledPanelType.HighPpiOled, SubpixelLayout.QdOledTriangle)]
    [InlineData("ROG Swift PG27UCWM", "AUS", 0x0000, 166u, 81.0, true, OledPanelType.StripeOled, SubpixelLayout.WoledRgbStripe)]
    [InlineData("Unknown Monitor", "SAM", 0x9999, 109u, 53.0, true, OledPanelType.QdOled, SubpixelLayout.QdOledTriangle)]
    public void DetectPanel_Classifies2026StripeOledsEdidIdsAndOledSignatures(
        string name,
        string mfg,
        ushort productCode,
        uint rawPpi,
        double ppd,
        bool hasOledSig,
        OledPanelType expectedType,
        SubpixelLayout expectedLayout)
    {
        var (panel, layout, reason) = OledPanelDatabase.DetectPanel(name, mfg, productCode, rawPpi, ppd, hasOledSig);
        Assert.Equal(expectedType, panel);
        Assert.Equal(expectedLayout, layout);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void GetPresets_KeepEcEqualToGecOnGrayscalePresetsAndValidBounds()
    {
        var presets = OledPanelDatabase.GetPresets();
        Assert.Equal(7, presets.Count);
        foreach (var preset in presets)
        {
            Assert.False(string.IsNullOrWhiteSpace(preset.Id));
            Assert.False(string.IsNullOrWhiteSpace(preset.Name));
            Assert.Equal(preset.DisplaySettings, preset.DisplaySettings.ValidateAndClamp());
            Assert.Equal(preset.GlobalSettings, preset.GlobalSettings.ValidateAndClamp());
            if (preset.DisplaySettings.PixelStructure == 0)
            {
                Assert.Equal(preset.DisplaySettings.EnhancedContrastLevel, preset.DisplaySettings.GrayscaleEnhancedContrastLevel);
            }
        }
    }
}
