namespace SysCenter.Models;

public class HardwareInfo
{
    public string CpuName { get; set; } = "Неизвестно";
    public int CpuThreads { get; set; }
    public double? CpuTempC { get; set; }
    public string CpuTempSource { get; set; } = "";

    public string GpuName { get; set; } = "Неизвестно";
    public double? GpuTempC { get; set; }
    public string GpuTempSource { get; set; } = "";

    public string Motherboard { get; set; } = "Неизвестно";

    public string OsName { get; set; } = "Неизвестно";
    public string OsVersion { get; set; } = "";

    public double RamTotalGb { get; set; }
}