using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>Notification-area icon with a right-click menu, owned by the host window.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = WM_APP + 1;
    private const int OpenConfigCommand = 1;
    private const int ReloadConfigCommand = 2;
    private const int ExitCommand = 3;
    private const int SampleNotificationCommand = 4;
    private const int SampleMeetingCommand = 5;
    private const int ScreenshotsCommand = 6;

    private readonly HwndSource _host;
    private readonly uint _taskbarCreatedMessage;
    private bool _added;
    private IntPtr _icon;

    public event Action? OpenConfigRequested;
    public event Action? ReloadConfigRequested;
    public event Action? ExitRequested;

    // Try the island before it has real sources (milestone 13b).
    public event Action? SampleNotificationRequested;
    public event Action? SampleMeetingRequested;

    /// <summary>Turns the island's screenshot alert and the hub's Screenshots tab on or off.</summary>
    public event Action? ScreenshotsToggled;

    /// <summary>Asked each time the menu opens, for the check mark.</summary>
    public Func<bool>? ScreenshotsEnabled { get; set; }

    public TrayIcon(HwndSource host)
    {
        _host = host;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        _host.AddHook(WndProc);
        Add();
    }

    public void ShowWarning(string title, string text) => ShowNotification(title, text, NIIF_WARNING);

    public void ShowInfo(string title, string text) => ShowNotification(title, text, NIIF_INFO);

    private void ShowNotification(string title, string text, uint icon)
    {
        var data = NewData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = icon;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
        Log.Info($"tray notification: {title}: {text}");
    }

    private void Add()
    {
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = LoadTrayIcon();
        data.szTip = $"Glider {AppInfo.Version}";
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (_added)
            Log.Info("tray icon added");
        else
            Log.Warn("tray icon could not be added");
    }

    /// <summary>
    /// The Gliding pill glyph in white for a dark taskbar or dark for a light one. The
    /// taskbar has its own light/dark setting, separate from apps.
    /// </summary>
    private IntPtr LoadTrayIcon()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        var lightTaskbar = key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        var path = IconPath(lightTaskbar ? "tray-light.ico" : "tray-dark.ico");
        var size = GetSystemMetrics(SM_CXSMICON);
        var icon = LoadImage(IntPtr.Zero, path, IMAGE_ICON, size, size, LR_LOADFROMFILE);
        if (icon == IntPtr.Zero)
        {
            Log.Warn($"tray icon {path} couldn't be loaded");
            icon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
        }
        if (_icon != IntPtr.Zero && _icon != icon)
            DestroyIcon(_icon);
        _icon = icon;
        return icon;
    }

    /// <summary>
    /// LoadImage needs a file. The folder build has the icons next to the exe; the single-file
    /// exe carries them inside and writes them out once to the app's data folder.
    /// </summary>
    private static string IconPath(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", name);
        if (File.Exists(path))
            return path;
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return path;
        var cached = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlideWidget", "icons", name);
        try
        {
            // Rewritten when the size differs, so a new version's icon replaces an old one.
            if (!File.Exists(cached) || new FileInfo(cached).Length != stream.Length)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                using var file = File.Create(cached);
                stream.CopyTo(file);
            }
            return cached;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"tray icon {name} couldn't be written: {ex.Message}");
            return path;
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private NOTIFYICONDATA NewData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _host.Handle,
        uID = 1,
        uFlags = flags,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            if ((int)(lParam.ToInt64() & 0xFFFF) == WM_RBUTTONUP)
                ShowMenu();
            handled = true;
        }
        else if (msg == WM_SETTINGCHANGE && _added && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            // The taskbar may have switched between light and dark.
            var data = NewData(NIF_ICON);
            data.hIcon = LoadTrayIcon();
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        else if ((uint)msg == _taskbarCreatedMessage)
        {
            // Explorer restarted; the old icon is gone.
            Log.Info("taskbar recreated, re-adding tray icon");
            Add();
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var hwnd = _host.Handle;
        var menu = CreatePopupMenu();
        // Shown so a bug report can say which build it's about.
        AppendMenu(menu, MF_STRING | MF_GRAYED, 0, $"Glider {AppInfo.Version}");
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        AppendMenu(menu, MF_STRING, OpenConfigCommand, "Open config");
        AppendMenu(menu, MF_STRING, ReloadConfigCommand, "Reload config");
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        AppendMenu(menu, MF_STRING, SampleNotificationCommand, "Island: sample notification");
        AppendMenu(menu, MF_STRING, SampleMeetingCommand, "Island: sample meeting in 4 min");
        AppendMenu(menu, MF_STRING | (ScreenshotsEnabled?.Invoke() == true ? MF_CHECKED : 0), ScreenshotsCommand, "Island: screenshots");
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        AppendMenu(menu, MF_STRING, ExitCommand, "Exit");
        GetCursorPos(out var pt);

        // Without this the menu won't close when clicking elsewhere.
        SetForegroundWindow(hwnd);
        var command = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
        PostMessage(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);

        switch (command)
        {
            case OpenConfigCommand: OpenConfigRequested?.Invoke(); break;
            case ReloadConfigCommand: ReloadConfigRequested?.Invoke(); break;
            case ExitCommand: ExitRequested?.Invoke(); break;
            case SampleNotificationCommand: SampleNotificationRequested?.Invoke(); break;
            case SampleMeetingCommand: SampleMeetingRequested?.Invoke(); break;
            case ScreenshotsCommand: ScreenshotsToggled?.Invoke(); break;
        }
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = NewData(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero)
            DestroyIcon(_icon);
        _icon = IntPtr.Zero;
        _host.RemoveHook(WndProc);
    }
}
