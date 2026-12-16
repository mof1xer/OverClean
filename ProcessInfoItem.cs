namespace SysCenter.Models;

public class ProcessInfoItem
{
    public string ProcessName { get; set; } = "";
    public int Pid { get; set; }
    public double CpuPercent { get; set; }
    public double RamMb { get; set; }
    public bool CanKill { get; set; }

    public string CpuText => $"{CpuPercent:F1}%";
    public string RamText => $"{RamMb:F1} МБ";
}