using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;
using SysCenter.Models;

namespace SysCenter.Services;

public class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SelfRunName = "SysCenter";

    private static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysCenter");
    private static string BackupPath => Path.Combine(BaseDir, "startup_backup.json");
    private static string DisabledDir => Path.Combine(BaseDir, "disabled_startup");

    private class DisabledEntry
    {
        public string Name { get; set; }
        public string Command { get; set; }
        public string Source { get; set; }
        public string FileName { get; set; }
        public string DisabledAt { get; set; }
    }

    // ---- Автозапуск самого SysCenter ----

    public bool IsSelfAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(SelfRunName) != null;
        }
        catch { return false; }
    }

    public bool EnableSelfAutoStart()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            key?.SetValue(SelfRunName, $"\"{exe}\" --minimized");
            return true;
        }
        catch { return false; }
    }

    public bool DisableSelfAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            key?.DeleteValue(SelfRunName, false);
            return true;
        }
        catch { return false; }
    }

    // ---- Управление автозагрузкой (пользовательские записи) ----

    public List<StartupItem> GetAll()
    {
        var result = new List<StartupItem>();

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            if (key != null)
            {
                foreach (var name in key.GetValueNames())
                {
                    if (string.Equals(name, SelfRunName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    result.Add(new StartupItem
                    {
                        Name = name,
                        Command = key.GetValue(name)?.ToString() ?? "",
                        Source = @"HKCU\Run",
                        Kind = "HKCU",
                        IsEnabled = true,
                        CanToggle = true
                    });
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RunKey, false);
            if (key != null)
            {
                foreach (var name in key.GetValueNames())
                {
                    result.Add(new StartupItem
                    {
                        Name = name,
                        Command = key.GetValue(name)?.ToString() ?? "",
                        Source = @"HKLM\Run",
                        Kind = "HKLM",
                        IsEnabled = true,
                        CanToggle = false
                    });
                }
            }
        }
        catch { }

        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir))
                {
                    result.Add(new StartupItem
                    {
                        Name = Path.GetFileName(file),
                        Command = file,
                        Source = "Startup",
                        Kind = "Startup",
                        IsEnabled = true,
                        CanToggle = true
                    });
                }
            }
        }
        catch { }

        foreach (var e in ReadBackup())
        {
            result.Add(new StartupItem
            {
                Name = e.Name,
                Command = e.Command,
                Source = e.Source == "HKCU" ? @"HKCU\Run (откл.)" : "Startup (откл.)",
                Kind = e.Source == "HKCU" ? "DisabledHKCU" : "DisabledStartup",
                IsEnabled = false,
                CanToggle = true
            });
        }

        return result.OrderBy(x => x.Source).ThenBy(x => x.Name).ToList();
    }

    public void Disable(StartupItem item)
    {
        if (item.Kind == "HKCU")
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true)
                ?? throw new InvalidOperationException("Нет доступа к HKCU\\Run");
            key.DeleteValue(item.Name, false);

            var list = ReadBackup();
            list.Add(new DisabledEntry
            {
                Name = item.Name,
                Command = item.Command,
                Source = "HKCU",
                DisabledAt = DateTime.Now.ToString("s")
            });
            SaveBackup(list);
        }
        else if (item.Kind == "Startup")
        {
            var src = item.Command;
            if (!File.Exists(src))
                throw new FileNotFoundException("Файл автозагрузки не найден", src);

            Directory.CreateDirectory(DisabledDir);
            var fileName = Path.GetFileName(src);
            var dest = Path.Combine(DisabledDir, fileName);
            if (File.Exists(dest))
            {
                fileName = Path.GetFileNameWithoutExtension(fileName) + "_" +
                           DateTime.Now.ToString("yyyyMMddHHmmss") + Path.GetExtension(fileName);
                dest = Path.Combine(DisabledDir, fileName);
            }

            File.Move(src, dest);

            var list = ReadBackup();
            list.Add(new DisabledEntry
            {
                Name = Path.GetFileName(src),
                Command = src,
                Source = "Startup",
                FileName = fileName,
                DisabledAt = DateTime.Now.ToString("s")
            });
            SaveBackup(list);
        }
    }

    public void Enable(StartupItem item)
    {
        if (item.Kind == "DisabledHKCU")
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true)
                ?? throw new InvalidOperationException("Нет доступа к HKCU\\Run");
            key.SetValue(item.Name, item.Command ?? "");

            var list = ReadBackup();
            list.RemoveAll(e => e.Source == "HKCU" && e.Name == item.Name);
            SaveBackup(list);
        }
        else if (item.Kind == "DisabledStartup")
        {
            var list = ReadBackup();
            var entry = list.FirstOrDefault(e => e.Source == "Startup" && e.Name == item.Name)
                ?? throw new InvalidOperationException("Запись не найдена в резервной копии");

            var src = Path.Combine(DisabledDir, entry.FileName ?? entry.Name);
            if (!File.Exists(src))
                throw new FileNotFoundException("Файл не найден", src);

            var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            Directory.CreateDirectory(startupDir);
            var dest = Path.Combine(startupDir, entry.Name);
            File.Move(src, dest, true);

            list.Remove(entry);
            SaveBackup(list);
        }
    }

    private static List<DisabledEntry> ReadBackup()
    {
        if (!File.Exists(BackupPath)) return new List<DisabledEntry>();
        try
        {
            var json = File.ReadAllText(BackupPath);
            return JsonSerializer.Deserialize<List<DisabledEntry>>(json) ?? new List<DisabledEntry>();
        }
        catch { return new List<DisabledEntry>(); }
    }

    private static void SaveBackup(List<DisabledEntry> list)
    {
        Directory.CreateDirectory(BaseDir);
        File.WriteAllText(BackupPath,
            JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
    }
}