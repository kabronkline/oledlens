using System.IO;
using OledLens.Models;
using OledLens.Services;
using OledLens.ViewModels;
using Xunit;

namespace OledLens.Tests;

public class MainViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public MainViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OledLensVmTests", Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void PixelStructure_RestoresNonZeroClearTypeWhenSwitchingFromFlatToRgb()
    {
        var settings = new DisplayFontSettings
        {
            PixelStructure = 1,
            ClearTypeLevel = 65
        };

        settings.PixelStructure = 0;
        settings.ClearTypeLevel = 0;
        Assert.False(settings.IsSubpixelMode);

        // Switching back to RGB should automatically restore the last non-zero ClearType level (65)
        settings.PixelStructure = 1;
        Assert.True(settings.IsSubpixelMode);
        Assert.Equal(65, settings.ClearTypeLevel);
    }

    [Fact]
    public void ApplyUndoAndReapplyHistory_TracksAndRestoresConfigsWithoutLiveRegistryWrites()
    {
        Exception? threadEx = null;

        var thread = new Thread(() =>
        {
            try
            {
                RunInteractiveLoopTest().GetAwaiter().GetResult();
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

    private async Task RunInteractiveLoopTest()
    {
        var fakeRegistry = new FakeFontRegistryService();
        var backupService = new BackupService(_tempDir);
        int inspectLaunchCount = 0;

        using var renderer = new DirectWritePreviewRenderer();
        using var vm = new MainViewModel(
            fakeRegistry,
            backupService,
            renderer,
            (() => inspectLaunchCount++, () => false, () => { }),
            new FakeDdcCiMonitorService(),
            new FakeUsbIphoneImporter());

        await vm.InitializeAsync();
        Assert.NotEmpty(vm.Monitors);
        Assert.Single(vm.AppliedHistory);
        Assert.Equal("Initial Windows State", vm.AppliedHistory[0].Label);
        Assert.False(vm.CanUndoLastApply());

        MonitorInfoModel target = vm.SelectedMonitor!;
        int initialPixelStructure = target.AppliedSettings.PixelStructure;
        int initialGamma = target.AppliedSettings.GammaLevel;

        Assert.False(vm.AutoOpenInspectWindowOnApply);

        // 1. User tweaks draft sliders and applies first config -> inspector stays closed unless opted in
        target.DraftSettings.PixelStructure = 0;
        target.DraftSettings.ClearTypeLevel = 0;
        target.DraftSettings.GammaLevel = 1600;
        target.DraftSettings.GrayscaleEnhancedContrastLevel = 175;

        vm.ApplyToWindows();

        Assert.Equal(0, inspectLaunchCount);
        Assert.Equal(2, vm.AppliedHistory.Count);
        Assert.True(vm.AppliedHistory[0].IsCurrent);
        Assert.Equal(1600, fakeRegistry.WrittenDisplays[target.DisplayKey].GammaLevel);
        Assert.True(vm.CanUndoLastApply());

        // 2. Opt in to auto-inspect -> manual Apply opens inspector
        vm.AutoOpenInspectWindowOnApply = true;
        target.DraftSettings.GammaLevel = 2000;
        vm.ApplyToWindows();

        Assert.Equal(1, inspectLaunchCount);
        Assert.Equal(3, vm.AppliedHistory.Count);
        Assert.Equal(2000, fakeRegistry.WrittenDisplays[target.DisplayKey].GammaLevel);

        // 2b. Guided Wizard path (allowAutoInspect: false) never auto-launches inspector even if opted in
        target.DraftSettings.GammaLevel = 2100;
        vm.ApplyToWindows(allowAutoInspect: false);
        Assert.Equal(1, inspectLaunchCount);

        // 3. User clicks Undo Last Apply -> reverts back to 2000, then 1600
        vm.UndoLastApply();
        Assert.Equal(2000, fakeRegistry.WrittenDisplays[target.DisplayKey].GammaLevel);
        vm.UndoLastApply();
        Assert.Equal(1600, fakeRegistry.WrittenDisplays[target.DisplayKey].GammaLevel);
        Assert.Equal(1600, target.DraftSettings.GammaLevel);
        Assert.Equal(1600, target.AppliedSettings.GammaLevel);
        Assert.True(vm.AppliedHistory[2].IsCurrent);
        Assert.False(vm.AppliedHistory[0].IsCurrent);

        // 4. User clicks Re-Apply on Initial Windows State -> reverts back to initial values
        AppliedHistoryEntry initialEntry = vm.AppliedHistory.Last();
        vm.ReapplyHistoryEntry(initialEntry);
        Assert.Equal(initialPixelStructure, fakeRegistry.WrittenDisplays[target.DisplayKey].PixelStructure);
        Assert.Equal(initialGamma, fakeRegistry.WrittenDisplays[target.DisplayKey].GammaLevel);
        Assert.True(initialEntry.IsCurrent);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeFontRegistryService : IFontRegistryService
    {
        public Dictionary<string, DisplayFontSettings> WrittenDisplays { get; } = new(StringComparer.OrdinalIgnoreCase);
        public GlobalFontSmoothingSettings GlobalSettings { get; private set; } = GlobalFontSmoothingSettings.WindowsDefault();

        public DisplayFontSettings ReadDisplaySettings(string displayKey)
        {
            if (WrittenDisplays.TryGetValue(displayKey, out DisplayFontSettings? existing))
            {
                return existing.Clone();
            }
            var initial = DisplayFontSettings.WindowsDefault();
            WrittenDisplays[displayKey] = initial.Clone();
            return initial;
        }

        public GlobalFontSmoothingSettings ReadGlobalSmoothingSettings() => GlobalSettings.Clone();

        public void ApplyDisplaySettings(string displayKey, DisplayFontSettings settings)
        {
            WrittenDisplays[displayKey] = settings.ValidateAndClamp();
        }

        public void RestoreDisplaySettings(string displayKey, DisplayFontSettings snapshot)
        {
            if (!snapshot.KeyExistedInRegistry)
            {
                WrittenDisplays.Remove(displayKey);
            }
            else
            {
                WrittenDisplays[displayKey] = snapshot.ValidateAndClamp();
            }
        }

        public void ClearDisplayOverrides(string displayKey)
        {
            WrittenDisplays.Remove(displayKey);
        }

        public bool HasHklmOverrides(string displayKey, out string summary)
        {
            summary = string.Empty;
            return false;
        }

        public void ApplyGlobalSmoothing(GlobalFontSmoothingSettings settings)
        {
            GlobalSettings = settings.ValidateAndClamp();
        }

        public IReadOnlyList<string> GetConfiguredDisplayKeys() => WrittenDisplays.Keys.ToList();

        public IReadOnlyList<RegistryInspectorEntry> GetRegistryInspectorEntries(IEnumerable<string> activeDisplayKeys) => [];
    }

    private sealed class FakeDdcCiMonitorService : IDdcCiMonitorService
    {
        public Task<MonitorHardwareSettings> ReadHardwareSettingsAsync(string displayKey, CancellationToken cancellationToken = default)
            => Task.FromResult(new MonitorHardwareSettings { IsSupported = false });

        public Task<bool> ApplyHardwareSettingsAsync(string displayKey, MonitorHardwareSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class FakeUsbIphoneImporter : IUsbIphoneImporter
    {
        public Task<UsbIphoneStatus> ProbeStatusAsync()
            => Task.FromResult(new UsbIphoneStatus(false, false, string.Empty, 0, "Fake USB Offline"));

        public Task<HashSet<string>> SnapshotExistingPhotoKeysAsync()
            => Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        public Task<IReadOnlyList<string>> ImportNewPhotosAsync(ISet<string> alreadySeenKeys, string? destinationDir = null)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ImportRecentPhotosAsync(int maxCount = 8, string? destinationDir = null)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
