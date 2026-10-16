using System.Windows;
using System.Windows.Interop;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private HwndSource? _host;
    private TrayIcon? _tray;
    private Hotkeys? _hotkeys;

    public static bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Init();
        DispatcherUnhandledException += (_, args) => Log.Error("unhandled UI exception", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("unhandled exception", args.ExceptionObject as Exception);

        _singleInstance = new Mutex(initiallyOwned: true, @"Local\GlideWidget.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            Log.Warn("another instance is already running, exiting");
            _singleInstance.Dispose();
            _singleInstance = null;
            RequestExit();
            return;
        }

        var slowIndex = Array.IndexOf(e.Args, "--slowmo");
        if (slowIndex >= 0 && slowIndex + 1 < e.Args.Length && double.TryParse(e.Args[slowIndex + 1], out var slow))
        {
            PanelWindow.SlowMotion = slow;
            Log.Info($"slow motion x{slow}");
        }

        // Invisible top-level window that receives hotkey and tray messages.
        _host = new HwndSource(new HwndSourceParameters("GlideWidgetHost")
        {
            WindowStyle = unchecked((int)WS_POPUP),
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
        });

        var topPanel = new PanelWindow(PanelEdge.Top, "Top panel", "Ctrl+Alt+Down");
        var leftPanel = new PanelWindow(PanelEdge.Left, "File shelf", "Ctrl+Alt+Left");

        _tray = new TrayIcon(_host);
        _tray.ExitRequested += RequestExit;

        _hotkeys = new Hotkeys(_host);
        var unavailable = new List<string>();
        if (!_hotkeys.Register("Ctrl+Alt+Down", MOD_CONTROL | MOD_ALT, VK_DOWN, topPanel.Toggle))
            unavailable.Add("Ctrl+Alt+Down");
        if (!_hotkeys.Register("Ctrl+Alt+Left", MOD_CONTROL | MOD_ALT, VK_LEFT, leftPanel.Toggle))
            unavailable.Add("Ctrl+Alt+Left");
        if (unavailable.Count > 0)
            _tray.ShowWarning("Hotkey unavailable", $"{string.Join(", ", unavailable)} is already used by another app.");

        Log.Info("ready");
    }

    private void RequestExit()
    {
        IsExiting = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _host?.Dispose();
        if (_singleInstance is not null)
        {
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
            Log.Info("exit");
        }
        base.OnExit(e);
    }
}
