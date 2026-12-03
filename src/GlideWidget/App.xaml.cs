using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Windows.Interop;
using System.Windows.Media;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private HwndSource? _host;
    private TrayIcon? _tray;
    private Hotkeys? _hotkeys;
    private readonly Dictionary<PanelEdge, PanelWindow> _panels = new();

    // The top panel is the island; the side panels are glide-in PanelWindows.
    private Island.IslandWindow? _island;
    private Island.OutlookSource? _outlook;

    private static readonly Dictionary<PanelEdge, string> PanelTitles = new()
    {
        [PanelEdge.Left] = "File shelf",
        [PanelEdge.Right] = "Right panel",
    };

    public static bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Before the log starts: a second start would move the running instance's log aside.
        // It exits without logging, as its lines would land in the middle of that log.
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\GlideWidget.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            _singleInstance.Dispose();
            _singleInstance = null;
            RequestExit();
            return;
        }

        Log.Init();
        Log.Memory("at start");
        if (e.Args.Contains("--autostart"))
            Log.Info("started by Windows at sign-in");
        DispatcherUnhandledException += (_, args) => Log.Error("unhandled UI exception", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("unhandled exception", args.ExceptionObject as Exception);

        var slowIndex = Array.IndexOf(e.Args, "--slowmo");
        if (slowIndex >= 0 && slowIndex + 1 < e.Args.Length && double.TryParse(e.Args[slowIndex + 1], out var slow))
        {
            PanelWindow.SlowMotion = slow;
            Log.Info($"slow motion x{slow}");
        }

        // Draw on the CPU: WPF's Direct3D path cost ~140 MB and 20 threads here for about
        // the same CPU use (see measurements/). Must be set before any window.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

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
        _tray.SampleNotificationRequested += () => _island?.ShowNotification(Island.SampleData.NextNotification());
        _tray.SampleMeetingRequested += () => _island?.SetMeetings(Island.SampleData.Meetings(soonMinutes: 4), isSample: true);
        _tray.ScreenshotsEnabled = () => _island?.ScreenshotsEnabled ?? true;
        _tray.ScreenshotsToggled += () => _island?.SetScreenshotsEnabled(!_island.ScreenshotsEnabled);

        ApplyConfig(reload: false);

        // --island-demo: sample meetings (the next in 8 min) and a notification shortly after start.
        if (e.Args.Contains("--island-demo") && _island is not null)
        {
            _island.SetMeetings(Island.SampleData.Meetings(soonMinutes: 8), isSample: true);
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _island?.ShowNotification(Island.SampleData.NextNotification());
            };
            timer.Start();
        }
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
            if (panelSettings.Edge == PanelEdge.Top)
            {
                ConfigureIsland(panelSettings, unavailable);
                continue;
            }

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

    private void ConfigureIsland(PanelSettings panelSettings, List<string> unavailable)
    {
        if (!panelSettings.Enabled)
        {
            if (_island is not null)
            {
                _outlook?.Dispose();
                _outlook = null;
                _island.Destroy();
                _island = null;
                Log.Info("island disabled");
            }
            return;
        }
        if (_island is null)
        {
            _island = new Island.IslandWindow();
            // --island-demo shows only sample data: a real calendar would replace the sample
            // meetings, and real mail would show up in screenshots.
            if (!Environment.GetCommandLineArgs().Contains("--island-demo"))
            {
                _outlook = new Island.OutlookSource(Dispatcher);
                _outlook.MeetingsChanged += (meetings, note) => _island?.SetMeetings(meetings, note);
                _outlook.Notified += notification => _island?.ShowNotification(notification);
                _outlook.Withdrawn += key => _island?.Withdraw(key);
                _outlook.Start();
            }
        }
        _island.Configure(panelSettings);
        var hotkey = panelSettings.Hotkey;
        if (!_hotkeys!.Register(hotkey.Text, hotkey.Modifiers, hotkey.VirtualKey, _island.ToggleHub))
            unavailable.Add(hotkey.Text);
    }

    // The file shelf lives in the left panel; the right one gets its widget later.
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
        _outlook?.Dispose();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _host?.Dispose();
        if (_singleInstance is not null)
        {
            // Close the log before letting go of the mutex, so a new start can move it aside.
            Log.Info("exit");
            Log.Close();
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
        }
        base.OnExit(e);
    }
}
