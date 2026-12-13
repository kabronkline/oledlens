using System.IO;
using OledLens.Models;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class BackupServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BackupService _backupService;

    public BackupServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OledLensTests", Guid.NewGuid().ToString("N"));
        _backupService = new BackupService(_tempDir);
    }

    [Fact]
    public async Task EnsureOriginalBackupAsync_CreatesOnceAndNeverOverwrites()
    {
        var initialDisplays = new Dictionary<string, DisplayFontSettings>
        {
            ["DISPLAY1"] = DisplayFontSettings.WindowsDefault()
        };
        var initialGlobal = GlobalFontSmoothingSettings.WindowsDefault();

        var first = await _backupService.EnsureOriginalBackupAsync(initialDisplays, initialGlobal);
        Assert.True(first.IsOriginal);
        Assert.Equal(1, first.DisplaySettingsByKey["DISPLAY1"].PixelStructure);

        var modifiedDisplays = new Dictionary<string, DisplayFontSettings>
        {
            ["DISPLAY1"] = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1900 }
        };
        var second = await _backupService.EnsureOriginalBackupAsync(modifiedDisplays, initialGlobal);

        Assert.True(second.IsOriginal);
        Assert.Equal(1, second.DisplaySettingsByKey["DISPLAY1"].PixelStructure);
        Assert.False(_backupService.DeleteBackup(second.Id));
    }

    [Fact]
    public async Task SaveListExportImportAndDelete_RoundTripsCleanly()
    {
        var displays = new Dictionary<string, DisplayFontSettings>
        {
            ["DISPLAY1"] = new DisplayFontSettings { PixelStructure = 0, ClearTypeLevel = 0, GammaLevel = 1800, GrayscaleEnhancedContrastLevel = 150 }
        };
        var global = new GlobalFontSmoothingSettings { FontSmoothingEnabled = true, FontSmoothingType = 1, FontSmoothingGamma = 1600 };

        var saved = await _backupService.SaveBackupAsync("WOLED Test", displays, global);
        var list = await _backupService.ListBackupsAsync();
        Assert.Single(list);
        Assert.Equal("WOLED Test", list[0].Name);

        string exportPath = Path.Combine(_tempDir, "exported.json");
        await _backupService.ExportBackupAsync(saved, exportPath);
        Assert.True(File.Exists(exportPath));

        var imported = await _backupService.ImportBackupAsync(exportPath);
        Assert.Contains("Imported", imported.Name);
        Assert.Equal(0, imported.DisplaySettingsByKey["DISPLAY1"].PixelStructure);

        Assert.True(_backupService.DeleteBackup(saved.Id));
        Assert.True(_backupService.DeleteBackup(imported.Id));
    }

    [Fact]
    public void MigrateLegacyBackups_CopiesMissingSnapshotsWithoutOverwriting()
    {
        string legacyDir = Path.Combine(_tempDir, "legacy");
        string targetDir = Path.Combine(_tempDir, "target");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(targetDir);

        File.WriteAllText(Path.Combine(legacyDir, "original-snapshot.json"), "{\"Id\":\"original\"}");
        File.WriteAllText(Path.Combine(legacyDir, "profile-a.json"), "{\"Id\":\"legacy-a\"}");
        File.WriteAllText(Path.Combine(targetDir, "profile-a.json"), "{\"Id\":\"existing-a\"}");

        BackupService.MigrateLegacyBackups(legacyDir, targetDir);

        Assert.True(File.Exists(Path.Combine(targetDir, "original-snapshot.json")));
        Assert.Equal("{\"Id\":\"original\"}", File.ReadAllText(Path.Combine(targetDir, "original-snapshot.json")));
        Assert.Equal("{\"Id\":\"existing-a\"}", File.ReadAllText(Path.Combine(targetDir, "profile-a.json")));
        Assert.True(File.Exists(Path.Combine(legacyDir, "original-snapshot.json")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
