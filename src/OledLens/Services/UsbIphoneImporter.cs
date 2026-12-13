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
/// (supporting both modern iOS Internal Storage\YYYYMM_* folders and legacy Internal Storage\DCIM\*)
/// without requiring iTunes, browsers, or TLS certificates.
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
            var items = EnumerateRecentPhotoFoldersOnStaThread(maxRecentFolders: 2, throwIfUnavailable: false);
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
            var items = EnumerateRecentPhotoFoldersOnStaThread(maxRecentFolders: 2, throwIfUnavailable: true);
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
            var items = EnumerateRecentPhotoFoldersOnStaThread(maxRecentFolders: 2, throwIfUnavailable: true);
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

    /// <summary>
    /// Natural case-insensitive comparer so iOS folders (201211_a vs 202612_a) and filenames
    /// (IMG_999.JPG vs IMG_7448.HEIC) always sort in chronological ascending order.
    /// </summary>
    internal static int ComparePhotoNames(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;

        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            char ca = a[ia];
            char cb = b[ib];

            if (char.IsDigit(ca) && char.IsDigit(cb))
            {
                int startA = ia;
                while (ia < a.Length && char.IsDigit(a[ia])) ia++;
                int startB = ib;
                while (ib < b.Length && char.IsDigit(b[ib])) ib++;

                ReadOnlySpan<char> spanA = a.AsSpan(startA, ia - startA).TrimStart('0');
                ReadOnlySpan<char> spanB = b.AsSpan(startB, ib - startB).TrimStart('0');

                if (spanA.Length != spanB.Length)
                {
                    return spanA.Length.CompareTo(spanB.Length);
                }

                int numCmp = spanA.CompareTo(spanB, StringComparison.Ordinal);
                if (numCmp != 0)
                {
                    return numCmp;
                }

                // If numeric values are equal, tie-break by digit length (e.g. "01" vs "1")
                int rawLenCmp = (ia - startA).CompareTo(ib - startB);
                if (rawLenCmp != 0)
                {
                    return rawLenCmp;
                }
            }
            else
            {
                char uA = char.ToUpperInvariant(ca);
                char uB = char.ToUpperInvariant(cb);
                if (uA != uB)
                {
                    return uA.CompareTo(uB);
                }
                ia++;
                ib++;
            }
        }

        return a.Length.CompareTo(b.Length);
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

            dynamic photoRoot = ResolvePhotoRoot(internalStorage);
            var subFolders = new List<(string Name, dynamic FolderItem)>();
            int directImageCount = 0;

            foreach (dynamic entry in photoRoot.Items())
            {
                if (entry.IsFolder)
                {
                    subFolders.Add(((string?)(entry.Name) ?? string.Empty, entry));
                }
                else
                {
                    string ext = Path.GetExtension((string?)(entry.Name) ?? string.Empty);
                    if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    {
                        directImageCount++;
                    }
                }
            }

            if (subFolders.Count == 0 && directImageCount == 0)
            {
                return new UsbIphoneStatus(true, false, deviceName, 0,
                    $"{deviceName} connected — unlock iPhone & tap 'Trust This Computer'.");
            }

            if (subFolders.Count == 0)
            {
                return new UsbIphoneStatus(true, true, deviceName, directImageCount,
                    $"{deviceName} connected & ready ({directImageCount} photo(s) found) — Zero browser/TLS needed");
            }

            subFolders.Sort((a, b) => ComparePhotoNames(a.Name, b.Name));
            var newest = subFolders[^1];
            int recentCount = 0;
            foreach (dynamic fileItem in newest.FolderItem.GetFolder.Items())
            {
                if (fileItem.IsFolder) continue;
                string ext = Path.GetExtension((string?)(fileItem.Name) ?? string.Empty);
                if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    recentCount++;
                }
            }

            return new UsbIphoneStatus(true, true, deviceName, recentCount,
                $"{deviceName} connected & ready ({subFolders.Count} folder(s) · {recentCount} photo(s) in {newest.Name}) — Zero browser/TLS needed");
        }
        catch (Exception ex)
        {
            return new UsbIphoneStatus(false, false, string.Empty, 0, $"USB probe warning: {ex.Message}");
        }
    }

    private static dynamic ResolvePhotoRoot(dynamic internalStorage)
    {
        dynamic rootFolder = internalStorage.GetFolder;
        dynamic? dcim = FindChildByNameContains(rootFolder, "DCIM");
        return dcim is not null ? dcim.GetFolder : rootFolder;
    }

    private static List<(string Key, string Name, dynamic Item)> EnumerateRecentPhotoFoldersOnStaThread(
        int maxRecentFolders,
        bool throwIfUnavailable)
    {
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

        dynamic? internalStorage = FindChildByNameContains(iphoneItem.GetFolder, "Internal Storage");
        if (internalStorage is null)
        {
            if (throwIfUnavailable)
                throw new InvalidOperationException("iPhone Internal Storage is locked. Unlock your iPhone screen and try again.");
            return [];
        }

        dynamic photoRoot = ResolvePhotoRoot(internalStorage);
        var subFolders = new List<(string Name, dynamic FolderItem)>();
        var collected = new List<(string FolderName, string FileName, dynamic Item)>();

        foreach (dynamic entry in photoRoot.Items())
        {
            if (entry.IsFolder)
            {
                subFolders.Add(((string?)(entry.Name) ?? "ROOT", entry));
            }
            else
            {
                string name = (string?)(entry.Name) ?? string.Empty;
                string ext = Path.GetExtension(name);
                if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    collected.Add(("ROOT", name, entry));
                }
            }
        }

        subFolders.Sort((a, b) => ComparePhotoNames(a.Name, b.Name));
        var targetFolders = subFolders.TakeLast(Math.Max(1, maxRecentFolders)).ToList();

        foreach (var (folderName, subFolder) in targetFolders)
        {
            foreach (dynamic fileItem in subFolder.GetFolder.Items())
            {
                if (fileItem.IsFolder) continue;
                string name = (string?)(fileItem.Name) ?? string.Empty;
                string ext = Path.GetExtension(name);
                if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                {
                    collected.Add((folderName, name, fileItem));
                }
            }
        }

        collected.Sort((a, b) =>
        {
            int fCmp = ComparePhotoNames(a.FolderName, b.FolderName);
            return fCmp != 0 ? fCmp : ComparePhotoNames(a.FileName, b.FileName);
        });

        return collected
            .Select(x => ($"{x.FolderName}/{x.FileName}", x.FileName, x.Item))
            .ToList();
    }

    private static IReadOnlyList<string> CopyItemsToDestination(
        List<(string Key, string Name, dynamic Item)> items,
        string destinationDir,
        ISet<string>? seenKeysToUpdate)
    {
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return [];
        dynamic shell = Activator.CreateInstance(shellType)!;
        var copiedPaths = new List<string>();

        foreach (var (key, name, item) in items)
        {
            // Stage each WPD copy in a unique temp subfolder because iOS "Automatic" transfer
            // mode may transcode IMG_7448.HEIC into IMG_7448.JPG on disk.
            string stageDir = Path.Combine(destinationDir, $".stage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stageDir);

            try
            {
                dynamic stageFolder = shell.NameSpace(stageDir);
                // 0x10 = FOF_NOCONFIRMATION, 0x04 = FOF_SILENT
                stageFolder.CopyHere(item, 0x14);

                string? landedPath = WaitForStagedFileReady(stageDir);
                if (landedPath is null) continue;

                string landedName = Path.GetFileName(landedPath);
                string ext = Path.GetExtension(landedName);
                string stem = Path.GetFileNameWithoutExtension(landedName);

                string finalPath = seenKeysToUpdate is not null || File.Exists(Path.Combine(destinationDir, landedName))
                    ? Path.Combine(destinationDir, $"{stem}-{DateTime.UtcNow:HHmmss-fff}{ext}")
                    : Path.Combine(destinationDir, landedName);

                File.Move(landedPath, finalPath, overwrite: false);
                copiedPaths.Add(finalPath);
                seenKeysToUpdate?.Add(key);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stageDir))
                    {
                        Directory.Delete(stageDir, recursive: true);
                    }
                }
                catch
                {
                    // Ignore transient cleanup failure.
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

    private static string? WaitForStagedFileReady(string stageDir)
    {
        for (int i = 0; i < 60; i++)
        {
            string[] files = Directory.GetFiles(stageDir);
            if (files.Length > 0)
            {
                string candidate = files[0];
                try
                {
                    using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.None);
                    if (fs.Length > 0) return candidate;
                }
                catch
                {
                    // Still transferring over WPD.
                }
            }
            Thread.Sleep(150);
        }
        return null;
    }
}
