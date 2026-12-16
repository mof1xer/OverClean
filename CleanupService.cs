using System.IO;
using System.IO.Enumeration;
using SysCenter.Models;

namespace SysCenter.Services;

public class CleanupResult
{
    public long FreedBytes { get; set; }
    public int Deleted { get; set; }
    public int Skipped { get; set; }
}

public class CleanupService
{
    private static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysCenter");

    private static string LogPath => Path.Combine(BaseDir, "cleanup.log");

    public List<CleanupCategory> Scan(CancellationToken ct = default)
    {
        var cats = new List<CleanupCategory>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        AddCategory(cats, seenPaths,
            "Temp пользователя",
            "Временные файлы текущего пользователя (%TEMP%)",
            new[] { Path.GetTempPath() });

        AddCategory(cats, seenPaths,
            "Windows Temp",
            "Системные временные файлы Windows",
            new[] { Path.Combine(windowsDir, "Temp") });

        AddCategory(cats, seenPaths,
            "Кэш обновлений Windows",
            "Загруженные пакеты обновлений (SoftwareDistribution\\Download)",
            new[] { Path.Combine(windowsDir, "SoftwareDistribution", "Download") });

        AddCategory(cats, seenPaths,
            "Prefetch",
            "Файлы предзагрузки Windows",
            new[] { Path.Combine(windowsDir, "Prefetch") });

        var explorerDir = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
        AddCategory(cats, seenPaths,
            "Эскизы и значки",
            "Кэш миниатюр и значков проводника (thumbcache_*.db, iconcache_*.db)",
            new[] { explorerDir },
            new[] { "thumbcache_*.db", "iconcache_*.db" },
            recurse: false);

        AddCategory(cats, seenPaths,
            "Кэш шейдеров",
            "Кэш шейдеров DirectX, NVIDIA и AMD",
            new[]
            {
                Path.Combine(localAppData, "D3DSCache"),
                Path.Combine(localAppData, "NVIDIA", "DXCache"),
                Path.Combine(localAppData, "NVIDIA", "GLCache"),
                Path.Combine(localAppData, "AMD", "DxCache")
            });

        AddCategory(cats, seenPaths,
            "Дампы и отчёты об ошибках",
            "Аварийные дампы памяти и отчёты Windows Error Reporting",
            new[]
            {
                Path.Combine(localAppData, "CrashDumps"),
                Path.Combine(windowsDir, "Minidump"),
                Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"),
                Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive")
            });

        AddCategory(cats, seenPaths,
            "INetCache",
            "Кэш Internet / WinINet",
            new[] { Path.Combine(localAppData, "Microsoft", "Windows", "INetCache") });

        AddChromiumBrowserCaches(cats, seenPaths, "Edge",
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"));

        AddChromiumBrowserCaches(cats, seenPaths, "Chrome",
            Path.Combine(localAppData, "Google", "Chrome", "User Data"));

        AddFirefoxCache(cats, seenPaths,
            Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles"));

        cats.Add(new CleanupCategory
        {
            Name = "Корзина",
            Description = "Очистка корзины Windows",
            Path = "—",
            IsRecycleBin = true,
            SizeBytes = -1,
            FileCount = 0
        });

        foreach (var cat in cats)
        {
            if (ct.IsCancellationRequested) break;
            if (cat.IsRecycleBin) continue;

            long size = 0;
            int count = 0;
            ScanCategory(cat, ref size, ref count, ct);
            cat.SizeBytes = size;
            cat.FileCount = count;
        }

        return cats;
    }

    private static void AddCategory(
        List<CleanupCategory> cats,
        HashSet<string> seenPaths,
        string name,
        string description,
        IEnumerable<string> paths,
        IReadOnlyList<string> filePatterns = null,
        bool recurse = true)
    {
        var validPaths = new List<string>();

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string normalized;
            try
            {
                normalized = Path.GetFullPath(raw)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (!Directory.Exists(normalized)) continue;
            if (!seenPaths.Add(normalized)) continue;
            validPaths.Add(normalized);
        }

        if (validPaths.Count == 0) return;

        string shortPath = BuildShortPath(validPaths);

        cats.Add(new CleanupCategory
        {
            Name = name,
            Description = description,
            Path = shortPath,
            ScanPaths = validPaths,
            FilePatterns = filePatterns,
            Recurse = recurse
        });
    }

    private static string BuildShortPath(List<string> paths)
    {
        if (paths.Count == 1)
            return paths[0];

        if (paths.Count <= 3)
            return string.Join(" | ", paths);

        return $"{paths[0]} | ещё {paths.Count - 1} папок";
    }

    private static void AddChromiumBrowserCaches(
        List<CleanupCategory> cats,
        HashSet<string> seenPaths,
        string browserName,
        string userDataDir)
    {
        if (!Directory.Exists(userDataDir)) return;

        var cachePaths = new List<string>();
        try
        {
            foreach (var profile in Directory.EnumerateDirectories(userDataDir))
            {
                var pName = Path.GetFileName(profile);
                if (pName.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
                    pName.StartsWith("Guest", StringComparison.OrdinalIgnoreCase) ||
                    pName.StartsWith("Crash", StringComparison.OrdinalIgnoreCase) ||
                    pName.Equals("ShaderCache", StringComparison.OrdinalIgnoreCase) ||
                    pName.Equals("GrShaderCache", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache", "ShaderCache" })
                {
                    var d = Path.Combine(profile, sub);
                    if (Directory.Exists(d))
                        cachePaths.Add(d);
                }
            }
        }
        catch { }

        if (cachePaths.Count == 0) return;

        AddCategory(cats, seenPaths,
            $"{browserName} (кэш)",
            $"Кэш браузера {browserName} (без паролей, куки и истории)",
            cachePaths);
    }

    private static void AddFirefoxCache(
        List<CleanupCategory> cats,
        HashSet<string> seenPaths,
        string profilesDir)
    {
        if (!Directory.Exists(profilesDir)) return;

        var cachePaths = new List<string>();
        try
        {
            foreach (var profile in Directory.EnumerateDirectories(profilesDir))
            {
                var cache2 = Path.Combine(profile, "cache2");
                if (Directory.Exists(cache2))
                    cachePaths.Add(cache2);
            }
        }
        catch { }

        if (cachePaths.Count == 0) return;

        AddCategory(cats, seenPaths,
            "Firefox (кэш)",
            "Кэш браузера Firefox (без профилей, паролей и истории)",
            cachePaths);
    }

    private static bool MatchesAny(string fileName, IReadOnlyList<string> patterns)
    {
        if (patterns == null || patterns.Count == 0) return true;

        for (int i = 0; i < patterns.Count; i++)
        {
            if (FileSystemName.MatchesSimpleExpression(patterns[i], fileName, ignoreCase: true))
                return true;
        }

        return false;
    }

    private static void ScanCategory(CleanupCategory cat, ref long size, ref int count, CancellationToken ct)
    {
        foreach (var root in cat.ScanPaths)
        {
            if (ct.IsCancellationRequested) break;
            if (!Directory.Exists(root)) continue;

            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = cat.Recurse,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MatchType = MatchType.Simple,
                ReturnSpecialDirectories = false
            };

            try
            {
                var di = new DirectoryInfo(root);
                foreach (var fi in di.EnumerateFiles("*", opts))
                {
                    if (ct.IsCancellationRequested) break;

                    try
                    {
                        if (cat.FilePatterns != null && !MatchesAny(fi.Name, cat.FilePatterns))
                            continue;

                        size += fi.Length;
                        count++;
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    public CleanupResult Clean(
        IEnumerable<CleanupCategory> categories,
        IntPtr hwnd,
        CancellationToken ct = default)
    {
        long freed = 0;
        int deleted = 0, skipped = 0;
        var log = new List<string>();

        foreach (var cat in categories)
        {
            if (ct.IsCancellationRequested) break;

            var res = CleanSingle(cat, hwnd, ct);
            freed += res.FreedBytes;
            deleted += res.Deleted;
            skipped += res.Skipped;

            log.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {cat.Name} | freed={res.FreedBytes} | deleted={res.Deleted} | skipped={res.Skipped}");
        }

        WriteLog(log);
        return new CleanupResult { FreedBytes = freed, Deleted = deleted, Skipped = skipped };
    }

    public CleanupResult CleanCategory(
        CleanupCategory category,
        IntPtr hwnd,
        CancellationToken ct = default)
    {
        var res = CleanSingle(category, hwnd, ct);
        WriteLog(new[]
        {
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {category.Name} | freed={res.FreedBytes} | deleted={res.Deleted} | skipped={res.Skipped}"
        });

        return res;
    }

    private static CleanupResult CleanSingle(CleanupCategory cat, IntPtr hwnd, CancellationToken ct)
    {
        long freed = 0;
        int deleted = 0, skipped = 0;

        if (cat.IsRecycleBin)
        {
            try
            {
                uint res = NativeMethods.SHEmptyRecycleBin(hwnd, null, 0x7);
                if (res != 0) skipped++;
            }
            catch { skipped++; }
        }
        else
        {
            foreach (var root in cat.ScanPaths)
            {
                if (ct.IsCancellationRequested) break;
                if (!Directory.Exists(root)) continue;

                var opts = new EnumerationOptions
                {
                    RecurseSubdirectories = cat.Recurse,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    MatchType = MatchType.Simple,
                    ReturnSpecialDirectories = false
                };

                try
                {
                    var di = new DirectoryInfo(root);
                    foreach (var fi in di.EnumerateFiles("*", opts))
                    {
                        if (ct.IsCancellationRequested) break;

                        try
                        {
                            if (cat.FilePatterns != null && !MatchesAny(fi.Name, cat.FilePatterns))
                                continue;

                            long len = fi.Length;
                            string full = fi.FullName;

                            File.SetAttributes(full, FileAttributes.Normal);
                            File.Delete(full);

                            freed += len;
                            deleted++;
                        }
                        catch
                        {
                            skipped++;
                        }
                    }
                }
                catch { }
            }
        }

        return new CleanupResult { FreedBytes = freed, Deleted = deleted, Skipped = skipped };
    }

    private static void WriteLog(IEnumerable<string> lines)
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            File.AppendAllLines(LogPath, lines);
        }
        catch { }
    }
}