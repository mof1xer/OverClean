namespace SysCenter.Models;

public static class SizeFormat
{
    public static string Format(long bytes)
    {
        if (bytes < 1024) return $"{bytes} Б";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} КБ";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} МБ";
        return $"{mb / 1024.0:F2} ГБ";
    }
}