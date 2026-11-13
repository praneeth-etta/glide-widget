using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>Light/dark styling: fixed by config, or following the Windows app setting.</summary>
internal static class Theme
{
    /// <summary>Brush keys set by <see cref="Apply"/>; popups copy these from their panel.</summary>
    public static readonly string[] BrushKeys =
    [
        "PanelBackground", "PanelForeground", "TextSecondary", "TextTertiary", "InputBackground", "InputBorder", "InputSolid",
        "ItemHover", "ItemSelected", "ScrollThumb", "MenuBackground", "MenuBorder", "FocusBorder", "Divider",
        "Sheet", "Accent", "AccentSoft", "OnAccent", "Danger", "DangerSoft", "DangerFill",
        "IslandBackground", "IslandStroke", "IslandChip", "IslandGrip", "IslandTrack", "IslandCard", "IslandCardStroke", "Ok", "OkSoft",
    ];

    public static ThemeMode Mode { get; set; } = ThemeMode.System;

    public static bool IsLight() => Mode switch
    {
        ThemeMode.Light => true,
        ThemeMode.Dark => false,
        _ => SystemIsLight(),
    };

    private static bool SystemIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
    }

    /// <summary>Sets the window's brushes and the frame's dark mode to match the current mode.</summary>
    public static void Apply(Window window, IntPtr hwnd)
    {
        var light = IsLight();
        var dark = light ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        var accent = AccentColor(light);
        // Solid surfaces (no Acrylic): Windows 11's own base colours.
        window.Resources["PanelBackground"] = Brush(light ? "#FFF9F9F9" : "#FF202020");
        window.Resources["PanelForeground"] = Brush(light ? "#FF1B1B1B" : "#FFFFFFFF");
        window.Resources["TextSecondary"] = Brush(light ? "#BD000000" : "#CCFFFFFF");
        window.Resources["TextTertiary"] = Brush(light ? "#9E000000" : "#A3FFFFFF");
        window.Resources["InputBackground"] = Brush(light ? "#B3FFFFFF" : "#0FFFFFFF");
        window.Resources["InputBorder"] = Brush(light ? "#17000000" : "#1AFFFFFF");
        window.Resources["InputSolid"] = Brush(light ? "#FFFFFFFF" : "#FF1E1E1E");
        window.Resources["ItemHover"] = Brush(light ? "#0A000000" : "#0FFFFFFF");
        window.Resources["ItemSelected"] = Brush(light ? "#12000000" : "#1AFFFFFF");
        window.Resources["ScrollThumb"] = Brush(light ? "#55000000" : "#55FFFFFF");
        window.Resources["MenuBackground"] = Brush(light ? "#FFFFFFFF" : "#FF2C2C2C");
        window.Resources["MenuBorder"] = Brush(light ? "#1A000000" : "#24FFFFFF");
        window.Resources["FocusBorder"] = Brush(light ? "#66000000" : "#80FFFFFF");
        window.Resources["Divider"] = Brush(light ? "#12000000" : "#14FFFFFF");
        window.Resources["Sheet"] = Brush(light ? "#8CFFFFFF" : "#0AFFFFFF");
        window.Resources["Accent"] = Brush(accent);
        window.Resources["AccentSoft"] = Brush(Color.FromArgb(light ? (byte)0x1A : (byte)0x29, accent.R, accent.G, accent.B));
        window.Resources["OnAccent"] = Brush(light ? "#FFFFFFFF" : "#FF000000");
        window.Resources["Danger"] = Brush(light ? "#FFC42B1C" : "#FFFF99A4");
        window.Resources["DangerSoft"] = Brush(light ? "#1AC42B1C" : "#24FF99A4");
        window.Resources["DangerFill"] = Brush("#FFC42B1C");
        window.Resources["IslandBackground"] = Brush(light ? "#FFF9F9F9" : "#FF1C1C1C");
        // Dark values land on the canvas's solid #3D3D3D stroke and #323232 control over the island.
        window.Resources["IslandStroke"] = Brush(light ? "#14000000" : "#25FFFFFF");
        window.Resources["IslandChip"] = Brush(light ? "#0F000000" : "#19FFFFFF");
        window.Resources["IslandGrip"] = Brush(light ? "#38000000" : "#47FFFFFF");
        window.Resources["IslandTrack"] = Brush(light ? "#1A000000" : "#26FFFFFF");
        window.Resources["IslandCard"] = Brush(light ? "#09000000" : "#0DFFFFFF");
        window.Resources["IslandCardStroke"] = Brush(light ? "#0D000000" : "#0FFFFFFF");
        // Breaks in the focus timeline: Windows' success green.
        window.Resources["Ok"] = Brush(light ? "#FF0F7B0F" : "#FF6CCB5F");
        window.Resources["OkSoft"] = Brush(light ? "#1A0F7B0F" : "#296CCB5F");
        Log.Info($"theme {(light ? "light" : "dark")} applied to {window.Title}, accent {accent}");
    }

    /// <summary>
    /// The Windows accent colour in the shade Windows itself uses on this background:
    /// a lighter one on dark, a darker one on light.
    /// </summary>
    private static Color AccentColor(bool light)
    {
        // AccentPalette holds 8 RGBA colours from lightest to darkest; 1 is "Light 2", 4 is "Dark 1".
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (key?.GetValue("AccentPalette") is byte[] { Length: >= 32 } palette)
        {
            var i = (light ? 4 : 1) * 4;
            return Color.FromRgb(palette[i], palette[i + 1], palette[i + 2]);
        }
        return (Color)ColorConverter.ConvertFromString(light ? "#005FB8" : "#60CDFF");
    }

    private static SolidColorBrush Brush(string color) => Brush((Color)ColorConverter.ConvertFromString(color));

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
