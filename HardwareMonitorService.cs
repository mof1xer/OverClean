using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace SysCenter.Services;

public class OverlayMetrics
{
    public double? CpuTempC { get; set; }
    public double CpuLoadPercent { get; set; }
    public string CpuTempSource { get; set; } = "";

    public double? GpuTempC { get; set; }
    public double? GpuLoadPercent { get; set; }
    public string GpuTempSource { get; set; } = "";
}

public static class CpuLoadSampler
{
    private static readonly object LockObj = new();
    private static ulong _prevIdle, _prevKernel, _prevUser;
    private static bool _hasPrev;
    private static double _lastPercent;
    private static long _lastSampleTicks;

    private static readonly long MinIntervalTicks = Stopwatch.Frequency / 4;

    public static double GetCpuLoad()
    {
        lock (LockObj)
        {
            try
            {
                long now = Stopwatch.GetTimestamp();

                if (_hasPrev && now - _lastSampleTicks < MinIntervalTicks)
                    return _lastPercent;

                if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
                    return _lastPercent;

                ulong i = NativeMethods.ToUlong(idle);
                ulong k = NativeMethods.ToUlong(kernel);
                ulong u = NativeMethods.ToUlong(user);

                if (!_hasPrev)
                {
                    _prevIdle = i;
                    _prevKernel = k;
                    _prevUser = u;
                    _hasPrev = true;
                    _lastSampleTicks = now;
                    return 0;
                }

                if (i < _prevIdle || k < _prevKernel || u < _prevUser)
                {
                    _prevIdle = i;
                    _prevKernel = k;
                    _prevUser = u;
                    _lastSampleTicks = now;
                    return _lastPercent;
                }

                double dIdle = (double)(i - _prevIdle);
                double dKernel = (double)(k - _prevKernel);
                double dUser = (double)(u - _prevUser);
                double total = dKernel + dUser;
                double busy = total - dIdle;

                _prevIdle = i;
                _prevKernel = k;
                _prevUser = u;
                _lastSampleTicks = now;

                if (total <= 0 || busy < 0) busy = 0;
                if (busy > total) busy = total;

                double raw = total > 0 ? busy * 100.0 / total : 0;
                if (double.IsNaN(raw) || double.IsInfinity(raw)) raw = 0;
                raw = Math.Clamp(raw, 0, 100);

                _lastPercent = _lastPercent * 0.6 + raw * 0.4;
                return Math.Clamp(_lastPercent, 0, 100);
            }
            catch
            {
                return _lastPercent;
            }
        }
    }
}

public class HardwareMonitorService : IDisposable
{
    private readonly object _lock = new();
    private Computer _computer;
    private bool _initialized;
    private bool _initFailed;
    private IHardware _cpuHardware;
    private IHardware _gpuHardware;

    private int _sampleCount;
    private double _lastGpuLoad;
    private bool _hasGpuLoad;

    private IntPtr _nvmlLib = IntPtr.Zero;
    private bool _nvmlInitTried;
    private bool _nvmlAvailable;
    private IntPtr _nvmlDevice = IntPtr.Zero;
    private NvmlInitDelegate _nvmlInit;
    private NvmlShutdownDelegate _nvmlShutdown;
    private NvmlDeviceGetCountDelegate _nvmlGetCount;
    private NvmlDeviceGetHandleByIndexDelegate _nvmlGetHandle;
    private NvmlDeviceGetTemperatureDelegate _nvmlGetTemp;
    private NvmlDeviceGetUtilizationRatesDelegate _nvmlGetUtil;

    public bool Initialize()
    {
        lock (_lock)
        {
            if (_initialized) return true;
            if (_initFailed) return false;

            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMotherboardEnabled = false,
                    IsControllerEnabled = false,
                    IsMemoryEnabled = false,
                    IsNetworkEnabled = false,
                    IsStorageEnabled = false
                };

                _computer.Open();
                Thread.Sleep(150);

                foreach (var hw in _computer.Hardware)
                {
                    try
                    {
                        hw.Update();

                        if (hw.HardwareType == HardwareType.Cpu && _cpuHardware == null)
                            _cpuHardware = hw;
                        else if ((hw.HardwareType == HardwareType.GpuNvidia ||
                                  hw.HardwareType == HardwareType.GpuAmd ||
                                  hw.HardwareType == HardwareType.GpuIntel) &&
                                 _gpuHardware == null)
                            _gpuHardware = hw;
                    }
                    catch { }
                }

                _initialized = true;
                return true;
            }
            catch
            {
                _initFailed = true;
                try { _computer?.Close(); } catch { }
                _computer = null;
                return false;
            }
        }
    }

    public OverlayMetrics Sample()
    {
        _sampleCount++;

        var result = new OverlayMetrics
        {
            CpuLoadPercent = CpuLoadSampler.GetCpuLoad()
        };

        if (!_initialized && !Initialize())
        {
            EnsureNvml();
            var (nvTemp, nvLoad) = ReadNvmlStats();
            if (nvTemp.HasValue)
            {
                result.GpuTempC = nvTemp;
                result.GpuTempSource = "NVML";
            }
            if (nvLoad.HasValue)
                result.GpuLoadPercent = SmoothGpuLoad(nvLoad.Value);

            return result;
        }

        double? cpuTemp = null;
        double? gpuTemp = null;
        double? gpuLoadLhm = null;

        lock (_lock)
        {
            if (_computer != null)
            {
                if (_cpuHardware != null)
                {
                    try
                    {
                        _cpuHardware.Update();
                        foreach (var sub in _cpuHardware.SubHardware)
                        {
                            try { sub.Update(); } catch { }
                        }
                        cpuTemp = ExtractMaxCpuTemp(_cpuHardware);
                    }
                    catch { }
                }

                if (_gpuHardware != null)
                {
                    try
                    {
                        _gpuHardware.Update();
                        gpuTemp = ExtractMaxTemp(_gpuHardware);
                        gpuLoadLhm = ExtractGpuLoadStrict(_gpuHardware);
                    }
                    catch { }
                }
            }
        }

        if (gpuTemp.HasValue)
        {
            result.GpuTempC = gpuTemp;
            result.GpuTempSource = "LibreHardwareMonitor";
        }
        else
        {
            EnsureNvml();
            var (nvTemp, _) = ReadNvmlStats();
            if (nvTemp.HasValue)
            {
                result.GpuTempC = nvTemp;
                result.GpuTempSource = "NVML";
            }
        }

        double? rawGpuLoad = TryGetWmiGpuLoad();

        if (!rawGpuLoad.HasValue && gpuLoadLhm.HasValue)
            rawGpuLoad = gpuLoadLhm;

        if (!rawGpuLoad.HasValue)
        {
            EnsureNvml();
            var (_, nvLoad) = ReadNvmlStats();
            if (nvLoad.HasValue)
                rawGpuLoad = nvLoad;
        }

        if (rawGpuLoad.HasValue)
        {
            double rl = rawGpuLoad.Value;
            if (double.IsNaN(rl) || double.IsInfinity(rl)) rl = 0;
            rl = Math.Clamp(rl, 0, 100);

            if (rl >= 99.5 && result.GpuTempC.HasValue && result.GpuTempC.Value < 45 && _sampleCount <= 5)
                rl = 0;

            result.GpuLoadPercent = SmoothGpuLoad(rl);
        }

        if (cpuTemp.HasValue)
        {
            result.CpuTempC = cpuTemp;
            result.CpuTempSource = "LibreHardwareMonitor";
        }

        return result;
    }

    private double SmoothGpuLoad(double raw)
    {
        if (!_hasGpuLoad)
        {
            _hasGpuLoad = true;
            _lastGpuLoad = raw;
            return raw;
        }

        _lastGpuLoad = _lastGpuLoad * 0.65 + raw * 0.35;
        return Math.Clamp(_lastGpuLoad, 0, 100);
    }

    private static double? ExtractMaxCpuTemp(IHardware hardware)
    {
        double? max = null;

        try
        {
            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.SensorType != SensorType.Temperature || !sensor.Value.HasValue)
                    continue;

                double v = sensor.Value.Value;
                if (v < 5 || v > 125) continue;

                if (max == null || v > max) max = v;
            }

            foreach (var sub in hardware.SubHardware)
            {
                var subMax = ExtractMaxCpuTemp(sub);
                if (subMax.HasValue && (max == null || subMax > max))
                    max = subMax;
            }
        }
        catch { }

        return max;
    }

    private static double? ExtractMaxTemp(IHardware hardware)
    {
        double? max = null;

        try
        {
            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.SensorType != SensorType.Temperature || !sensor.Value.HasValue)
                    continue;

                double v = sensor.Value.Value;
                if (v < 5 || v > 125) continue;

                if (max == null || v > max) max = v;
            }

            foreach (var sub in hardware.SubHardware)
            {
                var subMax = ExtractMaxTemp(sub);
                if (subMax.HasValue && (max == null || subMax > max))
                    max = subMax;
            }
        }
        catch { }

        return max;
    }

    private static double? ExtractGpuLoadStrict(IHardware gpu)
    {
        double? best = null;

        try
        {
            foreach (var sensor in gpu.Sensors)
            {
                if (sensor.SensorType != SensorType.Load || !sensor.Value.HasValue)
                    continue;

                var name = (sensor.Name ?? "").ToLowerInvariant();

                if (name.Contains("memory") ||
                    name.Contains("bus") ||
                    name.Contains("video") ||
                    name.Contains("copy") ||
                    name.Contains("encoder") ||
                    name.Contains("decoder") ||
                    name.Contains("compute") ||
                    name.Contains("shader") ||
                    name.Contains("bandwidth") ||
                    name.Contains("pcie") ||
                    name.Contains("d3d 12") ||
                    name.Contains("d3d12"))
                    continue;

                bool isCore =
                    name.Contains("d3d 3d") ||
                    name.Contains("gpu core") ||
                    name.Contains("d3d11") ||
                    name.Contains("d3d 11");

                if (!isCore) continue;

                double v = sensor.Value.Value;
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;

                v = Math.Clamp(v, 0, 100);

                if (best == null || v > best)
                    best = v;
            }
        }
        catch { }

        return best;
    }

    private static double? TryGetWmiGpuLoad()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");

            double sum = 0;
            bool found = false;

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    var nameObj = obj["Name"];
                    var utilObj = obj["UtilizationPercentage"];
                    if (nameObj == null || utilObj == null) continue;

                    var name = nameObj.ToString();
                    if (name == null ||
                        name.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    double val = Convert.ToDouble(utilObj);
                    if (double.IsNaN(val) || double.IsInfinity(val) || val <= 0)
                        continue;

                    sum += val;
                    found = true;
                }
                catch { }
            }

            if (!found) return null;

            return Math.Clamp(sum, 0, 100);
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCountDelegate(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, int sensorType, out uint temp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization utilization);

    private void EnsureNvml()
    {
        if (_nvmlInitTried) return;
        _nvmlInitTried = true;

        try
        {
            if (!NativeLibrary.TryLoad("nvml.dll", out _nvmlLib))
                return;

            var initPtr = NativeLibrary.GetExport(_nvmlLib, "nvmlInit_v2");
            var shutdownPtr = NativeLibrary.GetExport(_nvmlLib, "nvmlShutdown");
            var countPtr = NativeLibrary.GetExport(_nvmlLib, "nvmlDeviceGetCount_v2");
            var handlePtr = NativeLibrary.GetExport(_nvmlLib, "nvmlDeviceGetHandleByIndex_v2");
            var tempPtr = NativeLibrary.GetExport(_nvmlLib, "nvmlDeviceGetTemperature");

            _nvmlInit = Marshal.GetDelegateForFunctionPointer<NvmlInitDelegate>(initPtr);
            _nvmlShutdown = Marshal.GetDelegateForFunctionPointer<NvmlShutdownDelegate>(shutdownPtr);
            _nvmlGetCount = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetCountDelegate>(countPtr);
            _nvmlGetHandle = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetHandleByIndexDelegate>(handlePtr);
            _nvmlGetTemp = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetTemperatureDelegate>(tempPtr);

            try
            {
                var utilPtr = NativeLibrary.GetExport(_nvmlLib, "nvmlDeviceGetUtilizationRates");
                _nvmlGetUtil = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetUtilizationRatesDelegate>(utilPtr);
            }
            catch
            {
                _nvmlGetUtil = null;
            }

            if (_nvmlInit() != 0)
                return;

            if (_nvmlGetCount(out uint count) != 0 || count == 0)
                return;

            for (uint idx = 0; idx < count; idx++)
            {
                if (_nvmlGetHandle(idx, out IntPtr dev) == 0 && dev != IntPtr.Zero)
                {
                    _nvmlDevice = dev;
                    _nvmlAvailable = true;
                    break;
                }
            }
        }
        catch
        {
            _nvmlAvailable = false;
        }
    }

    private (double? temp, double? load) ReadNvmlStats()
    {
        if (!_nvmlAvailable || _nvmlDevice == IntPtr.Zero)
            return (null, null);

        double? temp = null;
        double? load = null;

        try
        {
            if (_nvmlGetTemp != null &&
                _nvmlGetTemp(_nvmlDevice, 0, out uint t) == 0 &&
                t >= 5 && t <= 125)
            {
                temp = t;
            }

            if (_nvmlGetUtil != null &&
                _nvmlGetUtil(_nvmlDevice, out var util) == 0)
            {
                double g = util.Gpu;
                if (!double.IsNaN(g) && !double.IsInfinity(g))
                    load = Math.Clamp(g, 0, 100);
            }
        }
        catch { }

        return (temp, load);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
            _cpuHardware = null;
            _gpuHardware = null;
            _initialized = false;
        }

        try
        {
            if (_nvmlAvailable)
            {
                _nvmlShutdown?.Invoke();
                _nvmlAvailable = false;
            }
        }
        catch { }

        if (_nvmlLib != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_nvmlLib); } catch { }
            _nvmlLib = IntPtr.Zero;
        }

        _nvmlDevice = IntPtr.Zero;
    }
}