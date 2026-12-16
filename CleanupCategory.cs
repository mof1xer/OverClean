namespace SysCenter.Models;

public class CleanupCategory
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Path { get; set; } = "";

    internal List<string> ScanPaths { get; set; } = new();
    internal IReadOnlyList<string> FilePatterns { get; set; }
    internal bool Recurse { get; set; } = true;

    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public bool IsRecycleBin { get; set; }

    public string SizeText => IsRecycleBin ? "н/д" : SizeFormat.Format(SizeBytes);
    public string CountText => FileCount > 0 ? $"{FileCount} файлов" : "";
}