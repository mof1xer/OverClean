namespace SysCenter.Models;

public class StartupItem
{
    public string Name { get; set; }
    public string Command { get; set; }
    public string Source { get; set; }
    // HKCU, HKLM, Startup, DisabledHKCU, DisabledStartup
    public string Kind { get; set; }
    public bool IsEnabled { get; set; }
    public bool CanToggle { get; set; }

    public string StatusText =>
        Kind == "HKLM" ? "только чтение" : (IsEnabled ? "включён" : "отключён");

    public string ActionText => IsEnabled ? "Отключить" : "Включить";
}