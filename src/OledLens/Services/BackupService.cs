using System.IO;
using System.Text.Json;
using OledLens.Models;

namespace OledLens.Services;

/// <summary>
/// Persists original Windows font settings snapshots and user profiles as JSON under %LocalAppData%\OledLens\backups.
/// </summary>
public sealed class BackupService
{
    private const string OriginalFileName = "original-snapshot.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string BackupDirectory { get; }

    public BackupService(string? backupDirectory = null)
    {
        if (backupDirectory is not null)
        {
            BackupDirectory = backupDirectory;
            return;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        BackupDirectory = Path.Combine(localAppData, "OledLens", "backups");
        string legacyDir = Path.Combine(localAppData, "WinOledType", "backups");
        MigrateLegacyBackups(legacyDir, BackupDirectory);
    }

    internal static void MigrateLegacyBackups(string legacyDir, string targetDir)
    {
        try
        {
            if (!Directory.Exists(legacyDir)) return;

            string[] files = Directory.GetFiles(legacyDir, "*.json");
            if (files.Length == 0) return;

            Directory.CreateDirectory(targetDir);
            foreach (string src in files)
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(src));
                if (!File.Exists(dest))
                {
                    File.Copy(src, dest, overwrite: false);
                }
            }
        }
        catch
        {
            // Never block startup on optional legacy backup migration.
        }
    }

    /// <summary>
    /// Creates the immutable original Windows snapshot once if it does not yet exist.
    /// </summary>
    public async Task<SettingsBackup> EnsureOriginalBackupAsync(
        IReadOnlyDictionary<string, DisplayFontSettings> displaySettings,
        GlobalFontSmoothingSettings globalSettings)
    {
        Directory.CreateDirectory(BackupDirectory);
        string originalPath = Path.Combine(BackupDirectory, OriginalFileName);

        if (File.Exists(originalPath))
        {
            SettingsBackup? existing = await ReadBackupFileAsync(originalPath).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
        }

        var original = CreateSnapshot("original", "Original Windows Settings (Before OledLens)", isOriginal: true, displaySettings, globalSettings);
        string json = JsonSerializer.Serialize(original, JsonOptions);
        await File.WriteAllTextAsync(originalPath, json).ConfigureAwait(false);
        return original;
    }

    public async Task<SettingsBackup> SaveBackupAsync(
        string name,
        IReadOnlyDictionary<string, DisplayFontSettings> displaySettings,
        GlobalFontSmoothingSettings globalSettings)
    {
        Directory.CreateDirectory(BackupDirectory);
        string cleanName = string.IsNullOrWhiteSpace(name)
            ? $"Profile {DateTime.Now:yyyy-MM-dd HH:mm}"
            : name.Trim();

        string id = $"profile-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var backup = CreateSnapshot(id, cleanName, isOriginal: false, displaySettings, globalSettings);
        string filePath = Path.Combine(BackupDirectory, $"{id}.json");
        string json = JsonSerializer.Serialize(backup, JsonOptions);
        await File.WriteAllTextAsync(filePath, json).ConfigureAwait(false);
        return backup;
    }

    public async Task<IReadOnlyList<SettingsBackup>> ListBackupsAsync()
    {
        if (!Directory.Exists(BackupDirectory))
        {
            return [];
        }

        var list = new List<SettingsBackup>();
        foreach (string file in Directory.EnumerateFiles(BackupDirectory, "*.json"))
        {
            SettingsBackup? item = await ReadBackupFileAsync(file).ConfigureAwait(false);
            if (item is not null)
            {
                list.Add(item);
            }
        }

        return list
            .OrderByDescending(b => b.IsOriginal)
            .ThenByDescending(b => b.CreatedUtc)
            .ToList();
    }

    public bool DeleteBackup(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || string.Equals(id, "original", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Directory.Exists(BackupDirectory))
        {
            return false;
        }

        string candidate = Path.Combine(BackupDirectory, $"{id}.json");
        if (File.Exists(candidate))
        {
            File.Delete(candidate);
            return true;
        }

        foreach (string file in Directory.EnumerateFiles(BackupDirectory, "*.json"))
        {
            try
            {
                string json = File.ReadAllText(file);
                var parsed = JsonSerializer.Deserialize<SettingsBackup>(json, JsonOptions);
                if (parsed is not null && string.Equals(parsed.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    if (parsed.IsOriginal) return false;
                    File.Delete(file);
                    return true;
                }
            }
            catch
            {
                // Ignore malformed files during lookup.
            }
        }

        return false;
    }

    public async Task ExportBackupAsync(SettingsBackup backup, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(backup);
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(backup, JsonOptions);
        await File.WriteAllTextAsync(destinationPath, json).ConfigureAwait(false);
    }

    public async Task<SettingsBackup> ImportBackupAsync(string sourcePath)
    {
        string json = await File.ReadAllTextAsync(sourcePath).ConfigureAwait(false);
        SettingsBackup? imported = JsonSerializer.Deserialize<SettingsBackup>(json, JsonOptions)
            ?? throw new InvalidDataException("The selected file is not a valid OledLens backup.");

        return await SaveBackupAsync(
            $"{imported.Name} (Imported)",
            imported.DisplaySettingsByKey,
            imported.GlobalSettings).ConfigureAwait(false);
    }

    private static SettingsBackup CreateSnapshot(
        string id,
        string name,
        bool isOriginal,
        IReadOnlyDictionary<string, DisplayFontSettings> displaySettings,
        GlobalFontSmoothingSettings globalSettings)
    {
        var clonedDisplays = new Dictionary<string, DisplayFontSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in displaySettings)
        {
            clonedDisplays[key] = value.ValidateAndClamp();
        }

        return new SettingsBackup
        {
            Id = id,
            Name = name,
            CreatedUtc = DateTime.UtcNow,
            IsOriginal = isOriginal,
            DisplaySettingsByKey = clonedDisplays,
            GlobalSettings = globalSettings.ValidateAndClamp()
        };
    }

    private static async Task<SettingsBackup?> ReadBackupFileAsync(string path)
    {
        try
        {
            string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            return JsonSerializer.Deserialize<SettingsBackup>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
