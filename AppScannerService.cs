using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SysCenter.Models;

namespace SysCenter.Services;

public class AppScannerService
{
    private static readonly string[] GameKeywords =
    {
        "steam", "epic games", "gog", "origin", "ea app", "ubisoft", "uplay",
        "riot", "battle.net", "blizzard", "rockstar", "minecraft", "roblox",
        "counter-strike", "cs2", "csgo", "dota", "valorant", "league of legends",
        "fortnite", "gta", "grand theft auto", "skyrim", "witcher", "cyberpunk",
        "terraria", "among us", "rust", "pubg", "apex", "warframe", "destiny",
        "halo", "forza", "launcher"
    };

    public async Task<List<InstalledApp>> ScanAsync()
    {
        var raw = await Task.Run(() => ScanRegistryAndIcons());

        foreach (var app in raw)
        {
            if (app.IconHandle != IntPtr.Zero)
            {
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHIcon(
                        app.IconHandle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    source.Freeze();
                    app.Icon = source;
                }
                catch { }
                finally
                {
                    NativeMethods.DestroyIcon(app.IconHandle);
                    app.IconHandle = IntPtr.Zero;
                }
            }
        }

        return raw.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<InstalledApp> ScanRegistryAndIcons()
    {
        var list = new List<InstalledApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ScanHive(Registry.LocalMachine, "HKLM",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", list, seen);
        ScanHive(Registry.LocalMachine, "HKLM",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", list, seen);
        ScanHive(Registry.CurrentUser, "HKCU",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", list, seen);

        return list;
    }

    private static void ScanHive(RegistryKey hive, string hiveName, string path,
        List<InstalledApp> list, HashSet<string> seen)
    {
        try
        {
            using var root = hive.OpenSubKey(path, false);
            if (root == null) return;

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(subName, false);
                    if (k == null) continue;

                    var name = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    if (Convert.ToInt32(k.GetValue("SystemComponent") ?? 0) == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue;

                    var releaseType = k.GetValue("ReleaseType") as string;
                    if (!string.IsNullOrEmpty(releaseType) &&
                        (releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
                         releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (name.StartsWith("Update for", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Security Update", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var version = k.GetValue("DisplayVersion") as string ?? "";
                    var key = name.Trim() + "|" + version;
                    if (!seen.Add(key)) continue;

                    var publisher = k.GetValue("Publisher") as string ?? "";
                    var installLoc = k.GetValue("InstallLocation") as string ?? "";
                    var displayIcon = k.GetValue("DisplayIcon") as string ?? "";
                    var uninstall = k.GetValue("UninstallString") as string ?? "";
                    var quiet = k.GetValue("QuietUninstallString") as string ?? "";

                    int sizeKb = 0;
                    var sizeObj = k.GetValue("EstimatedSize");
                    if (sizeObj != null) int.TryParse(sizeObj.ToString(), out sizeKb);

                    bool isGame = DetectGame(name, publisher, installLoc, uninstall);
                    var hIcon = ExtractAppIcon(displayIcon, installLoc, uninstall);

                    list.Add(new InstalledApp
                    {
                        Name = name.Trim(),
                        Publisher = publisher.Trim(),
                        Version = version.Trim(),
                        InstallLocation = installLoc.Trim(),
                        UninstallString = uninstall.Trim(),
                        QuietUninstallString = quiet.Trim(),
                        RegistryKeyPath = $@"{hiveName}\{path}\{subName}",
                        EstimatedSizeKb = sizeKb,
                        IsGame = isGame,
                        IconHandle = hIcon
                    });
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool DetectGame(string name, string publisher, string installLoc, string uninstall)
    {
        var text = $"{name} {publisher} {installLoc} {uninstall}".ToLowerInvariant();

        if (text.Contains(@"\steamapps\common\") ||
            text.Contains(@"\epic games\") ||
            text.Contains(@"\gog games\"))
            return true;

        foreach (var kw in GameKeywords)
        {
            if (text.Contains(kw)) return true;
        }

        return false;
    }

    private static IntPtr ExtractAppIcon(string displayIcon, string installLoc, string uninstall)
    {
        var path = ParseIconPath(displayIcon, out int index);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            var large = new IntPtr[1];
            if (NativeMethods.ExtractIconEx(path, index, large, null, 1) > 0 &&
                large[0] != IntPtr.Zero)
                return large[0];
        }

        var exe = FindExePath(uninstall) ?? FindExeInFolder(installLoc);
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
        {
            var large = new IntPtr[1];
            if (NativeMethods.ExtractIconEx(exe, 0, large, null, 1) > 0 &&
                large[0] != IntPtr.Zero)
                return large[0];
        }

        var target = (!string.IsNullOrEmpty(installLoc) && Directory.Exists(installLoc))
            ? installLoc
            : exe;

        if (!string.IsNullOrEmpty(target) &&
            (Directory.Exists(target) || File.Exists(target)))
        {
            var shfi = new NativeMethods.SHFILEINFO();
            var res = NativeMethods.SHGetFileInfo(
                target,
                0,
                ref shfi,
                (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
                NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);

            if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                return shfi.hIcon;
        }

        return IntPtr.Zero;
    }

    private static string ParseIconPath(string raw, out int index)
    {
        index = 0;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var p = raw.Trim();
        int comma = p.LastIndexOf(',');
        if (comma > 0)
        {
            var num = p.Substring(comma + 1).Trim();
            if (int.TryParse(num, out int parsed))
            {
                index = parsed;
                p = p.Substring(0, comma).Trim();
            }
        }

        p = p.Trim('"');
        return string.IsNullOrWhiteSpace(p) ? null : p;
    }

    private static string FindExePath(string uninstall)
    {
        if (string.IsNullOrWhiteSpace(uninstall)) return null;

        var s = uninstall.Trim();
        string candidate;

        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            candidate = end > 1 ? s.Substring(1, end - 1) : s.Trim('"');
        }
        else
        {
            int space = s.IndexOf(' ');
            candidate = space > 0 ? s.Substring(0, space) : s;
        }

        return candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
               File.Exists(candidate)
            ? candidate
            : null;
    }

    private static string FindExeInFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

        try
        {
            var exes = Directory.GetFiles(folder, "*.exe", SearchOption.TopDirectoryOnly);
            if (exes.Length == 0) return null;

            var folderName = Path.GetFileName(folder.TrimEnd('\\'));

            return exes.FirstOrDefault(e =>
                       Path.GetFileNameWithoutExtension(e)
                           .Equals(folderName, StringComparison.OrdinalIgnoreCase))
                   ?? exes.FirstOrDefault(e =>
                       !Path.GetFileName(e).StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
                       !Path.GetFileName(e).StartsWith("uninstall", StringComparison.OrdinalIgnoreCase))
                   ?? exes[0];
        }
        catch
        {
            return null;
        }
    }
}