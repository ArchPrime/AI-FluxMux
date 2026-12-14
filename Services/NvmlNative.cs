using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// P/Invoke bindings for the NVIDIA Management Library (NVML, nvml.dll). NVML is a direct
/// driver-API call — no subprocess spawn, no command-line parsing, and it shares the same
/// in-process driver handle model as the inference engine instead of serialising behind an
/// nvidia-smi.exe process each sample. It is the replacement for the nvidia-smi subprocess
/// in HostTelemetrySampler.SampleGpu.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class NvmlNative
{
    private const string DllName = "nvml.dll";

    // NVML returns these for attributes a device does not report (older drivers, or a GPU
    // without the sensor). Callers treat them as "no data".
    public const ulong NotSupported = unchecked((ulong)-1);   // NVML_ERROR_NOT_SUPPORTED
    public const int DeviceNotInitialized = 11;               // NVML_ERROR_NOT_INITIALIZED-ish; 9 is NOT_INITIALIZED per header, but callers just fall back.
    public const int Success = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlDevice
    {
        // Opaque handle. NVML device handles are pointers (void*), so this must be an
        // IntPtr-sized field, not a ulong — a wrong width corrupts the stack on 32-bit.
        private readonly IntPtr _handle;
    }

    // NOTE: nvmlInit_v2 and nvmlShutdown are C macros/inline wrappers in nvml.h, NOT
    // exported symbols. nvml.dll only exports nvmlInit and nvmlShutdown. Using
    // EntryPoint = "nvmlInit_v2" throws EntryPointNotFoundException, which escapes the
    // caller's DllNotFoundException catch and kills the telemetry sampler.
    [DllImport(DllName, EntryPoint = "nvmlInit")]
    public static extern int nvmlInit();

    [DllImport(DllName, EntryPoint = "nvmlShutdown")]
    public static extern int nvmlShutdown();

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetCount(out int deviceCount);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetHandleByIndex(int index, out NvmlDevice device);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetName(NvmlDevice device, [Out] System.Text.StringBuilder name, int length);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetMemoryInfo(NvmlDevice device, out NvmlMemory memory);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetUtilizationRates(NvmlDevice device, out NvmlUtilization utilization);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetTemperature(NvmlDevice device, int sensorType, out uint temperature);

    [DllImport(DllName)]
    public static extern int nvmlDeviceGetPowerUsage(NvmlDevice device, out uint milliwatts);

    public const int TemperatureGpuCore = 0; // NVML_TEMPERATURE_GPU

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }
}