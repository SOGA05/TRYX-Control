using System.Globalization;
using System.Runtime.InteropServices;
using TryxControl.Core.Device;

namespace TryxControl.App;

/// <summary>
/// Lightweight Windows metrics without any driver: CPU usage (GetSystemTimes), memory (GlobalMemoryStatusEx),
/// GPU usage/temperature through NVIDIA's NVML (installed with the NVIDIA driver), "--" when unavailable.
/// CPU temperature needs a kernel driver on Windows; TRYX Control does not install one, so it is not offered.
/// </summary>
internal sealed class SystemMetrics : IDisposable
{
    private readonly object _gate = new();
    private long _idle, _kernel, _user;
    private double _cpu;
    private DateTime _cpuAt;
    private nint _gpu;
    private bool _nvml;

    public SystemMetrics()
    {
        try
        {
            if (Nvml.nvmlInit_v2() == 0 && Nvml.nvmlDeviceGetHandleByIndex_v2(0, out _gpu) == 0) _nvml = true;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        SampleCpu();
    }

    public bool HasGpu => _nvml;

    public static IReadOnlyList<OverlayMetric> Available(bool gpu) =>
        gpu ? [OverlayMetric.CpuUsage, OverlayMetric.GpuUsage, OverlayMetric.GpuTemperature, OverlayMetric.MemoryUsage, OverlayMetric.Clock]
            : [OverlayMetric.CpuUsage, OverlayMetric.MemoryUsage, OverlayMetric.Clock];

    public (string value, string unit) Read(OverlayMetric metric)
    {
        if (metric.DateTime)
        {
            var now = DateTime.Now;
            return (now.ToString("d", CultureInfo.CurrentCulture), now.ToString("HH:mm", CultureInfo.CurrentCulture));
        }
        double? v = metric.Key switch
        {
            "cpu_usage" => Cpu(),
            "mem_usage" => Memory(),
            "gpu_usage" => _nvml && Nvml.nvmlDeviceGetUtilizationRates(_gpu, out var u) == 0 ? u.gpu : null,
            "gpu_temp" => _nvml && Nvml.nvmlDeviceGetTemperature(_gpu, 0, out uint t) == 0 ? t : null,
            _ => null,
        };
        return (v is null ? "--" : Math.Round(v.Value).ToString(CultureInfo.InvariantCulture), metric.Unit);
    }

    private double Cpu()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _cpuAt >= TimeSpan.FromMilliseconds(900)) SampleCpu();
            return _cpu;
        }
    }

    private void SampleCpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return;
        long di = idle - _idle, dk = kernel - _kernel, du = user - _user;
        long total = dk + du; // kernel time includes idle time
        if (_cpuAt != default && total > 0) _cpu = Math.Clamp(100.0 * (total - di) / total, 0, 100);
        (_idle, _kernel, _user, _cpuAt) = (idle, kernel, user, DateTime.UtcNow);
    }

    private static double? Memory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? status.dwMemoryLoad : null;
    }

    public void Dispose()
    {
        if (_nvml) { try { Nvml.nvmlShutdown(); } catch (DllNotFoundException) { } }
        _nvml = false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    private static class Nvml
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Utilization { public uint gpu, memory; }

        [DllImport("nvml.dll")] public static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] public static extern int nvmlShutdown();
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization utilization);
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetTemperature(nint device, int sensor, out uint temperature);
    }
}
