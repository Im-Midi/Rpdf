using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Rpdf.App.Themes;

public static class MatteThemeManager
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyWindowChromeRounding(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int cornerPref = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));

            int darkVal = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, 20, ref darkVal, sizeof(int));
        }
        catch
        {
            // Fallback gracefully on older Windows 10 builds
        }
    }

    public static void ApplyTheme(string themeMode, string paperTint)
    {
        bool dark = string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase);
        var res = Application.Current.Resources;

        if (dark)
        {
            SetBrush(res, "BgWindow", "#1E1E20");
            SetBrush(res, "BgChrome", "#262629");
            SetBrush(res, "BgSubBar", "#232326");
            SetBrush(res, "BgCard", "#2B2B2F");
            SetBrush(res, "BgButton", "#303035");
            SetBrush(res, "BgButtonHover", "#3B3B41");
            SetBrush(res, "BgButtonPressed", "#45454C");
            SetBrush(res, "BgActivePill", "#3A464D");
            SetBrush(res, "BorderMatte", "#37373D");
            SetBrush(res, "TextPrimary", "#E6E3DD");
            SetBrush(res, "TextSecondary", "#9A968E");
            SetBrush(res, "AccentPrimary", "#7C98A6");
            SetBrush(res, "AccentPrimaryText", "#1E1E20");
            SetBrush(res, "AccentWarm", "#C77D60");
            SetBrush(res, "DangerSoft", "#B55D54");
            SetBrush(res, "CanvasBackdrop", "#19191B");
        }
        else
        {
            // 凝脂暖雾 (Matte Warm Soft-Touch Light)
            SetBrush(res, "BgWindow", "#F3F1EC");
            SetBrush(res, "BgChrome", "#EAE6DF");
            SetBrush(res, "BgSubBar", "#EFECE6");
            SetBrush(res, "BgCard", "#F8F6F2");
            SetBrush(res, "BgButton", "#E4DFD7");
            SetBrush(res, "BgButtonHover", "#DBD5CB");
            SetBrush(res, "BgButtonPressed", "#D0C9BE");
            SetBrush(res, "BgActivePill", "#3D4A52");
            SetBrush(res, "BorderMatte", "#DCD7CE");
            SetBrush(res, "TextPrimary", "#2B2A28");
            SetBrush(res, "TextSecondary", "#6E6A63");
            SetBrush(res, "AccentPrimary", "#3D4A52");
            SetBrush(res, "AccentPrimaryText", "#F8F6F2");
            SetBrush(res, "AccentWarm", "#B5674A");
            SetBrush(res, "DangerSoft", "#A85249");
            SetBrush(res, "CanvasBackdrop", "#E9E5DD");
        }

        Color paperColor = GetPaperColor(paperTint);
        res["PaperBgBrush"] = new SolidColorBrush(paperColor);
        res["PaperInkBrush"] = new SolidColorBrush(Color.FromRgb(0x2B, 0x2A, 0x28));
    }

    public static Color GetPaperColor(string paperTint) => paperTint switch
    {
        "Warm" => Color.FromRgb(0xF7, 0xF1, 0xE3),
        "Mint" => Color.FromRgb(0xED, 0xF3, 0xEC),
        _ => Color.FromRgb(0xFA, 0xF9, 0xF5)
    };

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }
}
