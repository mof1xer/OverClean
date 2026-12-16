using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using SysCenter.Models;

namespace SysCenter.Services;

public static class SettingsService
{
    private static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysCenter");

    private static string SettingsPath => Path.Combine(BaseDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            var json = File.ReadAllText(SettingsPath);
            var s = JsonSerializer.Deserialize<AppSettings>(json);
            return s ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }

    public static bool TryNormalizeHex(string input, out string normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var s = input.Trim();
        if (!s.StartsWith("#")) s = "#" + s;

        try
        {
            var obj = ColorConverter.ConvertFromString(s);
            if (obj is Color c)
            {
                normalized = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                return true;
            }
        }
        catch { }

        return false;
    }

    public static Color ParseColor(string hex, Color fallback)
    {
        if (!TryNormalizeHex(hex, out var norm)) return fallback;
        try
        {
            var obj = ColorConverter.ConvertFromString(norm);
            if (obj is Color c) return c;
        }
        catch { }
        return fallback;
    }

    public static bool IsDarkBackground(AppSettings s)
    {
        var start = ParseColor(s.BgStart, Color.FromRgb(0x12, 0x14, 0x17));
        var end = ParseColor(s.BgEnd, Color.FromRgb(0x12, 0x14, 0x17));
        var avg = Color.FromRgb(
            (byte)((start.R + end.R) / 2),
            (byte)((start.G + end.G) / 2),
            (byte)((start.B + end.B) / 2));
        return Luminance(avg) < 128;
    }

    public static void Apply(AppSettings s)
    {
        var r = Application.Current.Resources;

        var start = ParseColor(s.BgStart, Color.FromRgb(0x12, 0x14, 0x17));
        var end = ParseColor(s.BgEnd, Color.FromRgb(0x12, 0x14, 0x17));
        var accent = ParseColor(s.Accent, Color.FromRgb(0x4F, 0x8C, 0xFF));
        var card = ParseColor(s.Card, Color.FromRgb(0x1B, 0x1E, 0x24));

        double rad = s.Angle * Math.PI / 180.0;
        double dx = Math.Cos(rad);
        double dy = Math.Sin(rad);

        var bg = new LinearGradientBrush(
            start,
            end,
            new Point(0.5 - dx * 0.5, 0.5 - dy * 0.5),
            new Point(0.5 + dx * 0.5, 0.5 + dy * 0.5));
        bg.Freeze();
        r["BgBrush"] = bg;

        var avg = Color.FromRgb(
            (byte)((start.R + end.R) / 2),
            (byte)((start.G + end.G) / 2),
            (byte)((start.B + end.B) / 2));

        bool darkBg = Luminance(avg) < 128;

        var text = darkBg ? Color.FromRgb(0xE6, 0xE8, 0xEC) : Color.FromRgb(0x1B, 0x1E, 0x24);
        var muted = darkBg ? Color.FromRgb(0x8B, 0x93, 0xA1) : Color.FromRgb(0x5A, 0x64, 0x73);
        var border = darkBg ? Color.FromRgb(0x2A, 0x2F, 0x38) : Color.FromRgb(0xD8, 0xDE, 0xE8);
        var thumb = darkBg ? Color.FromRgb(0x2F, 0x35, 0x40) : Color.FromRgb(0xC3, 0xCA, 0xD6);
        var thumbHover = darkBg ? Color.FromRgb(0x4A, 0x53, 0x63) : Color.FromRgb(0x9A, 0xA4, 0xB5);

        double opacity = Math.Clamp(s.CardOpacity, 0.3, 1.0);
        byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255);

        r["CardBrush"] = Freeze(new SolidColorBrush(Color.FromArgb(alpha, card.R, card.G, card.B)));
        r["CardBorderBrush"] = Freeze(new SolidColorBrush(border));
        r["AccentBrush"] = Freeze(new SolidColorBrush(accent));
        r["AccentSoftBrush"] = Freeze(new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B)));
        r["TextBrush"] = Freeze(new SolidColorBrush(text));
        r["MutedBrush"] = Freeze(new SolidColorBrush(muted));
        r["ScrollThumbBrush"] = Freeze(new SolidColorBrush(thumb));
        r["ScrollThumbHoverBrush"] = Freeze(new SolidColorBrush(thumbHover));
    }

    private static SolidColorBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    private static double Luminance(Color c) =>
        0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
}