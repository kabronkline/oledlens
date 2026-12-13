using System.Runtime.InteropServices;
using Microsoft.Win32;
using OledLens.Models;

namespace OledLens.Services;

/// <summary>
/// Enumerates active Windows monitors using QueryDisplayConfig (EDID, advanced color, SDR white level),
/// GDI/Shcore (Effective + Raw PPI), and EDID CTA-861 HDR metadata, then loads DirectWrite settings.
/// </summary>
public sealed class MonitorService
{
    private readonly IFontRegistryService _registryService;

    private sealed record TargetMetadata(
        string FriendlyName,
        string ManufacturerCode,
        ushort ProductCodeRaw,
        string ProductCodeHex,
        string MonitorDevicePath,
        string OutputTechnology,
        string ColorEncoding,
        int BitsPerColorChannel,
        bool IsChromaSubsampled,
        bool IsHdrEnabled,
        double SdrWhiteLevelNits,
        bool HasEdidOledSignature,
        double? EdidMinLum,
        double? EdidMaxLum,
        double? EdidMaxAvgLum);

    private sealed record GdiDisplayInfo(
        string DeviceName,
        int Width,
        int Height,
        int RefreshRate,
        uint DpiX,
        uint DpiY,
        uint RawDpiX,
        uint RawDpiY,
        bool IsPrimary,
        MonitorBounds Bounds);

    public MonitorService(IFontRegistryService registryService)
    {
        _registryService = registryService;
    }

    public IReadOnlyList<MonitorInfoModel> GetMonitors()
    {
        Dictionary<string, TargetMetadata> targetMetadataByGdi = QueryTargetMetadataByGdiDeviceName();
        Dictionary<string, GdiDisplayInfo> gdiDisplays = QueryGdiDisplays();

        var orderedDeviceNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in gdiDisplays.Keys) orderedDeviceNames.Add(key);
        foreach (string key in targetMetadataByGdi.Keys) orderedDeviceNames.Add(key);

        var result = new List<MonitorInfoModel>();
        foreach (string deviceName in orderedDeviceNames)
        {
            string displayKey = ExtractDisplayKey(deviceName);
            if (!FontRegistryService.IsValidDisplayKey(displayKey))
            {
                continue;
            }

            gdiDisplays.TryGetValue(deviceName, out GdiDisplayInfo? gdi);
            targetMetadataByGdi.TryGetValue(deviceName, out TargetMetadata? target);

            int width = gdi?.Width ?? 0;
            int height = gdi?.Height ?? 0;
            int refreshRate = gdi?.RefreshRate ?? 0;
            uint dpiX = gdi?.DpiX ?? 96;
            uint dpiY = gdi?.DpiY ?? 96;
            uint rawDpiX = gdi?.RawDpiX ?? 96;
            uint rawDpiY = gdi?.RawDpiY ?? 96;

            if (width == 0 || height == 0)
            {
                (width, height, refreshRate) = QueryDevMode(deviceName);
            }

            string friendlyName = !string.IsNullOrWhiteSpace(target?.FriendlyName)
                ? target.FriendlyName
                : $"Generic Monitor ({displayKey})";

            string mfg = target?.ManufacturerCode ?? string.Empty;
            ushort productRaw = target?.ProductCodeRaw ?? 0;
            string productHex = target?.ProductCodeHex ?? string.Empty;
            bool hasEdidOled = target?.HasEdidOledSignature ?? false;

            const double defaultDistInches = 28.0;
            double ppd = rawDpiX * defaultDistInches * Math.Tan(Math.PI / 180.0);

            var (detectedPanel, detectedLayout, reason) = OledPanelDatabase.DetectPanel(
                friendlyName,
                mfg,
                productRaw,
                rawDpiX,
                ppd,
                hasEdidOled,
                target?.OutputTechnology ?? "Unknown");

            DisplayFontSettings applied = _registryService.ReadDisplaySettings(displayKey);
            bool hasHklm = _registryService.HasHklmOverrides(displayKey, out string hklmSummary);

            result.Add(new MonitorInfoModel
            {
                DisplayKey = displayKey,
                DeviceName = deviceName,
                FriendlyName = friendlyName,
                ManufacturerCode = mfg,
                ProductCodeRaw = productRaw,
                ProductCodeHex = productHex,
                MonitorDevicePath = target?.MonitorDevicePath ?? string.Empty,
                OutputTechnology = target?.OutputTechnology ?? "Unknown",
                Width = width,
                Height = height,
                RefreshRate = refreshRate,
                DpiX = dpiX,
                DpiY = dpiY,
                RawDpiX = rawDpiX,
                RawDpiY = rawDpiY,
                ScalePercent = (int)Math.Round(dpiX * 100.0 / 96.0),
                IsPrimary = gdi?.IsPrimary ?? false,
                Bounds = gdi?.Bounds ?? default,
                ColorEncoding = target?.ColorEncoding ?? "RGB",
                BitsPerColorChannel = target?.BitsPerColorChannel ?? 8,
                IsChromaSubsampled = target?.IsChromaSubsampled ?? false,
                IsHdrEnabled = target?.IsHdrEnabled ?? false,
                SdrWhiteLevelNits = target?.SdrWhiteLevelNits ?? 80.0,
                HasEdidOledSignature = hasEdidOled,
                EdidMinLuminanceNits = target?.EdidMinLum,
                EdidMaxLuminanceNits = target?.EdidMaxLum,
                EdidMaxAvgLuminanceNits = target?.EdidMaxAvgLum,
                HasHklmFallbackValues = hasHklm,
                HklmSummary = hklmSummary,
                DetectedLayout = detectedLayout,
                SelectedLayout = detectedLayout,
                DetectedPanelType = detectedPanel,
                PanelMatchReason = reason,
                SelectedPanelType = detectedPanel,
                AppliedSettings = applied,
                DraftSettings = applied.Clone()
            });
        }

        return result
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.DisplayKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string ExtractDisplayKey(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return string.Empty;
        }

        const string prefix = @"\\.\";
        string stripped = deviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? deviceName[prefix.Length..]
            : deviceName;

        int slashIndex = stripped.IndexOf('\\');
        return slashIndex >= 0 ? stripped[..slashIndex] : stripped;
    }

    private static Dictionary<string, TargetMetadata> QueryTargetMetadataByGdiDeviceName()
    {
        var map = new Dictionary<string, TargetMetadata>(StringComparer.OrdinalIgnoreCase);

        int status = NativeMethods.GetDisplayConfigBufferSizes(
            NativeMethods.QDC_ONLY_ACTIVE_PATHS,
            out uint pathCount,
            out uint modeCount);

        if (status != 0 || pathCount == 0)
        {
            return map;
        }

        var paths = new NativeMethods.DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new NativeMethods.DISPLAYCONFIG_MODE_INFO[modeCount];

        status = NativeMethods.QueryDisplayConfig(
            NativeMethods.QDC_ONLY_ACTIVE_PATHS,
            ref pathCount,
            paths,
            ref modeCount,
            modes,
            IntPtr.Zero);

        if (status != 0)
        {
            return map;
        }

        for (int i = 0; i < pathCount; i++)
        {
            var path = paths[i];

            var sourceName = new NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                    size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = path.sourceInfo.adapterId,
                    id = path.sourceInfo.id
                }
            };

            if (NativeMethods.DisplayConfigGetDeviceInfo(ref sourceName) != 0 ||
                string.IsNullOrWhiteSpace(sourceName.viewGdiDeviceName))
            {
                continue;
            }

            var targetName = new NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = path.targetInfo.adapterId,
                    id = path.targetInfo.id
                }
            };

            if (NativeMethods.DisplayConfigGetDeviceInfo(ref targetName) == 0)
            {
                // Bit 2 (0x04) = edidIdsValid in DISPLAYCONFIG_TARGET_DEVICE_NAME_FLAGS
                bool edidIdsValid = (targetName.flags & 0x04) != 0;
                string mfg = edidIdsValid ? OledPanelDatabase.DecodeEdidManufacturerId(targetName.edidManufactureId) : string.Empty;
                ushort productRaw = edidIdsValid ? targetName.edidProductCodeId : (ushort)0;
                string productHex = productRaw != 0 ? $"0x{productRaw:X4}" : string.Empty;
                string friendly = targetName.monitorFriendlyDeviceName?.Trim() ?? string.Empty;
                string devicePath = targetName.monitorDevicePath?.Trim() ?? string.Empty;
                string outputTech = FormatOutputTechnology(targetName.outputTechnology);

                var (colorEncoding, bpc, isSubsampled, isHdr) = QueryAdvancedColorInfo(path.targetInfo.adapterId, path.targetInfo.id);
                double sdrWhiteNits = QuerySdrWhiteLevelNits(path.targetInfo.adapterId, path.targetInfo.id);
                var (hasOledSig, minLum, maxLum, maxAvgLum) = TryReadEdidHdrSignature(devicePath);

                if (!map.ContainsKey(sourceName.viewGdiDeviceName) || !string.IsNullOrWhiteSpace(friendly))
                {
                    map[sourceName.viewGdiDeviceName] = new TargetMetadata(
                        friendly,
                        mfg,
                        productRaw,
                        productHex,
                        devicePath,
                        outputTech,
                        colorEncoding,
                        bpc,
                        isSubsampled,
                        isHdr,
                        sdrWhiteNits,
                        hasOledSig,
                        minLum,
                        maxLum,
                        maxAvgLum);
                }
            }
        }

        return map;
    }

    private static (string Encoding, int Bpc, bool IsSubsampled, bool IsHdr) QueryAdvancedColorInfo(
        NativeMethods.LUID adapterId,
        uint targetId)
    {
        var packet = new NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                adapterId = adapterId,
                id = targetId
            }
        };

        if (NativeMethods.DisplayConfigGetDeviceInfo(ref packet) != 0)
        {
            return ("RGB", 8, false, false);
        }

        bool advancedColorEnabled = (packet.value & 0x02) != 0;
        string encoding = packet.colorEncoding switch
        {
            0 => "RGB",
            1 => "YCbCr 4:4:4",
            2 => "YCbCr 4:2:2",
            3 => "YCbCr 4:2:0",
            4 => "Intensity",
            _ => "RGB"
        };
        bool subsampled = packet.colorEncoding is 2 or 3;
        int bpc = packet.bitsPerColorChannel > 0 ? packet.bitsPerColorChannel : 8;
        return (encoding, bpc, subsampled, advancedColorEnabled);
    }

    private static double QuerySdrWhiteLevelNits(NativeMethods.LUID adapterId, uint targetId)
    {
        var packet = new NativeMethods.DISPLAYCONFIG_SDR_WHITE_LEVEL
        {
            header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_SDR_WHITE_LEVEL>(),
                adapterId = adapterId,
                id = targetId
            }
        };

        if (NativeMethods.DisplayConfigGetDeviceInfo(ref packet) == 0 && packet.SDRWhiteLevel > 0)
        {
            return Math.Round((packet.SDRWhiteLevel / 1000.0) * 80.0, 0);
        }
        return 80.0;
    }

    private static (bool HasOledSignature, double? MinNits, double? MaxNits, double? MaxAvgNits) TryReadEdidHdrSignature(string monitorDevicePath)
    {
        if (string.IsNullOrWhiteSpace(monitorDevicePath))
        {
            return (false, null, null, null);
        }

        try
        {
            string trimmed = monitorDevicePath;
            if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                trimmed = trimmed[4..];
            }

            string[] parts = trimmed.Split('#', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !string.Equals(parts[0], "DISPLAY", StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, null, null);
            }

            string regPath = $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters";
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(regPath, writable: false);
            if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 256)
            {
                return (false, null, null, null);
            }

            int extCount = Math.Min(edid[126], (edid.Length - 128) / 128);
            for (int extIdx = 0; extIdx < extCount; extIdx++)
            {
                int offset = 128 * (1 + extIdx);
                if (edid[offset] != 0x02) continue; // CTA-861 extension

                int dtdStart = Math.Clamp((int)edid[offset + 2], 4, 127);
                int pos = offset + 4;
                int limit = offset + dtdStart;

                while (pos < limit)
                {
                    byte hdr = edid[pos];
                    int tag = (hdr >> 5) & 0x07;
                    int len = hdr & 0x1F;
                    if (len == 0 || pos + 1 + len > offset + 127)
                    {
                        break;
                    }

                    // Tag 7 = Use Extended Tag, ExtTag 6 = HDR Static Metadata Data Block
                    if (tag == 7 && len >= 4 && edid[pos + 1] == 6)
                    {
                        double maxNits = 50.0 * Math.Pow(2.0, edid[pos + 4] / 32.0);
                        double maxAvgNits = len >= 5 ? 50.0 * Math.Pow(2.0, edid[pos + 5] / 32.0) : maxNits;
                        double minNits = len >= 6 ? maxNits * Math.Pow(edid[pos + 6] / 255.0, 2.0) / 100.0 : 0.0;

                        // Self-emissive OLEDs report near-zero black luminance (< 0.01 nits) and significant ABL peak/full-frame ratio
                        bool isOled = minNits < 0.01 && maxNits > 200.0 && maxNits >= maxAvgNits * 1.35;
                        return (isOled, minNits, Math.Round(maxNits, 1), Math.Round(maxAvgNits, 1));
                    }

                    pos += 1 + len;
                }
            }
        }
        catch
        {
            // Ignore permission or malformed EDID errors.
        }

        return (false, null, null, null);
    }

    private static string FormatOutputTechnology(uint tech) => tech switch
    {
        0x80000000 => "Internal",
        11 => "Internal (eDP)",
        10 => "DisplayPort",
        5 => "HDMI",
        4 => "DVI",
        15 => "USB-C / Miracast",
        _ => "Display"
    };

    private static Dictionary<string, GdiDisplayInfo> QueryGdiDisplays()
    {
        var map = new Dictionary<string, GdiDisplayInfo>(StringComparer.OrdinalIgnoreCase);

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr _, ref NativeMethods.RECT _, IntPtr _) =>
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };

                if (!NativeMethods.GetMonitorInfo(hMonitor, ref info) ||
                    string.IsNullOrWhiteSpace(info.szDevice))
                {
                    return true;
                }

                uint dpiX = 96;
                uint dpiY = 96;
                if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint x, out uint y) == 0 && x > 0)
                {
                    dpiX = x;
                    dpiY = y;
                }

                uint rawX = dpiX;
                uint rawY = dpiY;
                if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_RAW_DPI, out uint rx, out uint ry) == 0 && rx > 0)
                {
                    rawX = rx;
                    rawY = ry;
                }

                var (width, height, refresh) = QueryDevMode(info.szDevice);
                if (width == 0 || height == 0)
                {
                    width = Math.Abs(info.rcMonitor.Right - info.rcMonitor.Left);
                    height = Math.Abs(info.rcMonitor.Bottom - info.rcMonitor.Top);
                }

                map[info.szDevice] = new GdiDisplayInfo(
                    info.szDevice,
                    width,
                    height,
                    refresh,
                    dpiX,
                    dpiY,
                    rawX,
                    rawY,
                    (info.dwFlags & 1) != 0,
                    new MonitorBounds(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom));

                return true;
            },
            IntPtr.Zero);

        return map;
    }

    private static (int Width, int Height, int RefreshRate) QueryDevMode(string deviceName)
    {
        var dm = new NativeMethods.DEVMODEW
        {
            dmSize = (ushort)Marshal.SizeOf<NativeMethods.DEVMODEW>()
        };

        if (NativeMethods.EnumDisplaySettingsEx(deviceName, NativeMethods.ENUM_CURRENT_SETTINGS, ref dm, 0))
        {
            return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency);
        }

        return (0, 0, 0);
    }
}
