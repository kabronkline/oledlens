using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class OpticalReadabilityAnalyzerTests
{
    [Fact]
    public void Analyzer_ScoresCleanTextHigherThanFringedRingingAndBlurryCaptures()
    {
        var analyzer = new OpticalReadabilityAnalyzer();
        const int w = 240;
        const int h = 120;

        byte[] clean = CreateSyntheticBars(w, h, fringeLevel: 0, ringingLevel: 0, blurRadius: 0);
        byte[] fringed = CreateSyntheticBars(w, h, fringeLevel: 110, ringingLevel: 0, blurRadius: 0);
        byte[] ringing = CreateSyntheticBars(w, h, fringeLevel: 0, ringingLevel: 45, blurRadius: 0);
        byte[] blurry = CreateSyntheticBars(w, h, fringeLevel: 0, ringingLevel: 0, blurRadius: 2);

        OpticalMetrics mClean = analyzer.AnalyzeBgraPixels(clean, w, h, new CaptureMetadata { Source = "Test", LensCategory = "Macro / Ultra-Wide" });
        OpticalMetrics mFringed = analyzer.AnalyzeBgraPixels(fringed, w, h, new CaptureMetadata { Source = "Test", LensCategory = "Macro / Ultra-Wide" });
        OpticalMetrics mRinging = analyzer.AnalyzeBgraPixels(ringing, w, h, new CaptureMetadata { Source = "Test", LensCategory = "Macro / Ultra-Wide" });
        OpticalMetrics mBlurry = analyzer.AnalyzeBgraPixels(blurry, w, h, new CaptureMetadata { Source = "Test", LensCategory = "Macro / Ultra-Wide" });

        Assert.True(mClean.ChromaticFringingScore > mFringed.ChromaticFringingScore + 15,
            $"Expected clean fringing ({mClean.ChromaticFringingScore}) >> fringed ({mFringed.ChromaticFringingScore})");

        Assert.True(mClean.RingingFreedomScore > mRinging.RingingFreedomScore + 10,
            $"Expected clean ringing freedom ({mClean.RingingFreedomScore}) >> oversharpened ({mRinging.RingingFreedomScore})");

        Assert.True(mClean.AcutanceScore > mBlurry.AcutanceScore + 15,
            $"Expected clean acutance ({mClean.AcutanceScore}) >> blurry ({mBlurry.AcutanceScore})");

        Assert.True(mClean.OverallScore > mFringed.OverallScore);
        Assert.True(mClean.OverallScore > mRinging.OverallScore);
        Assert.True(mClean.OverallScore > mBlurry.OverallScore);

        var engine = new CalibrationOptimizerEngine();
        var samples = new List<CapturedSampleResult>
        {
            MakeSample("fringed", "Fringed ClearType", mFringed),
            MakeSample("ringing", "Sharpness 90 Ringing", mRinging),
            MakeSample("clean", "Clean Grayscale OLED", mClean),
            MakeSample("blurry", "Out of Focus", mBlurry)
        };

        var leaderboard = engine.RankConfigurations(samples);
        Assert.Equal(4, leaderboard.Count);
        Assert.Equal("clean", leaderboard[0].Config.Id);
        Assert.Equal(1, leaderboard[0].Rank);
    }

    [Fact]
    public void Analyzer_IsolatesInteriorTextAndIgnoresColoredCornerBeacons()
    {
        var analyzer = new OpticalReadabilityAnalyzer();
        const int w = 480;
        const int h = 320;
        byte[] buf = new byte[w * h * 4];

        // Dark outer frame
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = 10; buf[i + 1] = 10; buf[i + 2] = 10; buf[i + 3] = 255;
        }

        void FillRect(int rx, int ry, int rw, int rh, byte r, byte g, byte b)
        {
            for (int y = ry; y < ry + rh; y++)
            {
                for (int x = rx; x < rx + rw; x++)
                {
                    SetPixel(buf, w, x, y, r, g, b);
                }
            }
        }

        // 4 saturated corner beacons: Green TL, Cyan TR, Magenta BL, Yellow BR
        FillRect(12, 12, 26, 26, 0, 255, 59);
        FillRect(w - 38, 12, 26, 26, 0, 229, 255);
        FillRect(12, h - 38, 26, 26, 255, 0, 204);
        FillRect(w - 38, h - 38, 26, 26, 255, 230, 0);

        // Interior light panel with clean neutral dark vertical bars
        FillRect(64, 54, w - 128, h - 108, 235, 235, 235);
        for (int bx = 95; bx <= 365; bx += 30)
        {
            FillRect(bx, 80, 4, 160, 20, 20, 20);
        }

        OpticalMetrics metrics = analyzer.AnalyzeBgraPixels(buf, w, h, new CaptureMetadata { Source = "BeaconTest" });
        Assert.True(metrics.ChromaticFringingScore >= 90.0,
            $"Expected colored beacons to be excluded from interior fringing score, got {metrics.ChromaticFringingScore}");
    }

    [Fact]
    public void Analyzer_LocksTrueCornerBeaconsEvenWithBlueClutterAboveTarget()
    {
        var analyzer = new OpticalReadabilityAnalyzer();
        const int w = 600;
        const int h = 440;
        byte[] buf = new byte[w * h * 4];

        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = 8; buf[i + 1] = 8; buf[i + 2] = 8; buf[i + 3] = 255;
        }

        void FillRect(int rx, int ry, int rw, int rh, byte r, byte g, byte b)
        {
            for (int y = ry; y < ry + rh; y++)
            {
                for (int x = rx; x < rx + rw; x++)
                {
                    SetPixel(buf, w, x, y, r, g, b);
                }
            }
        }

        // True target beacons in y = 140..408
        FillRect(40, 140, 28, 28, 0, 255, 59);   // TL Green
        FillRect(520, 140, 28, 28, 0, 240, 255); // TR Cyan
        FillRect(40, 380, 28, 28, 255, 0, 204);  // BL Magenta
        FillRect(520, 380, 28, 28, 255, 230, 0); // BR Yellow

        // Blue/cyan (#4CC2FF) UI clutter ABOVE the upper-right corner (y = 10..112):
        // 1. Wide header button bar
        FillRect(300, 12, 240, 22, 76, 194, 255);
        // 2. Hollow chip border
        FillRect(430, 44, 120, 2, 76, 194, 255);
        FillRect(430, 70, 120, 2, 76, 194, 255);
        FillRect(430, 44, 2, 28, 76, 194, 255);
        FillRect(548, 44, 2, 28, 76, 194, 255);
        // 3. Solid square blue UI icon directly above the TR cyan beacon
        FillRect(520, 82, 28, 28, 76, 194, 255);

        // Interior light region + neutral dark text bars cleanly inside true target
        FillRect(86, 180, 416, 180, 235, 235, 235);
        for (int bx = 110; bx <= 470; bx += 30)
        {
            FillRect(bx, 200, 4, 140, 20, 20, 20);
        }

        var roi = OpticalReadabilityAnalyzer.TryDetectCornerBeaconsRoi(buf, w, h);
        Assert.True(roi.HasValue, "Expected corner beacon quad to lock despite blue clutter above TR.");
        Assert.True(roi!.Value.Y >= 140, $"Expected ROI top ({roi.Value.Y}) to stay inside true target (>= 140), not dragged into upper blue clutter.");
        Assert.True(roi.Value.X + roi.Value.W <= 548, $"Expected ROI right edge ({roi.Value.X + roi.Value.W}) inside true target.");

        OpticalMetrics metrics = analyzer.AnalyzeBgraPixels(buf, w, h, new CaptureMetadata { Source = "ClutterTest" });
        Assert.True(metrics.TargetBeaconsLocked);
        Assert.True(metrics.ChromaticFringingScore >= 90.0,
            $"Expected clean interior fringing score even with blue UI clutter above TR, got {metrics.ChromaticFringingScore}");
    }

    private static CapturedSampleResult MakeSample(string id, string name, OpticalMetrics metrics) => new()
    {
        CandidateConfig = new CalibrationCandidateConfig
        {
            Id = id,
            Name = name,
            DisplaySettings = DisplayFontSettings.WindowsDefault(),
            GlobalSettings = GlobalFontSmoothingSettings.WindowsDefault()
        },
        ImagePath = $"{id}.png",
        Metadata = new CaptureMetadata { Source = "Test", LensCategory = "Macro / Ultra-Wide" },
        Metrics = metrics
    };

    private static byte[] CreateSyntheticBars(int w, int h, int fringeLevel, int ringingLevel, int blurRadius)
    {
        byte[] buf = new byte[w * h * 4];
        // Neutral light paper background (220, 220, 220) so ringing overshoot has headroom up to 255
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = 210;
            buf[i + 1] = 210;
            buf[i + 2] = 210;
            buf[i + 3] = 255;
        }

        // Draw widely spaced dark vertical stems (x = 30, 60, 90, 120, 150, 180)
        for (int y = 20; y < h - 20; y++)
        {
            for (int bx = 30; bx <= 180; bx += 30)
            {
                for (int dx = 0; dx < 4; dx++)
                {
                    SetPixel(buf, w, bx + dx, y, 20, 20, 20);
                }

                if (fringeLevel > 0)
                {
                    // Left red/magenta fringe, right cyan/green fringe
                    SetPixel(buf, w, bx - 1, y, (byte)Math.Max(0, 210 - fringeLevel), (byte)Math.Max(0, 210 - fringeLevel), 210);
                    SetPixel(buf, w, bx + 4, y, 210, (byte)Math.Max(0, 210 - fringeLevel / 2), (byte)Math.Max(0, 210 - fringeLevel));
                }

                if (ringingLevel > 0)
                {
                    // Bright overshoot halo 2-3px outside the stem edge
                    byte over = (byte)Math.Min(255, 210 + ringingLevel);
                    SetPixel(buf, w, bx - 2, y, over, over, over);
                    SetPixel(buf, w, bx - 3, y, over, over, over);
                    SetPixel(buf, w, bx + 5, y, over, over, over);
                    SetPixel(buf, w, bx + 6, y, over, over, over);
                }
            }
        }

        if (blurRadius <= 0)
        {
            return buf;
        }

        byte[] blurred = new byte[buf.Length];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sr = 0, sg = 0, sb = 0, cnt = 0;
                for (int ky = -blurRadius; ky <= blurRadius; ky++)
                {
                    int py = Math.Clamp(y + ky, 0, h - 1);
                    for (int kx = -blurRadius; kx <= blurRadius; kx++)
                    {
                        int px = Math.Clamp(x + kx, 0, w - 1);
                        int si = (py * w + px) * 4;
                        sb += buf[si];
                        sg += buf[si + 1];
                        sr += buf[si + 2];
                        cnt++;
                    }
                }
                int di = (y * w + x) * 4;
                blurred[di] = (byte)(sb / cnt);
                blurred[di + 1] = (byte)(sg / cnt);
                blurred[di + 2] = (byte)(sr / cnt);
                blurred[di + 3] = 255;
            }
        }

        return blurred;
    }

    private static void SetPixel(byte[] buf, int w, int x, int y, byte r, byte g, byte b)
    {
        int i = (y * w + x) * 4;
        buf[i] = b;
        buf[i + 1] = g;
        buf[i + 2] = r;
        buf[i + 3] = 255;
    }
}
