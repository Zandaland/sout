using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sout.Core.SpeechModels;

public sealed record HardwareAccelerationInfo(
    string AdapterName,
    string Vendor,
    bool HasCuda,
    bool HasVulkan,
    bool HasLocalGgufRuntime,
    string? RuntimeDllPath)
{
    public bool IsGpuAccelerated => HasCuda || HasVulkan;

    public string BackendLabel => (HasCuda, HasVulkan) switch
    {
        (true, true) => "CUDA + Vulkan",
        (true, false) => "CUDA",
        (false, true) => "Vulkan",
        _ => "CPU"
    };

    public string SummaryBadge => IsGpuAccelerated
        ? $"{AdapterName} · {BackendLabel}"
        : $"{AdapterName} · CPU mode";
}

/// <summary>
/// Lightweight Windows GPU and compute backend detector (NVIDIA CUDA / Vulkan / CPU)
/// using Win32 EnumDisplayDevicesW and NativeLibrary probing with zero external dependencies.
/// </summary>
public static class HardwareAccelerationDetector
{
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    private static readonly Lazy<HardwareAccelerationInfo> Cached = new(DetectInternal);

    public static HardwareAccelerationInfo Detect() => Cached.Value;

    public static HardwareAccelerationInfo DetectInternal()
    {
        var adapters = EnumerateAdapters();
        var primary = SelectPrimaryAdapter(adapters);
        var vendor = ClassifyVendor(primary);

        bool hasCuda = vendor == "NVIDIA" && ProbeNativeLibrary("nvcuda.dll");
        bool hasVulkan = ProbeNativeLibrary("vulkan-1.dll");
        var runtimePath = TranscribeCppEngine.FindRuntimeDll();

        return new HardwareAccelerationInfo(
            AdapterName: primary,
            Vendor: vendor,
            HasCuda: hasCuda,
            HasVulkan: hasVulkan,
            HasLocalGgufRuntime: !string.IsNullOrEmpty(runtimePath),
            RuntimeDllPath: runtimePath);
    }

    public static string ClassifyVendor(string adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName)) return "CPU";
        if (adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (adapterName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            adapterName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (adapterName.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return "GPU";
    }

    public static string SelectPrimaryAdapter(IReadOnlyList<string> adapters)
    {
        var real = adapters
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Where(a => !a.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
            .Where(a => !a.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (real.Count == 0) return "CPU";

        // Prefer discrete NVIDIA/AMD GPUs over integrated graphics
        var nvidia = real.FirstOrDefault(a => a.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        if (nvidia is not null) return nvidia;

        var amd = real.FirstOrDefault(a =>
            a.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
            a.Contains("AMD", StringComparison.OrdinalIgnoreCase));
        if (amd is not null) return amd;

        var intelArc = real.FirstOrDefault(a => a.Contains("Arc", StringComparison.OrdinalIgnoreCase));
        if (intelArc is not null) return intelArc;

        return real[0];
    }

    private const string DisplayClassKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static List<string> EnumerateAdapters()
    {
        var results = new List<string>();

        // 1. Read all installed display adapters from the Windows Display class registry key.
        // This includes discrete Optimus / render-only GPUs that are not directly wired to a monitor.
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassKeyPath, writable: false);
            if (classKey is not null)
            {
                foreach (var subName in classKey.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                    try
                    {
                        using var sub = classKey.OpenSubKey(subName, writable: false);
                        if (sub?.GetValue("DriverDesc") is string desc && !string.IsNullOrWhiteSpace(desc))
                        {
                            results.Add(desc.Trim());
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // 2. Also include adapters reported by EnumDisplayDevicesW as a fallback.
        try
        {
            for (uint i = 0; i < 32; i++)
            {
                var dev = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
                if (!EnumDisplayDevicesW(null, i, ref dev, 0)) break;
                if ((dev.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrWhiteSpace(dev.DeviceString))
                {
                    results.Add(dev.DeviceString.Trim());
                }
            }
        }
        catch { }

        return results;
    }

    private static bool ProbeNativeLibrary(string libraryName)
    {
        try
        {
            if (NativeLibrary.TryLoad(libraryName, out var handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
        }
        catch { }
        return false;
    }
}
