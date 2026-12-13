using System.Windows.Media.Imaging;
using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class DirectWritePreviewRendererTests
{
    [Fact]
    public void RenderTextPreview_DistinguishesGrayscaleFromRgbClearTypeSubpixels()
    {
        Exception? threadEx = null;

        var thread = new Thread(() =>
        {
            try
            {
                using var renderer = new DirectWritePreviewRenderer();

                var grayscaleSettings = new DisplayFontSettings
                {
                    PixelStructure = 0,
                    ClearTypeLevel = 0,
                    GammaLevel = 1800,
                    EnhancedContrastLevel = 100,
                    GrayscaleEnhancedContrastLevel = 100
                };

                var clearTypeSettings = new DisplayFontSettings
                {
                    PixelStructure = 1,
                    ClearTypeLevel = 100,
                    GammaLevel = 1800,
                    EnhancedContrastLevel = 100,
                    GrayscaleEnhancedContrastLevel = 100
                };

                WriteableBitmap grayBmp = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = grayscaleSettings,
                    LogicalWidth = 420,
                    LogicalHeight = 140,
                    DpiScaleX = 1.0,
                    DpiScaleY = 1.0,
                    FontFamilyName = "Segoe UI",
                    FontSizeDip = 14f,
                    ThemeMode = PreviewThemeMode.PureWhite,
                    RenderMode = PreviewRenderMode.Paragraph,
                    SampleText = "Il1| O0Q eacgmrw Subpixel Test 0123456789"
                });

                WriteableBitmap rgbBmp = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = clearTypeSettings,
                    LogicalWidth = 420,
                    LogicalHeight = 140,
                    DpiScaleX = 1.0,
                    DpiScaleY = 1.0,
                    FontFamilyName = "Segoe UI",
                    FontSizeDip = 14f,
                    ThemeMode = PreviewThemeMode.PureWhite,
                    RenderMode = PreviewRenderMode.Paragraph,
                    SampleText = "Il1| O0Q eacgmrw Subpixel Test 0123456789"
                });

                var (grayNonWhite, grayColored) = InspectPixels(grayBmp);
                var (rgbNonWhite, rgbColored) = InspectPixels(rgbBmp);

                Assert.True(grayNonWhite > 50, $"Expected rendered text pixels in grayscale bitmap, got {grayNonWhite}");
                Assert.Equal(0, grayColored);

                Assert.True(rgbNonWhite > 50, $"Expected rendered text pixels in ClearType bitmap, got {rgbNonWhite}");
                Assert.True(rgbColored > 20, $"Expected genuine RGB subpixel-colored pixels in ClearType bitmap, got {rgbColored}");

                WriteableBitmap loupe = DirectWritePreviewRenderer.CreateLoupeBitmap(rgbBmp, 80, 50, 32, 16, 6);
                Assert.Equal(32 * 6, loupe.PixelWidth);
                Assert.Equal(16 * 6, loupe.PixelHeight);

                WriteableBitmap subpixelLoupe = DirectWritePreviewRenderer.CreateLoupeBitmap(rgbBmp, 80, 50, 24, 12, 6, SubpixelLoupeMode.QdOledTriangle);
                Assert.Equal(24 * 6, subpixelLoupe.PixelWidth);
                Assert.Equal(12 * 6, subpixelLoupe.PixelHeight);

                // Verify lab finding: in Direct2D ClearType mode, PixelStructure=0 + ClearTypeLevel=100 still produces RGB chroma!
                WriteableBitmap d2dFlatCt = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 100 },
                    LogicalWidth = 320,
                    LogicalHeight = 100,
                    ThemeMode = PreviewThemeMode.PureWhite,
                    TargetRenderer = PreviewTargetRenderer.Direct2DClearType,
                    SampleText = "Il1| O0Q Flat ClearType Test"
                });
                var (_, d2dFlatColored) = InspectPixels(d2dFlatCt);
                Assert.True(d2dFlatColored > 20, "Direct2D ClearType mode with Flat geometry should still emit subpixel chroma unless ClearTypeLevel == 0.");

                // Verify lab finding: GEC=0 vs GEC=400 changes 0 pixels of #F2F5FA-on-#000000 body text in PureBlack,
                // while changing > 100 pixels on dark-on-white text in PureWhite.
                WriteableBitmap darkBody0 = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, GrayscaleEnhancedContrastLevel = 0 },
                    LogicalWidth = 360,
                    LogicalHeight = 120,
                    ThemeMode = PreviewThemeMode.PureBlack,
                    SampleText = "White on black OLED body text Il1| O0Q"
                });
                WriteableBitmap darkBody400 = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, GrayscaleEnhancedContrastLevel = 400 },
                    LogicalWidth = 360,
                    LogicalHeight = 120,
                    ThemeMode = PreviewThemeMode.PureBlack,
                    SampleText = "White on black OLED body text Il1| O0Q"
                });
                int darkBodyDiff = CountDifferingPixelsInRows(darkBody0, darkBody400, startRow: 42);
                Assert.Equal(0, darkBodyDiff);

                WriteableBitmap lightBody0 = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, GrayscaleEnhancedContrastLevel = 0 },
                    LogicalWidth = 360,
                    LogicalHeight = 120,
                    ThemeMode = PreviewThemeMode.PureWhite,
                    SampleText = "Black on white body text Il1| O0Q"
                });
                WriteableBitmap lightBody400 = renderer.RenderTextPreview(new PreviewRenderRequest
                {
                    Settings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, GrayscaleEnhancedContrastLevel = 400 },
                    LogicalWidth = 360,
                    LogicalHeight = 120,
                    ThemeMode = PreviewThemeMode.PureWhite,
                    SampleText = "Black on white body text Il1| O0Q"
                });
                int lightBodyDiff = CountDifferingPixelsInRows(lightBody0, lightBody400, startRow: 42);
                Assert.True(lightBodyDiff > 100, $"Expected dark-on-white body pixels to change with GEC, got {lightBodyDiff}");
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (threadEx is not null)
        {
            throw threadEx;
        }
    }

    private static (int NonWhitePixels, int ColoredPixels) InspectPixels(WriteableBitmap bitmap)
    {
        int stride = bitmap.PixelWidth * 4;
        byte[] pixels = new byte[bitmap.PixelHeight * stride];
        bitmap.CopyPixels(pixels, stride, 0);

        int nonWhite = 0;
        int colored = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];

            if (r < 250 || g < 250 || b < 250)
            {
                nonWhite++;
            }
            if (r != g || g != b)
            {
                colored++;
            }
        }

        return (nonWhite, colored);
    }

    private static int CountDifferingPixelsInRows(WriteableBitmap a, WriteableBitmap b, int startRow)
    {
        int stride = a.PixelWidth * 4;
        byte[] pa = new byte[a.PixelHeight * stride];
        byte[] pb = new byte[b.PixelHeight * stride];
        a.CopyPixels(pa, stride, 0);
        b.CopyPixels(pb, stride, 0);

        int diffs = 0;
        for (int y = startRow; y < Math.Min(a.PixelHeight, b.PixelHeight); y++)
        {
            int row = y * stride;
            for (int x = 0; x < a.PixelWidth; x++)
            {
                int i = row + x * 4;
                if (pa[i] != pb[i] || pa[i + 1] != pb[i + 1] || pa[i + 2] != pb[i + 2])
                {
                    diffs++;
                }
            }
        }
        return diffs;
    }
}
