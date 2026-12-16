using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MoliRec;

public static class ThemeService
{
    public static bool IsDark { get; private set; }

    public static bool IsSystemDark()
    {
        try
        {
            var v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            if (v is int i) return i == 0;
        }
        catch { }
        return false;
    }

    public static void Apply(string theme)
    {
        bool dark = theme switch
        {
            "dark" => true,
            "light" => false,
            _ => IsSystemDark(),
        };
        IsDark = dark;
        var r = Application.Current.Resources;

        void Set(string key, Color c) => r[key] = new SolidColorBrush(c);
        Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;

        if (!dark)
        {
            Set("BgBrush", C("#F4F3EF"));
            Set("CardBrush", C("#FFFFFF"));
            Set("TextBrush", C("#1C2321"));
            Set("SubTextBrush", C("#5F6764"));
            Set("BorderBrush", C("#DDDAD2"));
            Set("AccentBrush", C("#0E6B5C"));
            Set("AccentHoverBrush", C("#0B574B"));
            Set("InputBrush", C("#FFFFFF"));
            Set("HoverBrush", C("#ECE9E2"));
            Set("DangerBrush", C("#C2402F"));
            Set("OnAccentBrush", C("#FFFFFF"));
            Set("SoftBrush", C("#ECF3F0"));
            Set("ChipBrush", C("#E9E6DE"));
        }
        else
        {
            Set("BgBrush", C("#141819"));
            Set("CardBrush", C("#1E2425"));
            Set("TextBrush", C("#ECEFEE"));
            Set("SubTextBrush", C("#A2ADAA"));
            Set("BorderBrush", C("#333C3B"));
            Set("AccentBrush", C("#2FA58F"));
            Set("AccentHoverBrush", C("#3AB8A1"));
            Set("InputBrush", C("#181D1E"));
            Set("HoverBrush", C("#2A3132"));
            Set("DangerBrush", C("#E05A4E"));
            Set("OnAccentBrush", C("#FFFFFF"));
            Set("SoftBrush", C("#1F2C2A"));
            Set("ChipBrush", C("#2A3132"));
        }
    }

    public static Color AccentColor => IsDark ? Color.FromRgb(0x2F, 0xA5, 0x8F) : Color.FromRgb(0x0E, 0x6B, 0x5C);
    public static Color TextColor => IsDark ? Color.FromRgb(0xEC, 0xEF, 0xEE) : Color.FromRgb(0x1C, 0x23, 0x21);
    public static Color SubTextColor => IsDark ? Color.FromRgb(0xA2, 0xAD, 0xAA) : Color.FromRgb(0x5F, 0x67, 0x64);
}
