namespace SysCenter.Models;

public class MetricsSnapshot
{
    public double CpuPercent { get; set; }
    public double RamUsedGb { get; set; }
    public double RamTotalGb { get; set; }
    public double RamPercent { get; set; }
    public double DiskFreeGb { get; set; }
    public double DiskTotalGb { get; set; }
    public double NetRecvKbps { get; set; }
    public double NetSendKbps { get; set; }
    public double PingMs { get; set; } = -1;
}