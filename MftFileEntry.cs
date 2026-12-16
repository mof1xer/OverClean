namespace SysCenter.Models;

public class MftFileEntry
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string ParentPath { get; set; } = "";
    public long SizeBytes { get; set; }

    public string SizeText => SizeFormat.Format(SizeBytes);

    public string InitialLetter =>
        string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim().Substring(0, 1).ToUpper();

    public string DirectoryDisplay => ParentPath ?? "";
}