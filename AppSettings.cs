namespace SysCenter.Models;

public class AppSettings
{
    public string PresetName { get; set; } = "Тёмная классика";
    public string BgStart { get; set; } = "#121417";
    public string BgEnd { get; set; } = "#121417";
    public double Angle { get; set; } = 135;
    public string Accent { get; set; } = "#4F8CFF";
    public string Card { get; set; } = "#1B1E24";
    public double CardOpacity { get; set; } = 1.0;

    public bool OverlayEnabled { get; set; } = true;
    public string OverlayCorner { get; set; } = "TopRight";

    public bool AutoStart { get; set; } = false;
    public bool CloseToTray { get; set; } = true;

    public static AppSettings CreatePreset(string name)
    {
        return name switch
        {
            "Синий градиент" => new AppSettings
            {
                PresetName = name, BgStart = "#0B132B", BgEnd = "#1C2541", Angle = 135,
                Accent = "#4F8CFF", Card = "#1B263B", CardOpacity = 0.95
            },
            "Фиолетовый неон" => new AppSettings
            {
                PresetName = name, BgStart = "#120B20", BgEnd = "#2A134A", Angle = 120,
                Accent = "#9D4EDD", Card = "#1F1630", CardOpacity = 0.95
            },
            "Закат" => new AppSettings
            {
                PresetName = name, BgStart = "#1A0B12", BgEnd = "#4A1942", Angle = 145,
                Accent = "#FF7B54", Card = "#26121C", CardOpacity = 0.95
            },
            "Изумруд" => new AppSettings
            {
                PresetName = name, BgStart = "#071A14", BgEnd = "#0F3D2E", Angle = 145,
                Accent = "#2ECC71", Card = "#0E2A22", CardOpacity = 0.95
            },
            "Светлая" => new AppSettings
            {
                PresetName = name, BgStart = "#F4F6F9", BgEnd = "#E8EEF7", Angle = 135,
                Accent = "#3B82F6", Card = "#FFFFFF", CardOpacity = 1.0
            },
            _ => new AppSettings
            {
                PresetName = "Тёмная классика", BgStart = "#121417", BgEnd = "#121417", Angle = 135,
                Accent = "#4F8CFF", Card = "#1B1E24", CardOpacity = 1.0
            }
        };
    }
}