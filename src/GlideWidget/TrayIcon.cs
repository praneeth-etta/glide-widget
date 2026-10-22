using System.Runtime.InteropServices;
using System.Windows.Interop;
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

    private readonly HwndSource _host;
    private readonly uint _taskbarCreatedMessage;
    private bool _added;

    public event Action? OpenConfigRequested;
    public event Action? ReloadConfigRequested;
    public event Action? ExitRequested;

    // Try the island before it has real sources (milestone 13b).
    public event Action? SampleNotificationRequested;
    public event Action? SampleMeetingRequested;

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
        data.hIcon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
        data.szTip = "Glide Widget";
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (_added)
            Log.Info("tray icon added");
        else
            Log.Warn("tray icon could not be added");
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
        AppendMenu(menu, MF_STRING, OpenConfigCommand, "Open config");
        AppendMenu(menu, MF_STRING, ReloadConfigCommand, "Reload config");
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        AppendMenu(menu, MF_STRING, SampleNotificationCommand, "Island: sample notification");
        AppendMenu(menu, MF_STRING, SampleMeetingCommand, "Island: sample meeting in 4 min");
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
        _host.RemoveHook(WndProc);
    }
}
