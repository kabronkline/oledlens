using System.Runtime.InteropServices;
using OledLens.Models;

namespace OledLens.Services;

public interface IDdcCiMonitorService
{
    Task<MonitorHardwareSettings> ReadHardwareSettingsAsync(string displayKey, CancellationToken cancellationToken = default);
    Task<bool> ApplyHardwareSettingsAsync(string displayKey, MonitorHardwareSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>
/// Controls physical OLED monitor hardware settings (Brightness, Contrast, Sharpness) over DDC/CI.
/// Serializes I2C VCP calls off the UI thread with pacing so monitor controllers do not NACK.
/// </summary>
public sealed class DdcCiMonitorService : IDdcCiMonitorService
{
    private const byte VcpBrightness = 0x10;
    private const byte VcpContrast = 0x12;
    private const byte VcpRedGain = 0x16;
    private const byte VcpGreenGain = 0x18;
    private const byte VcpBlueGain = 0x1A;
    private const byte VcpSharpness = 0x87;

    private readonly SemaphoreSlim _i2cGate = new(1, 1);

    public async Task<MonitorHardwareSettings> ReadHardwareSettingsAsync(string displayKey, CancellationToken cancellationToken = default)
    {
        await _i2cGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadInternal(displayKey), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _i2cGate.Release();
        }
    }

    public async Task<bool> ApplyHardwareSettingsAsync(string displayKey, MonitorHardwareSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.IsSupported)
        {
            return false;
        }

        await _i2cGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ApplyInternal(displayKey, settings), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _i2cGate.Release();
        }
    }

    private static MonitorHardwareSettings ReadInternal(string displayKey)
    {
        IntPtr hMonitor = FindHMonitorForDisplayKey(displayKey);
        if (hMonitor == IntPtr.Zero)
        {
            return new MonitorHardwareSettings { IsSupported = false };
        }

        if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
        {
            return new MonitorHardwareSettings { IsSupported = false };
        }

        var physicalMonitors = new NativeMethods.PHYSICAL_MONITOR[count];
        if (!NativeMethods.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
        {
            return new MonitorHardwareSettings { IsSupported = false };
        }

        try
        {
            IntPtr phys = physicalMonitors[0].hPhysicalMonitor;
            var result = new MonitorHardwareSettings();
            bool anySupported = false;

            if (TryGetVcp(phys, VcpBrightness, out uint bright, out uint brightMax))
            {
                result.BrightnessMax = (int)Math.Max(1, brightMax);
                result.Brightness = (int)bright;
                anySupported = true;
            }
            Thread.Sleep(35);

            if (TryGetVcp(phys, VcpContrast, out uint contrast, out uint contrastMax))
            {
                result.ContrastMax = (int)Math.Max(1, contrastMax);
                result.Contrast = (int)contrast;
                anySupported = true;
            }
            Thread.Sleep(35);

            if (TryGetVcp(phys, VcpSharpness, out uint sharp, out uint sharpMax))
            {
                result.SharpnessMax = (int)Math.Max(1, sharpMax);
                result.Sharpness = (int)sharp;
                anySupported = true;
            }
            Thread.Sleep(35);

            if (TryGetVcp(phys, VcpRedGain, out uint r, out _)) result.RedGain = (int)r;
            Thread.Sleep(25);
            if (TryGetVcp(phys, VcpGreenGain, out uint g, out _)) result.GreenGain = (int)g;
            Thread.Sleep(25);
            if (TryGetVcp(phys, VcpBlueGain, out uint b, out _)) result.BlueGain = (int)b;

            result.IsSupported = anySupported;
            return result;
        }
        finally
        {
            _ = NativeMethods.DestroyPhysicalMonitors(count, physicalMonitors);
        }
    }

    private static bool ApplyInternal(string displayKey, MonitorHardwareSettings settings)
    {
        IntPtr hMonitor = FindHMonitorForDisplayKey(displayKey);
        if (hMonitor == IntPtr.Zero) return false;

        if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
        {
            return false;
        }

        var physicalMonitors = new NativeMethods.PHYSICAL_MONITOR[count];
        if (!NativeMethods.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
        {
            return false;
        }

        try
        {
            IntPtr phys = physicalMonitors[0].hPhysicalMonitor;
            bool ok = false;

            if (NativeMethods.SetVCPFeature(phys, VcpBrightness, (uint)Math.Clamp(settings.Brightness, 0, settings.BrightnessMax)))
            {
                ok = true;
            }
            Thread.Sleep(50);

            if (NativeMethods.SetVCPFeature(phys, VcpContrast, (uint)Math.Clamp(settings.Contrast, 0, settings.ContrastMax)))
            {
                ok = true;
            }
            Thread.Sleep(50);

            if (NativeMethods.SetVCPFeature(phys, VcpSharpness, (uint)Math.Clamp(settings.Sharpness, 0, settings.SharpnessMax)))
            {
                ok = true;
            }
            Thread.Sleep(50);

            return ok;
        }
        finally
        {
            _ = NativeMethods.DestroyPhysicalMonitors(count, physicalMonitors);
        }
    }

    private static bool TryGetVcp(IntPtr physicalMonitor, byte code, out uint current, out uint max)
    {
        return NativeMethods.GetVCPFeatureAndVCPFeatureReply(physicalMonitor, code, out _, out current, out max);
    }

    private static IntPtr FindHMonitorForDisplayKey(string displayKey)
    {
        IntPtr matched = IntPtr.Zero;

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr _, ref NativeMethods.RECT _, IntPtr _) =>
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };

                if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
                {
                    string key = MonitorService.ExtractDisplayKey(info.szDevice);
                    if (string.Equals(key, displayKey, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = hMonitor;
                        return false;
                    }
                }
                return true;
            },
            IntPtr.Zero);

        return matched;
    }
}
