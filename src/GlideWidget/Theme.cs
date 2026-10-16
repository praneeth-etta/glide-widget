using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>Light/dark styling: fixed by config, or following the Windows app setting.</summary>
internal static class Theme
{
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

    /// <summary>Sets the window's brushes and the Acrylic tint to match the current mode.</summary>
    public static void Apply(Window window, IntPtr hwnd)
    {
        var light = IsLight();
        var dark = light ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        window.Resources["PanelForeground"] = Brush(light ? "#E4000000" : "#FFFFFFFF");
        window.Resources["InputBackground"] = Brush(light ? "#B3FFFFFF" : "#0FFFFFFF");
        window.Resources["InputBorder"] = Brush(light ? "#1A000000" : "#18FFFFFF");
        Log.Info($"theme {(light ? "light" : "dark")} applied to {window.Title}");
    }

    private static SolidColorBrush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
