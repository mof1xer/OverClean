using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SysCenter.Models;

namespace SysCenter.Services;

public class HardwareInfoService
{
    private readonly HardwareMonitorService _hardwareMonitor;

    public HardwareInfoService(HardwareMonitorService hardwareMonitor)
    {
        _hardwareMonitor = hardwareMonitor ?? throw new ArgumentNullException(nameof(hardwareMonitor));
    }

    public Task<HardwareInfo> LoadAsync() => Task.Run(() => Load());

    private HardwareInfo Load()
    {
        var info = new HardwareInfo();

        try
        {
            using var cpuKey = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var cpuName = cpuKey?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(cpuName))
                info.CpuName = cpuName.Trim();
        }
        catch { }

        info.CpuThreads = Environment.ProcessorCount;

        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");

            if (displayClass != null)
            {
                foreach (var subName in displayClass.GetSubKeyNames())
                {
                    if (string.IsNullOrEmpty(subName) || !char.IsDigit(subName[0]))
                        continue;

                    try
                    {
                        using var sub = displayClass.OpenSubKey(subName);
                        var desc = sub?.GetValue("DriverDesc") as string;
                        if (!string.IsNullOrWhiteSpace(desc))
                        {
                            info.GpuName = desc.Trim();
                            break;
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        try
        {
            using var biosKey = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\BIOS");

            if (biosKey != null)
            {
                var manuf = biosKey.GetValue("BaseBoardManufacturer") as string ?? "";
                var product = biosKey.GetValue("BaseBoardProduct") as string ?? "";
                var combined = $"{manuf.Trim()} {product.Trim()}".Trim();
                if (!string.IsNullOrWhiteSpace(combined))
                    info.Motherboard = combined;
            }
        }
        catch { }

        try
        {
            using var osKey = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            if (osKey != null)
            {
                var productName = osKey.GetValue("ProductName") as string ?? "Windows";
                var displayVersion = osKey.GetValue("DisplayVersion") as string ?? "";
                var build = osKey.GetValue("CurrentBuild") as string ?? "";
                var ubr = osKey.GetValue("UBR")?.ToString() ?? "";

                if (int.TryParse(build, out int buildNum) &&
                    buildNum >= 22000 &&
                    productName.IndexOf("Windows 10", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    productName = "Windows 11";
                }

                info.OsName = productName.Trim();
                info.OsVersion = string.IsNullOrEmpty(ubr)
                    ? $"{displayVersion} (build {build})"
                    : $"{displayVersion} (build {build}.{ubr})";
                info.OsVersion = info.OsVersion.Trim();
            }
        }
        catch { }

        try
        {
            var mem = new NativeMethods.MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
            };

            if (NativeMethods.GlobalMemoryStatusEx(ref mem))
                info.RamTotalGb = mem.ullTotalPhys / 1024.0 / 1024 / 1024;
        }
        catch { }

        ResolveTemperatures(info);
        return info;
    }

    private void ResolveTemperatures(HardwareInfo info)
    {
        try
        {
            var sample = _hardwareMonitor.Sample();

            if (sample.CpuTempC.HasValue)
            {
                info.CpuTempC = sample.CpuTempC;
                info.CpuTempSource = string.IsNullOrWhiteSpace(sample.CpuTempSource)
                    ? "LibreHardwareMonitor"
                    : sample.CpuTempSource;
            }

            if (sample.GpuTempC.HasValue)
            {
                info.GpuTempC = sample.GpuTempC;
                info.GpuTempSource = string.IsNullOrWhiteSpace(sample.GpuTempSource)
                    ? "LibreHardwareMonitor"
                    : sample.GpuTempSource;
            }
        }
        catch { }

        if (!info.CpuTempC.HasValue || !info.GpuTempC.HasValue)
        {
            try
            {
                var (hmCpu, hmGpu) = TryGetHardwareMonitorWmiTemps();
                if (!info.CpuTempC.HasValue && hmCpu.HasValue)
                {
                    info.CpuTempC = hmCpu;
                    info.CpuTempSource = "HardwareMonitor WMI";
                }
                if (!info.GpuTempC.HasValue && hmGpu.HasValue)
                {
                    info.GpuTempC = hmGpu;
                    info.GpuTempSource = "HardwareMonitor WMI";
                }
            }
            catch { }
        }

        if (!info.CpuTempC.HasValue || !info.GpuTempC.HasValue)
        {
            try
            {
                var (wmiCpu, wmiGpu) = TryGetWmiThermalZoneInformation();
                if (!info.CpuTempC.HasValue && wmiCpu.HasValue)
                {
                    info.CpuTempC = wmiCpu;
                    info.CpuTempSource = "WMI ThermalZone";
                }
                if (!info.GpuTempC.HasValue && wmiGpu.HasValue)
                {
                    info.GpuTempC = wmiGpu;
                    info.GpuTempSource = "WMI ThermalZone";
                }
            }
            catch { }
        }

        if (!info.CpuTempC.HasValue || !info.GpuTempC.HasValue)
        {
            try
            {
                var (acpiCpu, acpiGpu) = TryGetMsAcpiTemps();
                if (!info.CpuTempC.HasValue && acpiCpu.HasValue)
                {
                    info.CpuTempC = acpiCpu;
                    info.CpuTempSource = "ACPI WMI";
                }
                if (!info.GpuTempC.HasValue && acpiGpu.HasValue)
                {
                    info.GpuTempC = acpiGpu;
                    info.GpuTempSource = "ACPI WMI";
                }
            }
            catch { }
        }
    }

    private static bool IsValidTemp(double t) => t >= 5 && t <= 125;

    private static (double? cpu, double? gpu) TryGetHardwareMonitorWmiTemps()
    {
        double? cpu = null;
        double? gpu = null;

        foreach (var ns in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    ns, "SELECT Name, Identifier, SensorType, Value FROM Sensor WHERE SensorType='Temperature'");

                foreach (ManagementObject obj in searcher.Get())
                {
                    try
                    {
                        var valObj = obj["Value"];
                        if (valObj == null) continue;

                        double t = Convert.ToDouble(valObj);
                        if (!IsValidTemp(t)) continue;

                        var name = obj["Name"]?.ToString() ?? "";
                        var id = obj["Identifier"]?.ToString() ?? "";
                        var key = (name + " " + id).ToLowerInvariant();

                        if (key.Contains("gpu") || key.Contains("nvidia") ||
                            key.Contains("radeon") || key.Contains("geforce") ||
                            key.Contains("graphics"))
                        {
                            if (gpu == null || t > gpu) gpu = t;
                        }
                        else
                        {
                            if (cpu == null || t > cpu) cpu = t;
                        }
                    }
                    catch { }
                }

                if (cpu.HasValue || gpu.HasValue)
                    break;
            }
            catch { }
        }

        return (cpu, gpu);
    }

    private static (double? cpu, double? gpu) TryGetWmiThermalZoneInformation()
    {
        double? cpu = null;
        double? gpu = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT * FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    double? tempC = null;

                    var highObj = obj["HighPrecisionTemperature"];
                    if (highObj != null)
                    {
                        double raw = Convert.ToDouble(highObj);
                        if (raw > 0)
                        {
                            double t = raw / 10.0 - 273.15;
                            if (IsValidTemp(t)) tempC = t;
                        }
                    }

                    if (!tempC.HasValue)
                    {
                        var tempObj = obj["Temperature"];
                        if (tempObj != null)
                        {
                            double raw = Convert.ToDouble(tempObj);
                            double t = raw - 273.15;
                            if (IsValidTemp(t)) tempC = t;
                        }
                    }

                    if (!tempC.HasValue) continue;

                    var name = (obj["Name"]?.ToString() ?? "").ToLowerInvariant();
                    if (name.Contains("gpu") || name.Contains("video") ||
                        name.Contains("nvidia") || name.Contains("amd") ||
                        name.Contains("radeon"))
                    {
                        if (gpu == null || tempC > gpu) gpu = tempC;
                    }
                    else
                    {
                        if (cpu == null || tempC > cpu) cpu = tempC;
                    }
                }
                catch { }
            }
        }
        catch { }

        return (cpu, gpu);
    }

    private static (double? cpu, double? gpu) TryGetMsAcpiTemps()
    {
        double? cpu = null;
        double? gpu = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI",
                "SELECT * FROM MSAcpi_ThermalZoneTemperature");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    var rawObj = obj["CurrentTemperature"];
                    if (rawObj == null) continue;

                    double tempC = Convert.ToUInt32(rawObj) / 10.0 - 273.15;
                    if (!IsValidTemp(tempC)) continue;

                    var instance = (obj["InstanceName"]?.ToString() ?? "").ToLowerInvariant();

                    if (instance.Contains("gpu") || instance.Contains("video") ||
                        instance.Contains("nvidia") || instance.Contains("amd") ||
                        instance.Contains("radeon"))
                    {
                        if (gpu == null || tempC > gpu) gpu = tempC;
                    }
                    else
                    {
                        if (cpu == null || tempC > cpu) cpu = tempC;
                    }
                }
                catch { }
            }
        }
        catch { }

        return (cpu, gpu);
    }
}