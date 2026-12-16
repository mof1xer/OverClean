namespace SysCenter.Models;

public class FolderSizeItem
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public double PercentOfTotal { get; set; }

    public string SizeText => SizeFormat.Format(SizeBytes);
    public string CountText => $"{FileCount} файлов";
    public string PercentText => $"{PercentOfTotal:F1}%";
}