using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Windows.Interop;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private HwndSource? _host;
    private TrayIcon? _tray;
    private Hotkeys? _hotkeys;
    private readonly Dictionary<PanelEdge, PanelWindow> _panels = new();

    private static readonly Dictionary<PanelEdge, string> PanelTitles = new()
    {
        [PanelEdge.Top] = "Top panel",
        [PanelEdge.Left] = "File shelf",
        [PanelEdge.Right] = "Right panel",
    };

    public static bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Init();
        Log.Memory("at start");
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

        _tray = new TrayIcon(_host);
        _tray.OpenConfigRequested += OpenConfig;
        _tray.ReloadConfigRequested += () => ApplyConfig(reload: true);
        _tray.ExitRequested += RequestExit;

        ApplyConfig(reload: false);
        Log.Memory("when ready");
    }

    /// <summary>
    /// Loads config.json and brings panels and hotkeys in line with it: creates newly
    /// enabled panels, destroys disabled ones, and re-registers every hotkey.
    /// </summary>
    private void ApplyConfig(bool reload)
    {
        var (settings, problems) = Config.Load();
        Theme.Mode = settings.Theme;

        _hotkeys?.Dispose();
        _hotkeys = new Hotkeys(_host!);
        var unavailable = new List<string>();

        foreach (var panelSettings in settings.Panels)
        {
            _panels.TryGetValue(panelSettings.Edge, out var panel);
            if (!panelSettings.Enabled)
            {
                if (panel is not null)
                {
                    panel.Destroy();
                    _panels.Remove(panelSettings.Edge);
                    Log.Info($"panel {panelSettings.Edge} disabled");
                }
                continue;
            }

            var isNew = panel is null;
            panel ??= _panels[panelSettings.Edge] = new PanelWindow(
                panelSettings.Edge, PanelTitles[panelSettings.Edge], CreateContent(panelSettings.Edge));
            panel.Configure(panelSettings, settings);
            if (isNew)
                panel.Prewarm();

            var hotkey = panelSettings.Hotkey;
            if (!_hotkeys.Register(hotkey.Text, hotkey.Modifiers, hotkey.VirtualKey, panel.Toggle))
                unavailable.Add(hotkey.Text);
        }

        var messages = new List<string>();
        if (problems.Count > 0)
            messages.Add(problems.Count == 1 ? problems[0] : $"{problems[0]} (+{problems.Count - 1} more, see log)");
        if (unavailable.Count > 0)
            messages.Add($"{string.Join(", ", unavailable)} is already used by another app.");

        if (messages.Count > 0)
            _tray!.ShowWarning(problems.Count > 0 ? "Config problem" : "Hotkey unavailable", string.Join(" ", messages));
        else if (reload)
            _tray!.ShowInfo("Config reloaded", "Settings applied.");
    }

    // The file shelf lives in the left panel; the others get their widgets later.
    private static IPanelContent CreateContent(PanelEdge edge) =>
        edge == PanelEdge.Left ? new Shelf.FileShelfView() : new PlaceholderView();

    private void OpenConfig()
    {
        // Loading creates the file if it doesn't exist yet.
        if (!File.Exists(Config.FilePath))
            ApplyConfig(reload: false);
        try
        {
            Process.Start(new ProcessStartInfo(Config.FilePath) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No app is associated with .json files.
            Process.Start("notepad.exe", Config.FilePath);
        }
        Log.Info("config opened for editing");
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
