using OledLens.Models;
using Xunit;

namespace OledLens.Tests;

public class DisplayFontSettingsTests
{
    [Fact]
    public void PropertySettersAndValidateAndClamp_EnforceRegistryBounds()
    {
        var settings = new DisplayFontSettings
        {
            PixelStructure = 99,
            ClearTypeLevel = -10,
            GammaLevel = 5000,
            EnhancedContrastLevel = 999,
            GrayscaleEnhancedContrastLevel = -5,
            TextContrastLevel = 25
        };

        var clamped = settings.ValidateAndClamp();

        Assert.Equal(2, clamped.PixelStructure);
        Assert.Equal(0, clamped.ClearTypeLevel);
        Assert.Equal(2200, clamped.GammaLevel);
        Assert.Equal(400, clamped.EnhancedContrastLevel);
        Assert.Equal(0, clamped.GrayscaleEnhancedContrastLevel);
        Assert.Equal(6, clamped.TextContrastLevel);
    }

    [Fact]
    public void Equals_IgnoresKeyExistedMetadataAndComparesValues()
    {
        var a = new DisplayFontSettings
        {
            PixelStructure = 0,
            ClearTypeLevel = 0,
            GammaLevel = 1900,
            EnhancedContrastLevel = 150,
            GrayscaleEnhancedContrastLevel = 175,
            TextContrastLevel = 0,
            KeyExistedInRegistry = false
        };

        var b = a.Clone();
        b.KeyExistedInRegistry = true;

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        b.GammaLevel = 1800;
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void WindowsDefault_MatchesVerifiedDirectWriteDefaults()
    {
        var def = DisplayFontSettings.WindowsDefault();
        Assert.Equal(1, def.PixelStructure);
        Assert.Equal(100, def.ClearTypeLevel);
        Assert.Equal(1800, def.GammaLevel);
        Assert.Equal(50, def.EnhancedContrastLevel);
        Assert.Equal(100, def.GrayscaleEnhancedContrastLevel);
        Assert.Equal(1, def.TextContrastLevel);
    }

    [Fact]
    public void EffectiveModeSummary_WarnsOnMixedFlatPlusNonZeroClearType()
    {
        var mixed = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 100 };
        Assert.Contains("Direct2D ClearType", mixed.EffectiveModeSummary);

        var pureGray = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0 };
        Assert.Contains("Grayscale AA", pureGray.EffectiveModeSummary);
    }
}
