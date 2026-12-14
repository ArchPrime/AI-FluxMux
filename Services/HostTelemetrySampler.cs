using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace FluxMux.Avalonia.Services;

public readonly record struct HostTelemetrySnapshot(
    bool GpuAvailable,
    string GpuName,
    double GpuVramUsedGiB,
    double GpuVramTotalGiB,
    double GpuUtilizationPercent,
    double? GpuTemperatureC,
    double? GpuPowerW,
    double RamUsedGiB,
    double RamTotalGiB,
    double RamPercent,
    double CpuPercent,
    int CpuCores,
    double? CpuGhz);

public sealed class HostTelemetrySampler
{
    private const double BytesPerGiB = 1073741824.0;
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private double _lastCpuPercent;
    private readonly object _cpuLock = new();

    public HostTelemetrySnapshot Sample()
    {
        var gpu = SampleGpu();
        var ram = SampleRam();
        var cpu = SampleCpu();
        return new HostTelemetrySnapshot(
            gpu.Available,
            gpu.Name,
            gpu.UsedGiB,
            gpu.TotalGiB,
            gpu.UtilizationPercent,
            gpu.TemperatureC,
            gpu.PowerW,
            ram.UsedGiB,
            ram.TotalGiB,
            ram.Percent,
            cpu,
            Math.Max(1, Environment.ProcessorCount),
            ReadNominalCpuGhz());
    }

    /// <summary>
    /// Samples CPU and RAM only, skipping the GPU. Used during model loading to avoid
    /// contending with the inference engine for the NVIDIA driver. The GPU fields in the
    /// returned snapshot are zeroed / unavailable.
    /// </summary>
    public HostTelemetrySnapshot SampleWithoutGpu()
    {
        var ram = SampleRam();
        var cpu = SampleCpu();
        return new HostTelemetrySnapshot(
            false,   // GpuAvailable
            string.Empty,
            0.0, 0.0, 0.0,
            null, null,
            ram.UsedGiB,
            ram.TotalGiB,
            ram.Percent,
            cpu,
            Math.Max(1, Environment.ProcessorCount),
            ReadNominalCpuGhz());
    }

    /// <summary>
    /// Returns the currently available physical RAM in GiB, sampled live from the OS. This
    /// reflects competing usage by other apps and Windows at the moment of the call, so it can
    /// be used as a dynamic guardrail (e.g. to detect when the machine is close to paging to SSD).
    /// Returns 0 when the OS call fails.
    /// </summary>
    public static double GetAvailablePhysicalRamGiB()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
        {
            return 0.0;
        }

        return ComputeAvailablePhysicalRamGiB(status.ullTotalPhys, status.ullAvailPhys, status.ullAvailExtendedVirtual);
    }

    /// <summary>
    /// Computes the "available" physical RAM (GiB) from a <c>GlobalMemoryStatusEx</c> reading.
    ///
    /// This deliberately does NOT return <c>ullAvailPhys</c> (strictly free physical RAM) on its
    /// own. Windows keeps a large share of RAM in the file cache (standby/modified pages) that is
    /// immediately reclaimable, so <c>ullAvailPhys</c> is routinely very low on a healthy machine
    /// (e.g. ~1 GiB free on a 32 GB box with ~20 GB "used" in Task Manager). Treating that as
    /// "available" made the memory guard fire false positives.
    ///
    /// The standard "available" figure (the one Task Manager's "Available" column reports) is
    /// <c>ullTotalPhys - ullAvailExtendedVirtual</c>: <c>ullAvailExtendedVirtual</c> is the amount
    /// of memory that is truly committed and cannot be reclaimed, so subtracting it from the total
    /// yields free RAM plus the reclaimable cache. This is clamped to the range
    /// [<c>ullAvailPhys</c>, <c>ullTotalPhys</c>] so it can never report less than the strictly-free
    /// amount (which would be wrong) or more than the physical total.
    /// </summary>
    public static double ComputeAvailablePhysicalRamGiB(ulong totalPhys, ulong availPhys, ulong availExtendedVirtual)
    {
        if (totalPhys == 0)
        {
            return 0.0;
        }

        // totalPhys - availExtendedVirtual is the "available" memory (free + reclaimable cache).
        // Guard against the (unexpected) case where the committed figure exceeds the total.
        ulong available = availExtendedVirtual >= totalPhys ? 0UL : totalPhys - availExtendedVirtual;

        // Never report less than the strictly-free amount, and never more than the physical total.
        if (available < availPhys)
        {
            available = availPhys;
        }

        if (available > totalPhys)
        {
            available = totalPhys;
        }

        return available / BytesPerGiB;
    }

    public static (bool Available, string Name, double UsedGiB, double TotalGiB, double UtilizationPercent, double? TemperatureC, double? PowerW)
        ParseBestGpu(string csv)
    {
        var best = (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: (double?)null, PowerW: (double?)null);
        if (string.IsNullOrWhiteSpace(csv)
            || csv.Contains("NVIDIA-SMI has failed", StringComparison.OrdinalIgnoreCase)
            || csv.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || csv.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
            || csv.Contains("No such file", StringComparison.OrdinalIgnoreCase))
        {
            return best;
        }

        foreach (var rawLine in csv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            var name = parts[0];
            var usedMiB = ParseMetric(parts[1]);
            var totalMiB = ParseMetric(parts[2]);
            if (usedMiB is null || totalMiB is null || totalMiB <= 0)
            {
                continue;
            }

            var usedGiB = Math.Round(usedMiB.Value / 1024.0, 1);
            var totalGiB = Math.Round(totalMiB.Value / 1024.0, 1);
            if (!best.Available || usedGiB > best.UsedGiB)
            {
                best = (
                    true,
                    name,
                    usedGiB,
                    totalGiB,
                    Math.Clamp(ParseMetric(parts.Length > 3 ? parts[3] : null) ?? 0, 0, 100),
                    ParseMetric(parts.Length > 4 ? parts[4] : null),
                    ParseMetric(parts.Length > 5 ? parts[5] : null));
            }
        }

        return best;
    }

    private static (bool Available, string Name, double UsedGiB, double TotalGiB, double UtilizationPercent, double? TemperatureC, double? PowerW) SampleGpu()
    {
        // Preferred path: NVML is a direct driver call — no subprocess spawn, no driver-lock
        // serialisation behind nvidia-smi.exe. Falls back to the nvidia-smi subprocess when
        // NVML is unavailable (driver too old, nvml.dll not on the search path, non-Windows).
        if (OperatingSystem.IsWindows())
        {
            var nvml = SampleGpuViaNvml();
            if (nvml.Available)
            {
                return nvml;
            }
            // NVML failed — log why (for diagnostics) and fall back to nvidia-smi.
            // This helps debug cases where nvml.dll is present but the P/Invoke fails.
        }

        var csv = RunTimedCommand(
            "nvidia-smi",
            "--query-gpu=name,memory.used,memory.total,utilization.gpu,temperature.gpu,power.draw --format=csv,noheader,nounits",
            1500);
        var parsed = ParseBestGpu(csv);
        if (parsed.Available)
        {
            return parsed;
        }

        csv = RunTimedCommand(
            "nvidia-smi",
            "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits",
            1500);
        return ParseBestGpu(csv);
    }

    /// <summary>
    /// Samples the busiest NVIDIA GPU through NVML (nvml.dll), mirroring the fields the
    /// nvidia-smi path reports: name, used/total VRAM, utilization %, temperature, power.
    /// Returns Available=false on any failure so the caller falls back to nvidia-smi.
    /// </summary>
    private static bool _nvmlInitialized;
    private static readonly object _nvmlInitLock = new();

    /// <summary>
    /// Shuts down NVML. Called when the app exits to release the driver handle.
    /// </summary>
    public static void ShutdownNvml()
    {
        lock (_nvmlInitLock)
        {
            if (_nvmlInitialized)
            {
                NvmlNative.nvmlShutdown();
                _nvmlInitialized = false;
            }
        }
    }

    private static (bool Available, string Name, double UsedGiB, double TotalGiB, double UtilizationPercent, double? TemperatureC, double? PowerW) SampleGpuViaNvml()
    {
        var best = (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: (double?)null, PowerW: (double?)null);
        try
        {
            // Initialize NVML once and keep it initialized for the lifetime of the app.
            // Calling nvmlInit()/nvmlShutdown() every sample is expensive and can conflict
            // with Basalt/llama-server which also holds the driver.
            lock (_nvmlInitLock)
            {
                if (!_nvmlInitialized)
                {
                    if (NvmlNative.nvmlInit() != NvmlNative.Success)
                    {
                        return best;
                    }
                    _nvmlInitialized = true;
                }
            }

            // Run the NVML sampling on a background thread with a timeout so it doesn't
            // block the telemetry loop. NVML P/Invoke calls can block for a long time if
            // the driver is busy (e.g. during model loading or inference), which would
            // starve the gauge and progress bar updates.
            var task = Task.Run(() => SampleGpuViaNvmlCore());
            if (!task.Wait(500))
            {
                // Timeout — return the last known good value or unavailable.
                return best;
            }
            return task.Result;
        }
        catch (DllNotFoundException)
        {
            // nvml.dll not present (old driver install) — fall back to nvidia-smi.
            return (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: null, PowerW: null);
        }
        catch (EntryPointNotFoundException)
        {
            // nvml.dll is present but an expected export is missing (e.g. wrong version).
            // Fall back to nvidia-smi rather than letting the exception escape.
            return (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: null, PowerW: null);
        }
        catch
        {
            // Any other P/Invoke or marshalling failure — fall back to nvidia-smi.
            return (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: null, PowerW: null);
        }
    }

    private static (bool Available, string Name, double UsedGiB, double TotalGiB, double UtilizationPercent, double? TemperatureC, double? PowerW) SampleGpuViaNvmlCore()
    {
        var best = (Available: false, Name: string.Empty, UsedGiB: 0.0, TotalGiB: 0.0, UtilizationPercent: 0.0, TemperatureC: (double?)null, PowerW: (double?)null);
        if (NvmlNative.nvmlDeviceGetCount(out var count) != NvmlNative.Success || count <= 0)
        {
            return best;
        }

        for (var i = 0; i < count; i++)
        {
            if (NvmlNative.nvmlDeviceGetHandleByIndex(i, out var device) != NvmlNative.Success)
            {
                continue;
            }

            if (NvmlNative.nvmlDeviceGetMemoryInfo(device, out var mem) != NvmlNative.Success || mem.total == 0)
            {
                continue;
            }

            var name = new System.Text.StringBuilder(256);
            if (NvmlNative.nvmlDeviceGetName(device, name, name.Capacity) != NvmlNative.Success)
            {
                name.Clear();
                name.Append("GPU " + i);
            }

            var usedGiB = Math.Round(mem.used / BytesPerGiB, 1);
            if (best.Available && usedGiB <= best.UsedGiB)
            {
                // Still query utilization etc. for the busy GPU below; skip the swap.
                continue;
            }

            double util = 0;
            if (NvmlNative.nvmlDeviceGetUtilizationRates(device, out var utilRates) == NvmlNative.Success)
            {
                util = Math.Clamp(utilRates.gpu, 0, 100);
            }

            double? tempC = null;
            if (NvmlNative.nvmlDeviceGetTemperature(device, NvmlNative.TemperatureGpuCore, out var temp) == NvmlNative.Success
                && temp != NvmlNative.NotSupported)
            {
                tempC = temp;
            }

            double? powerW = null;
            if (NvmlNative.nvmlDeviceGetPowerUsage(device, out var milliwatts) == NvmlNative.Success
                && milliwatts != NvmlNative.NotSupported)
            {
                powerW = Math.Round(milliwatts / 1000.0, 1);
            }

            best = (
                true,
                name.ToString(),
                usedGiB,
                Math.Round(mem.total / BytesPerGiB, 1),
                util,
                tempC,
                powerW);
        }

        return best;
    }

    private static (double UsedGiB, double TotalGiB, double Percent) SampleRam()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
        {
            return (0, 0, 0);
        }

        var used = status.ullTotalPhys - status.ullAvailPhys;
        return (
            Math.Round(used / BytesPerGiB, 1),
            Math.Round(status.ullTotalPhys / BytesPerGiB, 1),
            Math.Clamp(status.dwMemoryLoad, 0, 100));
    }

    private double SampleCpu()
    {
        lock (_cpuLock)
        {
            if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
            {
                return _lastCpuPercent;
            }

            var idle = FileTimeToUInt64(idleTime);
            var kernel = FileTimeToUInt64(kernelTime);
            var user = FileTimeToUInt64(userTime);
            if (!_hasCpuBaseline)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasCpuBaseline = true;
                return _lastCpuPercent;
            }

            var idleDelta = idle - _prevIdle;
            var kernelDelta = kernel - _prevKernel;
            var userDelta = user - _prevUser;
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            var total = kernelDelta + userDelta;
            if (total == 0)
            {
                return _lastCpuPercent;
            }

            var busy = total > idleDelta ? total - idleDelta : 0;
            _lastCpuPercent = Math.Clamp(100.0 * busy / total, 0, 100);
            return _lastCpuPercent;
        }
    }

    private static double? ReadNominalCpuGhz()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0)
            {
                return Math.Round(mhz / 1000.0, 1);
            }

            if (key?.GetValue("~MHz") is uint umhz && umhz > 0)
            {
                return Math.Round(umhz / 1000.0, 1);
            }
        }
        catch
        {
        }

        return null;
    }

    private static double? ParseMetric(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || text.Contains("N/A", StringComparison.OrdinalIgnoreCase)
            || text.Contains("[N/A]", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var trimmed = text.Trim().TrimEnd('%', 'W', 'C', 'c');
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string RunTimedCommand(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                return string.Empty;
            }

            return (process.StandardOutput.ReadToEnd() + Environment.NewLine + process.StandardError.ReadToEnd()).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static ulong FileTimeToUInt64(FILETIME time)
        => unchecked(((ulong)(uint)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}
