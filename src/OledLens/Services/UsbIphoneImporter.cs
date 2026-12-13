using System.IO;
using System.Runtime.InteropServices;

namespace OledLens.Services;

public sealed record UsbIphoneStatus(
    bool IsConnected,
    bool IsUnlocked,
    string DeviceName,
    int PhotoCount,
    string StatusMessage);

public interface IUsbIphoneImporter
{
    Task<UsbIphoneStatus> ProbeStatusAsync();
    Task<HashSet<string>> SnapshotExistingPhotoKeysAsync();
    Task<IReadOnlyList<string>> ImportNewPhotosAsync(ISet<string> alreadySeenKeys, string? destinationDir = null);
    Task<IReadOnlyList<string>> ImportRecentPhotosAsync(int maxCount = 8, string? destinationDir = null);
}

/// <summary>
/// Imports recent and newly captured photos directly from a USB-connected iPhone via Windows Shell WPD
/// (This PC\Apple iPhone\Internal Storage\DCIM) without requiring iTunes, browsers, or TLS certificates.
/// </summary>
public sealed class UsbIphoneImporter : IUsbIphoneImporter
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".heic", ".png"];

    private static string DefaultDestinationDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OledLens",
        "captures",
        "usb-import");

    public Task<UsbIphoneStatus> ProbeStatusAsync() =>
        RunOnStaAsync(ProbeStatusOnStaThread);

    public Task<HashSet<string>> SnapshotExistingPhotoKeysAsync() =>
        RunOnStaAsync(() =>
        {
            var items = EnumerateDcimPhotosOnStaThread(throwIfUnavailable: false, out _);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                keys.Add(item.Key);
            }
            return keys;
        });

    public Task<IReadOnlyList<string>> ImportNewPhotosAsync(ISet<string> alreadySeenKeys, string? destinationDir = null)
    {
        ArgumentNullException.ThrowIfNull(alreadySeenKeys);
        string dest = destinationDir ?? DefaultDestinationDir;
        Directory.CreateDirectory(dest);

        return RunOnStaAsync(() =>
        {
            var items = EnumerateDcimPhotosOnStaThread(throwIfUnavailable: true, out _);
            if (items.Count == 0)
            {
                return (IReadOnlyList<string>)[];
            }

            IReadOnlyList<string> unseenKeys = SelectUnseenKeys(items.Select(i => i.Key), alreadySeenKeys);
            if (unseenKeys.Count == 0)
            {
                return [];
            }

            var unseenSet = new HashSet<string>(unseenKeys, StringComparer.OrdinalIgnoreCase);
            var toCopy = items.Where(i => unseenSet.Contains(i.Key)).ToList();
            return CopyItemsToDestination(toCopy, dest, alreadySeenKeys);
        });
    }

    public Task<IReadOnlyList<string>> ImportRecentPhotosAsync(int maxCount = 8, string? destinationDir = null)
    {
        string dest = destinationDir ?? DefaultDestinationDir;
        Directory.CreateDirectory(dest);

        return RunOnStaAsync(() =>
        {
            var items = EnumerateDcimPhotosOnStaThread(throwIfUnavailable: true, out _);
            if (items.Count == 0)
            {
                return (IReadOnlyList<string>)[];
            }

            var latest = items.TakeLast(Math.Clamp(maxCount, 1, 24)).ToList();
            return CopyItemsToDestination(latest, dest, seenKeysToUpdate: null);
        });
    }

    internal static IReadOnlyList<string> SelectUnseenKeys(IEnumerable<string> currentKeys, ISet<string> alreadySeenKeys)
    {
        ArgumentNullException.ThrowIfNull(currentKeys);
        ArgumentNullException.ThrowIfNull(alreadySeenKeys);

        var unseen = new List<string>();
        foreach (string key in currentKeys)
        {
            if (!alreadySeenKeys.Contains(key))
            {
                unseen.Add(key);
            }
        }
        return unseen;
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> func)
    {
        // Shell.Application COM objects must run on an STA thread.
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static UsbIphoneStatus ProbeStatusOnStaThread()
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
            {
                return new UsbIphoneStatus(false, false, string.Empty, 0, "Windows Shell COM unavailable — use Browse Local Photos.");
            }

            dynamic shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("Could not create Shell.Application COM instance.");

            dynamic myComputer = shell.NameSpace(17);
            dynamic? iphoneItem = FindChildByNameContains(myComputer, "iPhone")
                ?? FindChildByNameContains(myComputer, "iPad");
            if (iphoneItem is null)
            {
                return new UsbIphoneStatus(false, false, string.Empty, 0,
                    "No USB iPhone detected — plug in via USB or use Browse Local Photos.");
            }

            string deviceName = (string?)(iphoneItem.Name) ?? "Apple iPhone";
            dynamic? internalStorage = FindChildByNameContains(iphoneItem.GetFolder, "Internal Storage");
            if (internalStorage is null)
            {
                return new UsbIphoneStatus(true, false, deviceName, 0,
                    $"{deviceName} connected — unlock iPhone & tap 'Trust This Computer'.");
            }

            dynamic? dcim = FindChildByNameContains(internalStorage.GetFolder, "DCIM");
            if (dcim is null)
            {
                return new UsbIphoneStatus(true, false, deviceName, 0,
                    $"{deviceName} connected — DCIM folder not readable yet. Unlock screen & tap Refresh.");
            }

            int photoCount = 0;
            foreach (dynamic subFolder in dcim.GetFolder.Items())
            {
                if (!subFolder.IsFolder) continue;
                foreach (dynamic fileItem in subFolder.GetFolder.Items())
                {
                    if (fileItem.IsFolder) continue;
                    string name = fileItem.Name ?? string.Empty;
                    string ext = Path.GetExtension(name);
                    if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    {
                        photoCount++;
                    }
                }
            }

            return new UsbIphoneStatus(true, true, deviceName, photoCount,
                $"{deviceName} connected & unlocked ({photoCount} photo(s) in DCIM) — Zero browser/TLS needed");
        }
        catch (Exception ex)
        {
            return new UsbIphoneStatus(false, false, string.Empty, 0, $"USB probe warning: {ex.Message}");
        }
    }

    private static List<(string Key, string Name, dynamic Item)> EnumerateDcimPhotosOnStaThread(
        bool throwIfUnavailable,
        out string deviceName)
    {
        deviceName = string.Empty;
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null)
        {
            if (throwIfUnavailable) throw new InvalidOperationException("Windows Shell COM interface is unavailable.");
            return [];
        }

        dynamic shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("Could not create Shell.Application COM instance.");

        // 17 == ssfDRIVES (This PC)
        dynamic myComputer = shell.NameSpace(17);
        dynamic? iphoneItem = FindChildByNameContains(myComputer, "iPhone")
            ?? FindChildByNameContains(myComputer, "iPad");
        if (iphoneItem is null)
        {
            if (throwIfUnavailable)
                throw new InvalidOperationException("iPhone not visible under 'This PC'. Unlock your iPhone and tap 'Trust This Computer' if prompted.");
            return [];
        }

        deviceName = (string?)(iphoneItem.Name) ?? "Apple iPhone";

        dynamic? internalStorage = FindChildByNameContains(iphoneItem.GetFolder, "Internal Storage");
        if (internalStorage is null)
        {
            if (throwIfUnavailable)
                throw new InvalidOperationException("iPhone Internal Storage is locked. Unlock your iPhone screen and try again.");
            return [];
        }

        dynamic? dcim = FindChildByNameContains(internalStorage.GetFolder, "DCIM");
        if (dcim is null)
        {
            if (throwIfUnavailable)
                throw new InvalidOperationException("DCIM folder not found on iPhone.");
            return [];
        }

        var folderItems = new List<(string Key, string Name, dynamic Item)>();
        foreach (dynamic subFolder in dcim.GetFolder.Items())
        {
            if (!subFolder.IsFolder) continue;
            string subName = (string?)(subFolder.Name) ?? "DCIM";
            foreach (dynamic fileItem in subFolder.GetFolder.Items())
            {
                if (fileItem.IsFolder) continue;
                string name = fileItem.Name ?? string.Empty;
                string ext = Path.GetExtension(name);
                if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    folderItems.Add(($"{subName}/{name}", name, fileItem));
                }
            }
        }

        return folderItems;
    }

    private static IReadOnlyList<string> CopyItemsToDestination(
        List<(string Key, string Name, dynamic Item)> items,
        string destinationDir,
        ISet<string>? seenKeysToUpdate)
    {
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return [];
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic destFolder = shell.NameSpace(destinationDir);
        var copiedPaths = new List<string>();

        foreach (var (key, name, item) in items)
        {
            string targetFile = Path.Combine(destinationDir, name);
            if (!File.Exists(targetFile))
            {
                // 0x10 = FOF_NOCONFIRMATION, 0x04 = FOF_SILENT
                destFolder.CopyHere(item, 0x14);
                WaitForFileReady(targetFile);
            }

            if (File.Exists(targetFile))
            {
                // Keep a session-unique copy when called from new-photo polling so same-name retakes stay distinct
                if (seenKeysToUpdate is not null)
                {
                    string ext = Path.GetExtension(name);
                    string stem = Path.GetFileNameWithoutExtension(name);
                    string stamped = Path.Combine(destinationDir, $"{stem}-{DateTime.UtcNow:HHmmss-fff}{ext}");
                    File.Copy(targetFile, stamped, overwrite: false);
                    copiedPaths.Add(stamped);
                    seenKeysToUpdate.Add(key);
                }
                else
                {
                    copiedPaths.Add(targetFile);
                }
            }
        }

        return copiedPaths;
    }

    private static dynamic? FindChildByNameContains(dynamic? folder, string token)
    {
        if (folder is null) return null;
        try
        {
            foreach (dynamic item in folder.Items())
            {
                string name = item.Name ?? string.Empty;
                if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }
        catch (COMException)
        {
            return null;
        }
        return null;
    }

    private static void WaitForFileReady(string path)
    {
        for (int i = 0; i < 40; i++)
        {
            if (File.Exists(path))
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    if (fs.Length > 0) return;
                }
                catch
                {
                    // Still copying.
                }
            }
            Thread.Sleep(150);
        }
    }
}
