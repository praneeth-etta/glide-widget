using static GlideWidget.NativeMethods;

namespace GlideWidget;

internal static class Monitors
{
    /// <summary>Work area (pixels, excluding the taskbar) and DPI scale of the monitor under the cursor.</summary>
    public static (RECT WorkArea, double Scale) AtCursor()
    {
        GetCursorPos(out var cursor);
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        var scale = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;
        return (info.rcWork, scale);
    }

    /// <summary>Work area (pixels, excluding the taskbar) and DPI scale of the primary monitor.</summary>
    public static (RECT WorkArea, double Scale) Primary()
    {
        var monitor = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        var scale = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;
        return (info.rcWork, scale);
    }
}
