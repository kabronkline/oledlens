using OledLens.Models;

namespace OledLens.Services;

public enum SweepPreset
{
    QuickOledSweep = 0,
    FullMatrixSweep = 1,
    SingleCurrentConfig = 2
}

/// <summary>
/// Generates calibrated OS + Monitor candidate configurations and ranks captured optical results.
/// </summary>
public sealed class CalibrationOptimizerEngine
{
    public IReadOnlyList<CalibrationCandidateConfig> BuildSweepConfigs(
        SweepPreset preset,
        DisplayFontSettings currentOs,
        GlobalFontSmoothingSettings currentGlobal,
        MonitorHardwareSettings? currentHw,
        bool includeHardware)
    {
        MonitorHardwareSettings? baseHw = includeHardware && currentHw is { IsSupported: true }
            ? currentHw.Clone()
            : null;

        if (preset == SweepPreset.SingleCurrentConfig)
        {
            return
            [
                new CalibrationCandidateConfig
                {
                    Id = "current",
                    Name = "Current Active Config",
                    DisplaySettings = currentOs.Clone(),
                    GlobalSettings = currentGlobal.Clone(),
                    HardwareSettings = baseHw?.Clone()
                }
            ];
        }

        var list = new List<CalibrationCandidateConfig>
        {
            new()
            {
                Id = "baseline-current",
                Name = "Baseline (Current Windows + OSD)",
                DisplaySettings = currentOs.Clone(),
                GlobalSettings = currentGlobal.Clone(),
                HardwareSettings = baseHw?.Clone()
            },
            new()
            {
                Id = "flat-180-ec150",
                Name = "Flat Grayscale · Γ 1.80 · EC 1.50",
                DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150, TextContrastLevel = 1 },
                GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                HardwareSettings = WithSharpness(baseHw, 50)
            },
            new()
            {
                Id = "flat-190-ec150",
                Name = "WOLED Balanced · Flat · Γ 1.90 · EC 1.50",
                DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1900, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150, TextContrastLevel = 1 },
                GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                HardwareSettings = WithSharpness(baseHw, 50)
            },
            new()
            {
                Id = "flat-150-antihalation",
                Name = "Anti-Halation · Flat · Γ 1.50 · EC 1.25",
                DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1500, EnhancedContrastLevel = 125, GrayscaleEnhancedContrastLevel = 125, TextContrastLevel = 1 },
                GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                HardwareSettings = WithSharpness(baseHw, 50)
            },
            new()
            {
                Id = "rgb-soft45-190",
                Name = "Soft RGB ClearType 45% (WPF/FF) · Γ 1.90",
                DisplaySettings = new DisplayFontSettings { PixelStructure = 1, ClearTypeLevel = 45, GammaLevel = 1900, EnhancedContrastLevel = 120, GrayscaleEnhancedContrastLevel = 120, TextContrastLevel = 1 },
                GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                HardwareSettings = WithSharpness(baseHw, 50)
            },
            new()
            {
                Id = "rgb-full100-180",
                Name = "Full RGB ClearType 100% · Γ 1.80",
                DisplaySettings = new DisplayFontSettings { PixelStructure = 1, ClearTypeLevel = 100, GammaLevel = 1800, EnhancedContrastLevel = 75, GrayscaleEnhancedContrastLevel = 75, TextContrastLevel = 1 },
                GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                HardwareSettings = baseHw?.Clone()
            }
        };

        if (preset == SweepPreset.FullMatrixSweep)
        {
            list.AddRange(
            [
                new CalibrationCandidateConfig
                {
                    Id = "flat-200-ec200-s40",
                    Name = "Flat · Γ 2.00 · EC 2.00 · Sharp 40",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 2000, EnhancedContrastLevel = 200, GrayscaleEnhancedContrastLevel = 200, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithSharpness(baseHw, 40)
                },
                new CalibrationCandidateConfig
                {
                    Id = "flat-180-ec150-s60",
                    Name = "Flat · Γ 1.80 · EC 1.50 · Sharp 60",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithSharpness(baseHw, 60)
                },
                new CalibrationCandidateConfig
                {
                    Id = "flat-180-ec150-s70",
                    Name = "Flat · Γ 1.80 · EC 1.50 · Sharp 70",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 150, GrayscaleEnhancedContrastLevel = 150, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithSharpness(baseHw, 70)
                },
                new CalibrationCandidateConfig
                {
                    Id = "bgr-full100-180",
                    Name = "BGR ClearType 100% · Γ 1.80",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 2, ClearTypeLevel = 100, GammaLevel = 1800, EnhancedContrastLevel = 75, GrayscaleEnhancedContrastLevel = 75, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 0, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithSharpness(baseHw, 50)
                },
                new CalibrationCandidateConfig
                {
                    Id = "flat-145-hdr-b60",
                    Name = "HDR / Anti-Halation · Flat · Γ 1.45 · Bright 60",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1450, EnhancedContrastLevel = 140, GrayscaleEnhancedContrastLevel = 140, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithBrightnessAndSharpness(baseHw, 60, 50)
                },
                new CalibrationCandidateConfig
                {
                    Id = "flat-180-ec100-s50",
                    Name = "High-PPI Clean · Flat · Γ 1.80 · EC 1.00",
                    DisplaySettings = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, EnhancedContrastLevel = 100, GrayscaleEnhancedContrastLevel = 100, TextContrastLevel = 1 },
                    GlobalSettings = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 2, FontSmoothingOrientation = 1, FontSmoothingGamma = 1400 },
                    HardwareSettings = WithSharpness(baseHw, 50)
                }
            ]);
        }

        return list;
    }

    public IReadOnlyList<OptimizationLeaderboardEntry> RankConfigurations(IEnumerable<CapturedSampleResult> samples)
    {
        var grouped = samples
            .GroupBy(s => s.CandidateConfig.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var entries = new List<OptimizationLeaderboardEntry>();
        foreach (var group in grouped)
        {
            List<CapturedSampleResult> items = group.ToList();
            double weightSum = 0;
            double weightedScoreSum = 0;
            double fringingSum = 0;
            double acutanceSum = 0;
            double ringingSum = 0;
            double balanceSum = 0;
            double confSum = 0;

            foreach (CapturedSampleResult item in items)
            {
                double w = Math.Max(0.15, item.Metrics.CaptureConfidence);
                double lensAdjusted = ComputeLensRoleScore(item.Metrics, item.Metadata.LensCategory);
                weightedScoreSum += lensAdjusted * w;
                fringingSum += item.Metrics.ChromaticFringingScore * w;
                acutanceSum += item.Metrics.AcutanceScore * w;
                ringingSum += item.Metrics.RingingFreedomScore * w;
                balanceSum += item.Metrics.ContrastBalanceScore * w;
                confSum += item.Metrics.CaptureConfidence;
                weightSum += w;
            }

            if (weightSum <= 0) weightSum = 1.0;

            CapturedSampleResult bestSample = items.OrderByDescending(i => i.Metrics.OverallScore).First();
            string lensList = string.Join(", ", items
                .Select(i => i.Metadata.LensCategory)
                .Distinct(StringComparer.OrdinalIgnoreCase));

            string notes = bestSample.Metrics.DiagnosticNotes.FirstOrDefault() ?? "Measured optical sample.";

            entries.Add(new OptimizationLeaderboardEntry
            {
                Rank = 0,
                Config = items[0].CandidateConfig,
                CaptureCount = items.Count,
                WeightedOverallScore = Math.Round(weightedScoreSum / weightSum, 1),
                AvgFringingScore = Math.Round(fringingSum / weightSum, 1),
                AvgAcutanceScore = Math.Round(acutanceSum / weightSum, 1),
                AvgRingingFreedomScore = Math.Round(ringingSum / weightSum, 1),
                AvgContrastBalanceScore = Math.Round(balanceSum / weightSum, 1),
                AvgConfidence = Math.Round(confSum / items.Count, 2),
                BestThumbnail = bestSample.ThumbnailBitmap,
                SummaryNotes = notes,
                LensBreakdown = lensList
            });
        }

        return entries
            .OrderByDescending(e => e.WeightedOverallScore)
            .Select((e, idx) => new OptimizationLeaderboardEntry
            {
                Rank = idx + 1,
                Config = e.Config,
                CaptureCount = e.CaptureCount,
                WeightedOverallScore = e.WeightedOverallScore,
                AvgFringingScore = e.AvgFringingScore,
                AvgAcutanceScore = e.AvgAcutanceScore,
                AvgRingingFreedomScore = e.AvgRingingFreedomScore,
                AvgContrastBalanceScore = e.AvgContrastBalanceScore,
                AvgConfidence = e.AvgConfidence,
                BestThumbnail = e.BestThumbnail,
                SummaryNotes = e.SummaryNotes,
                LensBreakdown = e.LensBreakdown
            })
            .ToList();
    }

    private static double ComputeLensRoleScore(OpticalMetrics m, string lensCategory)
    {
        if (lensCategory.Contains("Macro", StringComparison.OrdinalIgnoreCase))
        {
            // Macro / Ultra-Wide sees subpixel fringing & OSD sharpness halos closest
            return 0.42 * m.ChromaticFringingScore
                 + 0.28 * m.RingingFreedomScore
                 + 0.16 * m.AcutanceScore
                 + 0.10 * m.ContrastBalanceScore
                 + 0.04 * m.UniformityScore;
        }

        if (lensCategory.Contains("Telephoto", StringComparison.OrdinalIgnoreCase))
        {
            // Telephoto sees viewing-distance contrast & stroke balance well
            return 0.30 * m.ChromaticFringingScore
                 + 0.22 * m.RingingFreedomScore
                 + 0.24 * m.AcutanceScore
                 + 0.18 * m.ContrastBalanceScore
                 + 0.06 * m.UniformityScore;
        }

        return m.OverallScore;
    }

    private static MonitorHardwareSettings? WithSharpness(MonitorHardwareSettings? baseHw, int sharpness)
    {
        if (baseHw is null || !baseHw.IsSupported) return null;
        MonitorHardwareSettings copy = baseHw.Clone();
        copy.Sharpness = Math.Clamp(sharpness, 0, copy.SharpnessMax);
        return copy;
    }

    private static MonitorHardwareSettings? WithBrightnessAndSharpness(MonitorHardwareSettings? baseHw, int brightness, int sharpness)
    {
        if (baseHw is null || !baseHw.IsSupported) return null;
        MonitorHardwareSettings copy = baseHw.Clone();
        copy.Brightness = Math.Clamp(brightness, 0, copy.BrightnessMax);
        copy.Sharpness = Math.Clamp(sharpness, 0, copy.SharpnessMax);
        return copy;
    }
}
