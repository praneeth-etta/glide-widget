using System.Runtime.InteropServices;
using System.Windows.Interop;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>Global hotkeys registered against the host window.</summary>
internal sealed class Hotkeys : IDisposable
{
    private readonly HwndSource _host;
    private readonly Dictionary<int, (string Name, Action Action)> _registered = new();
    private int _nextId = 1;

    public Hotkeys(HwndSource host)
    {
        _host = host;
        _host.AddHook(WndProc);
    }

    /// <summary>Registers a hotkey. Returns false if Windows refused it (usually taken by another app).</summary>
    public bool Register(string name, uint modifiers, uint vk, Action action)
    {
        var id = _nextId++;
        if (!RegisterHotKey(_host.Handle, id, modifiers | MOD_NOREPEAT, vk))
        {
            var error = Marshal.GetLastWin32Error();
            var reason = error == ERROR_HOTKEY_ALREADY_REGISTERED ? "already in use by another app" : $"error {error}";
            Log.Warn($"hotkey {name} not registered: {reason}");
            return false;
        }
        _registered[id] = (name, action);
        Log.Info($"hotkey {name} registered");
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _registered.TryGetValue(wParam.ToInt32(), out var hotkey))
        {
            handled = true;
            Log.Info($"hotkey {hotkey.Name} pressed");
            hotkey.Action();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var id in _registered.Keys)
            UnregisterHotKey(_host.Handle, id);
        _registered.Clear();
        _host.RemoveHook(WndProc);
    }
}
