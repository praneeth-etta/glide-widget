using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using static GlideWidget.NativeMethods;

namespace GlideWidget.Island;

/// <summary>
/// The top island: a small tab at the top edge of the screen that grows to show a new
/// notification, a meeting about to start, or (on demand) the hub with its tabs. One
/// transparent window; only the island shape is drawn, so clicks elsewhere pass through.
/// </summary>
public partial class IslandWindow : Window
{
    private enum View
    {
        Idle,
        Pending,
        Glyph,
        Timer,
        Media,
        Peek,
        Compact,
        Expanded,
        Screenshot,
        Live,
        Hub,
    }

    private enum HubTab
    {
        Home,
        Today,
        Focus,
        Media,
        Screenshots,
    }

    /// <summary>What the small second island beside the main one shows.</summary>
    private enum SideKind
    {
        None,
        Timer,
        Music,
    }

    // A meeting shows as "live" from this long before its start until this long after.
    private static readonly TimeSpan LiveBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LiveAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NotificationTime = TimeSpan.FromSeconds(4);
    private const int MaxQueued = 5;

    // While the hub is open the window keeps at least this height (about the tallest tab),
    // so switching tabs only animates the island, never resizes the window.
    private const double HubWindowHeight = 760;
    private const int MaxMissed = 9;

    // How far the screenshot capsule floats below the top edge.
    private const double FloatingGap = 8;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _dismissTimer;
    private readonly DispatcherTimer _hoverLeaveTimer;
    private readonly DispatcherTimer _meetingTimer;
    private readonly FocusTimer _timer;
    private readonly TodoStore _todo;
    private readonly MediaSource _media;
    private readonly BluetoothSource _bluetooth;
    private SideKind _side;
    private readonly List<IslandNotification> _notifications = [];

    // Notifications that went away on their own (or arrived during full screen) without
    // being hovered or clicked; the edge tab shows how many.
    private readonly List<IslandNotification> _missed = [];
    private readonly HashSet<IslandNotification> _seen = [];
    private readonly HashSet<IslandMeeting> _dismissedLive = [];
    private bool _meetingsLoaded;
    private readonly WinEventDelegate _foregroundChanged;
    private IntPtr _foregroundHook;
    private IReadOnlyList<IslandMeeting> _meetings = [];
    private string? _meetingsNote;
    private FrameworkElement? _shown;
    private View _view = View.Idle;
    private bool _hovering;
    private bool _hubOpen;
    // The window that had the keyboard when the hub opened.
    private IntPtr _previousWindow;
    private HubTab _hubTab;
    private readonly IslandState _state = IslandState.Load();
    private bool _hiddenForFullscreen;
    private double _centerX;
    private int _morphId;

    // The size the shell is animating (or has animated) to.
    private double _morphWidth = double.NaN;
    private double _morphHeight = double.NaN;

    private string _hotkeyText = "";

    internal IslandWindow()
    {
        InitializeComponent();
        _shown = IdleView;
        _dismissTimer = new DispatcherTimer(NotificationTime, DispatcherPriority.Normal, (_, _) => ExpireNotification(), Dispatcher);
        _dismissTimer.Stop();
        // Leaving and re-entering while the island resizes under the cursor shouldn't flicker.
        _hoverLeaveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) =>
        {
            _hoverLeaveTimer!.Stop();
            if (Shell.IsMouseOver || EdgeHit.IsMouseOver || Side.IsMouseOver)
                return;
            _hovering = false;
            ResumeCountdown();
            Update();
        }, Dispatcher);
        _hoverLeaveTimer.Stop();
        // Fires only at the next moment something changes (a meeting going live, the countdown ticking).
        _meetingTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _meetingTimer.Tick += (_, _) => Update();
        // The hub opens where it was last left, also after a restart.
        _hubTab = Enum.TryParse<HubTab>(_state.HubTab, out var lastTab) ? lastTab : HubTab.Home;
        if (_hubTab == HubTab.Screenshots && !ScreenshotsEnabled)
            _hubTab = HubTab.Home;
        _timer = new FocusTimer(Dispatcher);
        _todo = new TodoStore(Dispatcher);
        _media = new MediaSource(Dispatcher);
        _bluetooth = new BluetoothSource(Dispatcher);
        SetUpFocus();
        SetUpTodo();
        SetUpMedia();
        SetUpBluetooth();
        SetUpScreenshots();
        SetUpLibrary();

        Shell.MouseEnter += (_, _) => OnHoverStart();
        Shell.MouseLeave += (_, _) => _hoverLeaveTimer.Start();
        Shell.SizeChanged += (_, _) => UpdateShape();
        Side.MouseEnter += (_, _) => OnHoverStart();
        Side.MouseLeave += (_, _) => _hoverLeaveTimer.Start();
        Side.MouseLeftButtonUp += (_, _) => OpenHub(_side == SideKind.Music ? HubTab.Media : HubTab.Focus);
        GlyphView.MouseLeftButtonUp += (_, _) => OpenHub(_timer.IsActive ? HubTab.Focus : HubTab.Media);
        TimerView.MouseLeftButtonUp += (_, _) => OpenHub(HubTab.Focus);
        EdgeHit.MouseEnter += (_, _) => OnHoverStart();
        EdgeHit.MouseLeave += (_, _) => _hoverLeaveTimer.Start();
        EdgeHit.MouseLeftButtonUp += (_, _) => OnTabClick();
        IdleView.MouseLeftButtonUp += (_, _) => OnTabClick();
        PendingView.MouseLeftButtonUp += (_, _) => OnTabClick();
        PeekView.MouseLeftButtonUp += (_, _) => OpenHub();
        CompactView.MouseLeftButtonUp += (_, _) => OpenNotification();
        OpenButton.Click += (_, _) => OpenNotification();
        DismissButton.Click += (_, _) => DismissNotification();
        CompactDismissButton.Click += (_, _) => DismissNotification();
        JoinButton.Click += (_, _) => Join(LiveMeeting());
        LiveView.MouseLeftButtonUp += (_, _) => OpenHub(HubTab.Today);
        LiveView.MouseRightButtonUp += (_, _) => DismissLive();
        CloseHubButton.Click += (_, _) => CloseHub(restoreFocus: true);
        HomeTabButton.Click += (_, _) => SelectTab(HubTab.Home);
        TodayTabButton.Click += (_, _) => SelectTab(HubTab.Today);
        FocusTabButton.Click += (_, _) => SelectTab(HubTab.Focus);
        MediaTabButton.Click += (_, _) => SelectTab(HubTab.Media);
        HomeJoinButton.Click += (_, _) => Join(NextMeeting());
        HomeMoreButton.Click += (_, _) => SelectTab(HubTab.Today);
        // Not while a drag or the Recycle Bin is running: the hub is the source of it.
        Deactivated += (_, _) =>
        {
            if (!_shotDragging)
                CloseHub();
        };
        PreviewKeyDown += OnKeyDown;

        _foregroundChanged = (_, _, _, _, _, _, _) => CheckFullscreen();
        // Creating the handle now raises SourceInitialized right away, so set up directly.
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        SetUpWindow();
    }

    internal void Configure(PanelSettings panel)
    {
        _hotkeyText = panel.Hotkey.Text;
        Theme.Apply(this, _hwnd);
        if (!IsVisible)
            Show();
        Update();
    }

    /// <summary>Closes the island for good (the top panel was disabled in the config).</summary>
    internal void Destroy()
    {
        // Running timers and source events hold this window: left going, the closed island
        // would keep updating, and a running focus timer would still chime.
        foreach (var timer in new[] { _dismissTimer, _hoverLeaveTimer, _meetingTimer, _tick, _musicGraceTimer })
            timer?.Stop();
        _timer.Shutdown();
        _todo.Shutdown();
        _media.Stop();
        StopScreenshots();
        _bluetooth.Stop();
        if (_foregroundHook != IntPtr.Zero)
            UnhookWinEvent(_foregroundHook);
        _foregroundHook = IntPtr.Zero;
        Close();
    }

    /// <summary>The top panel's hotkey: opens the hub on its last tab, or closes it.</summary>
    internal void ToggleHub()
    {
        if (_hubOpen)
            CloseHub(restoreFocus: true);
        else
            OpenHub();
    }

    internal void ShowNotification(IslandNotification notification)
    {
        if (_hiddenForFullscreen)
        {
            // Nobody can see it now; it waits behind the edge tab, unless it only mattered now.
            if (notification.Transient)
                return;
            AddMissed(notification);
            Log.Info($"island notification held during full screen: {notification.Source}");
            return;
        }
        _notifications.Add(notification);
        if (_notifications.Count > MaxQueued)
        {
            _seen.Remove(_notifications[0]);
            _notifications.RemoveAt(0);
        }
        Log.Info($"island notification: {notification.Source}");
        if (_notifications.Count == 1 || _notifications[0] == notification)
            RestartCountdown();
        Update();
    }

    /// <summary>The source took a notification back (e.g. a reminder handled in Outlook).</summary>
    internal void Withdraw(string key)
    {
        var first = _notifications.FirstOrDefault();
        var removed = _notifications.RemoveAll(n => n.Key == key) + _missed.RemoveAll(n => n.Key == key);
        if (removed == 0)
            return;
        _seen.RemoveWhere(n => n.Key == key);
        Log.Info("island notification withdrawn");
        if (_notifications.Count == 0)
            _dismissTimer.Stop();
        else if (_notifications[0] != first)
            RestartCountdown();
        Update();
    }

    /// <summary>
    /// Today's meetings; <paramref name="note"/> explains an empty list (e.g. Outlook isn't running).
    /// Sample data (<paramref name="isSample"/>) skips the startup rule so its alerts show.
    /// </summary>
    internal void SetMeetings(IReadOnlyList<IslandMeeting> meetings, string? note = null, bool isSample = false)
    {
        _meetingsNote = note;
        _meetings = meetings.OrderBy(m => m.Start).ToList();
        // The first list after Glide or Outlook starts: an alert whose time came before now is
        // old news (the user saw it, or chose not to), so it isn't shown again after a restart.
        if (!isSample)
        {
            if (note is null && !_meetingsLoaded)
                _dismissedLive.UnionWith(_meetings.Where(m => m.Start - LiveBefore <= DateTime.Now));
            _meetingsLoaded = note is null;
        }
        _dismissedLive.RemoveWhere(m => !_meetings.Contains(m));
        Log.Info($"island has {_meetings.Count} meetings today");
        Update();
    }

    // ---- Choosing and filling the view ----

    private View Choose()
    {
        if (_hubOpen)
            return View.Hub;
        // Above notifications: a sticky one would otherwise hide a screenshot until it was handled.
        if (_shotsVisible && _shots.Count > 0)
            return View.Screenshot;
        if (_notifications.Count > 0)
            return _hovering && !_notifications[0].StayCompact ? View.Expanded : View.Compact;
        if (LiveMeeting() is not null)
            return View.Live;
        // A running timer or music stays in sight as a glyph; hovering grows it into its
        // controls (music needs the room, so it gets the big pill and the timer the small one).
        var music = MusicLive();
        if (_timer.IsActive || music)
            return !_hovering ? View.Glyph : music ? View.Media : View.Timer;
        if (_hovering)
            return View.Peek;
        return _missed.Count > 0 ? View.Pending : View.Idle;
    }

    private void Update()
    {
        var view = Choose();
        switch (view)
        {
            case View.Pending: PendingCount.Text = MissedCount(); break;
            case View.Glyph: FillGlyph(); break;
            case View.Timer: FillTimer(); break;
            case View.Media: FillMediaPill(); break;
            case View.Peek: FillPeek(); break;
            case View.Compact: FillCompact(); break;
            case View.Expanded: FillExpanded(); break;
            case View.Screenshot: FillScreenshot(); break;
            case View.Live: FillLive(); break;
            case View.Hub: FillHub(); break;
        }
        Countdown.Visibility = view == View.Compact && !_notifications[0].Sticky ? Visibility.Visible : Visibility.Collapsed;
        // The second most important live thing sits beside the main pill as a small island.
        _side = view switch
        {
            View.Live when _timer.IsActive => SideKind.Timer,
            View.Live when MusicLive() => SideKind.Music,
            View.Media when _timer.IsActive => SideKind.Timer,
            _ => SideKind.None,
        };
        Side.Visibility = _side == SideKind.None ? Visibility.Collapsed : Visibility.Visible;
        SideTimer.Visibility = _side == SideKind.Timer ? Visibility.Visible : Visibility.Collapsed;
        if (_side == SideKind.Timer)
            FillSideTimer();
        else if (_side == SideKind.Music)
            FillSideMusic();
        if (view != _view)
            Log.Info($"island {_view} -> {view}");
        _view = view;
        SetCaptureHidden(view == View.Screenshot);
        MorphTo(view switch
        {
            View.Idle => IdleView,
            View.Pending => PendingView,
            View.Glyph => GlyphView,
            View.Timer => TimerView,
            View.Media => MediaView,
            View.Peek => PeekView,
            View.Compact => CompactView,
            View.Expanded => ExpandedView,
            View.Screenshot => ScreenshotView,
            View.Live => LiveView,
            _ => HubView,
        });
        ScheduleMeetingCheck();
        UpdateTick();
    }

    private string MissedCount() => _missed.Count > MaxMissed - 1 ? $"{MaxMissed}+" : _missed.Count.ToString();

    private void FillPeek()
    {
        var now = DateTime.Now;
        var left = _meetings.Where(m => m.End > now).ToList();
        var next = left.FirstOrDefault();
        PeekTitle.Text = next?.Title ?? (_meetings.Count == 0 && _meetingsNote is not null ? "Outlook isn't running" : "No more meetings today");
        PeekTime.Text = next is null ? "" : next.Start <= now ? "now" : next.Start.ToString("t");
        PeekTime.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        PeekCount.Text = $"{left.Count} today";
        PeekChip.Visibility = left.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillCompact()
    {
        var n = _notifications[0];
        SetIcon(CompactAvatar, CompactInitials, CompactGlyph, CompactArt, n);
        // Hovering a compact-only one is looking at it, as expanding would be.
        if (_hovering && n.StayCompact)
            _seen.Add(n);
        CompactTitle.Text = n.Title;
        CompactTitle.ToolTip = n.Title;
        CompactText.ToolTip = n.Text;
        CompactSource.Text = $"{n.Source.Split(" · ")[0]} · {Ago(n.Time)}";
        CompactText.Text = OneLine(n.Text);
        CompactMoreText.Text = $"+{_notifications.Count - 1}";
        CompactMore.Visibility = _notifications.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        // A compact-only alert has text pills that fill the row, so it has no dismiss button.
        CompactDismissButton.Visibility = n.StayCompact ? Visibility.Collapsed : Visibility.Visible;
        CompactActions.Margin = new Thickness(8, 0, n.StayCompact ? 16 : 6, 0);
        FillActions(CompactActions, n);
        // Room for the buttons: the title and text give way. Icon buttons are 32 wide and 6 apart.
        var count = n.Actions?.Count ?? 0;
        var icons = n.Actions?.All(a => a.Glyph is not null) ?? true;
        var buttons = icons ? count * 38 + (n.StayCompact ? 0 : 32) : 150;
        CompactTitle.MaxWidth = Math.Max(90, 418 - 60 - 14 - buttons - (_notifications.Count > 1 ? 44 : 0) - 110);
    }

    private void FillExpanded()
    {
        // Expanded means the user is looking: none of these count as missed any more.
        _seen.UnionWith(_notifications);
        var n = _notifications[0];
        SetIcon(ExpandedAvatar, ExpandedInitials, ExpandedGlyph, ExpandedArt, n);
        ExpandedTitle.Text = n.Title;
        ExpandedSource.Text = $"{n.Source} · {Ago(n.Time)}";
        ExpandedText.Text = n.Text;
        OpenButton.Content = $"Open in {n.Source.Split(" · ")[0]}";
        OpenButton.Visibility = n.Open is null ? Visibility.Collapsed : Visibility.Visible;
        FillActions(ExpandedHeaderActions, n);
        var more = _notifications.Skip(1).ToList();
        ExpandedMore.Visibility = more.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExpandedBottomGap.Visibility = more.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ExpandedMoreCount.Text = $"{more.Count} more";
        ExpandedMoreText.Text = string.Join(" · ", more.Select(m => $"{m.Title}: {OneLine(m.Text)}"));
    }

    private void FillLive()
    {
        var meeting = LiveMeeting()!;
        var left = meeting.Start - DateTime.Now;
        LiveTitle.Text = meeting.Title;
        if (left > TimeSpan.Zero)
        {
            var minutes = (int)Math.Ceiling(left.TotalMinutes);
            LiveWhen.Text = $"Starts in {minutes} min";
        }
        else
        {
            var late = (int)-left.TotalMinutes;
            LiveWhen.Text = late < 1 ? "Starting now" : $"Started {late} min ago";
        }
        LiveRing.Data = Ring(28, 2.5, Math.Clamp(left / LiveBefore, 0, 1));
        JoinButton.Visibility = meeting.JoinUrl is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Replaces the panel's buttons with the notification's actions.</summary>
    private void FillActions(Panel panel, IslandNotification n)
    {
        panel.Children.Clear();
        foreach (var action in n.Actions ?? [])
        {
            var icon = action.Glyph is not null;
            var button = new Button
            {
                Content = icon ? action.Glyph : action.Label,
                Margin = new Thickness(panel.Children.Count > 0 ? 6 : 0, 0, 0, 0),
                Style = (Style)FindResource(icon ? "RoundIconButton" : "PillButton"),
                ToolTip = action.Label,
            };
            if (icon)
            {
                button.FontSize = 14;
                button.SetResourceReference(BackgroundProperty, "IslandChip");
                button.SetResourceReference(ForegroundProperty, action.Danger ? "Danger" : "PanelForeground");
                System.Windows.Automation.AutomationProperties.SetName(button, action.Label);
            }
            if (action.Primary)
            {
                button.SetResourceReference(BackgroundProperty, "Accent");
                button.SetResourceReference(ForegroundProperty, "OnAccent");
                button.FontWeight = FontWeights.SemiBold;
            }
            button.Click += (_, _) => RunAction(n, action);
            panel.Children.Add(button);
        }
    }

    private void FillHub()
    {
        SelectButton(HomeTabButton, _hubTab == HubTab.Home);
        SelectButton(TodayTabButton, _hubTab == HubTab.Today);
        SelectButton(FocusTabButton, _hubTab == HubTab.Focus);
        SelectButton(MediaTabButton, _hubTab == HubTab.Media);
        SelectButton(ScreenshotsTabButton, _hubTab == HubTab.Screenshots);
        ScreenshotsTabButton.Visibility = ScreenshotsEnabled ? Visibility.Visible : Visibility.Collapsed;
        HomeTab.Visibility = _hubTab == HubTab.Home ? Visibility.Visible : Visibility.Collapsed;
        TodayTab.Visibility = _hubTab == HubTab.Today ? Visibility.Visible : Visibility.Collapsed;
        FocusTab.Visibility = _hubTab == HubTab.Focus ? Visibility.Visible : Visibility.Collapsed;
        MediaTab.Visibility = _hubTab == HubTab.Media ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotsTab.Visibility = _hubTab == HubTab.Screenshots ? Visibility.Visible : Visibility.Collapsed;
        CloseHubButton.ToolTip = $"Close (Esc or {_hotkeyText})";
        switch (_hubTab)
        {
            case HubTab.Home: FillHome(); break;
            case HubTab.Today: FillToday(); break;
            case HubTab.Focus: FillFocusTab(); break;
            case HubTab.Media: FillMediaTab(); break;
            case HubTab.Screenshots: FillScreenshotsTab(); break;
        }
    }

    /// <summary>A tab or segment button, selected or not.</summary>
    private static void SelectButton(Button button, bool selected)
    {
        if (selected)
            button.SetResourceReference(BackgroundProperty, "ItemSelected");
        else
            button.Background = Brushes.Transparent;
        button.SetResourceReference(ForegroundProperty, selected ? "PanelForeground" : "TextSecondary");
    }

    private void FillHome()
    {
        var now = DateTime.Now;
        var next = NextMeeting();
        if (next is null)
        {
            HomeNextTitle.Text = _meetings.Count == 0 && _meetingsNote is not null ? _meetingsNote : "No more meetings today";
            HomeNextWhen.Text = _meetings.Count == 0 ? "" : $"{_meetings.Count} earlier today";
        }
        else
        {
            HomeNextTitle.Text = next.Title;
            var when = next.Start <= now ? "now" : next.Start - now < TimeSpan.FromHours(1)
                ? $"in {(int)Math.Ceiling((next.Start - now).TotalMinutes)} min"
                : "";
            HomeNextWhen.Text = string.Join(" · ", new[] { next.Start.ToString("t"), when, next.Detail }.Where(t => !string.IsNullOrEmpty(t)));
        }
        HomeNextWhen.Visibility = HomeNextWhen.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        HomeJoinButton.Visibility = next?.JoinUrl is null ? Visibility.Collapsed : Visibility.Visible;
        var later = _meetings.Count(m => m.End > now) - 1;
        HomeMoreButton.Content = $"+{later} today";
        HomeMoreButton.Visibility = later > 0 ? Visibility.Visible : Visibility.Collapsed;
        FillHomeFocus();
        FillHomeMedia();
        FillHomeTodo();
        FillHomeDevices();
    }

    private void FillToday()
    {
        var now = DateTime.Now;
        var next = NextMeeting();
        AgendaDate.Text = now.ToString("dddd, d MMMM");
        AgendaEmpty.Visibility = _meetings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaEmpty.Text = _meetingsNote ?? "No meetings today.";
        AgendaList.ItemsSource = _meetings.Select(m =>
        {
            var isNext = m == next;
            var past = m.End <= now;
            return new AgendaRow
            {
                Title = m.Title,
                Time = m.Start.ToString("t"),
                Detail = string.Join(" · ", new[] { $"{m.Start:t}–{m.End:t}", m.Detail }.Where(t => !string.IsNullOrEmpty(t))),
                Background = isNext ? (Brush)FindResource("IslandCard") : Brushes.Transparent,
                // Meetings that are over turn grey instead of see-through: solid colours only.
                TimeBrush = (Brush)FindResource(past ? "TextTertiary" : "PanelForeground"),
                TitleBrush = (Brush)FindResource(past ? "TextTertiary" : "PanelForeground"),
                DetailBrush = (Brush)FindResource(past ? "TextTertiary" : "TextSecondary"),
                Dot = (Brush)FindResource(isNext ? "Accent" : "TextTertiary"),
                Decorations = past ? TextDecorations.Strikethrough : null,
                JoinVisibility = isNext && m.JoinUrl is not null ? Visibility.Visible : Visibility.Collapsed,
                Join = new Command(() => Join(m)),
            };
        }).ToList();
        FillTodayTodo();
    }

    // ---- Actions ----

    private void OnHoverStart()
    {
        _hoverLeaveTimer.Stop();
        if (_hovering)
            return;
        _hovering = true;
        // Hovering the edge tab brings back what went by unseen.
        if (_missed.Count > 0)
        {
            _notifications.AddRange(_missed);
            _missed.Clear();
        }
        PauseCountdown();
        Update();
    }

    private void OnTabClick()
    {
        if (_notifications.Count > 0 || _missed.Count > 0)
            return; // Hover already shows them; a click shouldn't jump to the hub.
        OpenHub();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Esc while a task is being edited cancels the edit (its box handles the key).
        if (!_hubOpen || (_todoEditing && e.Key == Key.Escape))
            return;
        var tabs = Enum.GetValues<HubTab>().Where(t => t != HubTab.Screenshots || ScreenshotsEnabled).ToArray();
        var step = e.Key switch
        {
            Key.Tab when Keyboard.Modifiers.HasFlag(ModifierKeys.Control) => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1,
            // In a text box the arrows move the caret instead.
            Key.Right when Keyboard.FocusedElement is not TextBox => 1,
            Key.Left when Keyboard.FocusedElement is not TextBox => -1,
            _ => 0,
        };
        if (e.Key == Key.Escape)
            CloseHub(restoreFocus: true);
        else if (step != 0)
            SelectTab(tabs[((int)_hubTab + step + tabs.Length) % tabs.Length]);
        else
            return;
        e.Handled = true;
    }

    /// <summary>Opens the hub on <paramref name="tab"/>, or on the last tab used.</summary>
    private void OpenHub(HubTab? tab = null)
    {
        if (_hiddenForFullscreen)
            return;
        RememberTab(tab ?? _hubTab);
        if (_hubOpen)
        {
            Update();
            return;
        }
        // Remember who had the keyboard, so closing the hub can hand it back and the caret
        // is where it was. A click on the island has already taken the foreground by now.
        var front = GetForegroundWindow();
        _previousWindow = front == _hwnd ? IntPtr.Zero : front;
        _hubOpen = true;
        Log.Info($"island hub opened on {_hubTab}");
        Update();
        // Take focus so Esc works and clicking elsewhere closes it.
        Activate();
    }

    private void SelectTab(HubTab tab)
    {
        if (_hubTab == tab)
            return;
        RememberTab(tab);
        Log.Info($"island hub tab {tab}");
        Update();
    }

    private void RememberTab(HubTab tab)
    {
        _hubTab = tab;
        if (_state.HubTab == tab.ToString())
            return;
        _state.HubTab = tab.ToString();
        _state.Save();
    }

    /// <param name="restoreFocus">
    /// Give the keyboard back to the window that had it before the hub opened. Only for the
    /// user closing the hub (Esc, hotkey, close button): a click on another window has
    /// already moved focus there, and Join or a full-screen app has its own idea of who is next.
    /// </param>
    private void CloseHub(bool restoreFocus = false)
    {
        if (!_hubOpen)
            return;
        _hubOpen = false;
        ClearLibrary();
        var previous = _previousWindow;
        _previousWindow = IntPtr.Zero;
        Update();
        // Still our foreground window means nobody else took it; the island stays active
        // after the hub shrinks, so without this the typing app would never get keys back.
        if (restoreFocus && previous != IntPtr.Zero && GetForegroundWindow() == _hwnd && IsWindowVisible(previous))
        {
            var restored = SetForegroundWindow(previous);
            Log.Info($"island hub closed, focus returned to the previous window: {restored}");
        }
    }

    private void OpenNotification()
    {
        if (_notifications.Count == 0)
            return;
        var n = _notifications[0];
        DismissNotification();
        n.Open?.Invoke();
    }

    private void RunAction(IslandNotification n, IslandAction action)
    {
        Log.Info($"island action: {action.Label}");
        if (_notifications.Count > 0 && _notifications[0] == n)
            DismissNotification();
        action.Run();
    }

    private void DismissNotification()
    {
        if (_notifications.Count == 0)
            return;
        _seen.Remove(_notifications[0]);
        _notifications.RemoveAt(0);
        if (_notifications.Count > 0)
            RestartCountdown();
        else
            _dismissTimer.Stop();
        Update();
    }

    /// <summary>The countdown ran out: unless the user looked at it, keep it behind the edge tab.</summary>
    private void ExpireNotification()
    {
        if (_notifications.Count == 0)
            return;
        var n = _notifications[0];
        if (!_seen.Remove(n) && !n.Transient)
            AddMissed(n);
        _notifications.RemoveAt(0);
        if (_notifications.Count > 0)
            RestartCountdown();
        else
            _dismissTimer.Stop();
        Update();
    }

    private void AddMissed(IslandNotification notification)
    {
        _missed.Add(notification);
        if (_missed.Count > MaxMissed)
            _missed.RemoveAt(0);
        Update();
    }

    private void DismissLive()
    {
        if (LiveMeeting() is IslandMeeting meeting)
        {
            _dismissedLive.Add(meeting);
            Update();
        }
    }

    private void Join(IslandMeeting? meeting)
    {
        if (meeting?.JoinUrl is not string url)
            return;
        _dismissedLive.Add(meeting);
        CloseHub();
        Update();
        if (url.EndsWith("/sample", StringComparison.Ordinal))
        {
            Log.Info($"island sample: join \"{meeting.Title}\"");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Log.Info($"island joined \"{meeting.Title}\"");
        }
        catch (Win32Exception ex)
        {
            Log.Warn($"island couldn't open the join link: {ex.Message}");
        }
    }

    private IslandMeeting? NextMeeting()
    {
        var now = DateTime.Now;
        return _meetings.FirstOrDefault(m => m.End > now);
    }

    private IslandMeeting? LiveMeeting()
    {
        var now = DateTime.Now;
        return _meetings.FirstOrDefault(m => !_dismissedLive.Contains(m) && now >= m.Start - LiveBefore && now < m.Start + LiveAfter && now < m.End);
    }

    /// <summary>Wakes up only when the meeting view next needs to change; nothing runs in between.</summary>
    private void ScheduleMeetingCheck()
    {
        _meetingTimer.Stop();
        var now = DateTime.Now;
        DateTime? due = null;
        if (_view == View.Live)
            due = now.AddSeconds(15); // Keep the countdown and ring moving.
        foreach (var m in _meetings)
        {
            foreach (var t in new[] { m.Start - LiveBefore, m.Start + LiveAfter, m.End })
            {
                if (t > now && (due is null || t < due))
                    due = t;
            }
        }
        // Midnight: yesterday's meetings no longer belong in the peek.
        var midnight = now.Date.AddDays(1);
        if (due is null || midnight < due)
            due = midnight;
        _meetingTimer.Interval = due.Value - now + TimeSpan.FromMilliseconds(50);
        _meetingTimer.Start();
    }

    // ---- The notification countdown bar ----

    private void RestartCountdown()
    {
        _dismissTimer.Stop();
        // Sticky ones (reminders) wait for the user.
        if (_hovering || _notifications.Count == 0 || _notifications[0].Sticky)
            return;
        _dismissTimer.Start();
        CountdownFill.BeginAnimation(WidthProperty, new DoubleAnimation(Countdown.Width, 0, NotificationTime));
    }

    private void PauseCountdown()
    {
        _dismissTimer.Stop();
        CountdownFill.BeginAnimation(WidthProperty, null);
        CountdownFill.Width = Countdown.Width;
    }

    private void ResumeCountdown()
    {
        if (_notifications.Count > 0)
            RestartCountdown();
    }

    // ---- Shape and motion ----

    /// <summary>
    /// Grows or shrinks the island to fit the new view while the old view fades out and
    /// the new one fades in.
    /// </summary>
    private void MorphTo(FrameworkElement next)
    {
        var previous = _shown;
        _shown = next;
        next.Visibility = Visibility.Visible;
        // The hub's lists (to-dos, screenshots) are only rebuilt in a layout pass, so measuring
        // first sees the old rows and sizes the shell for them, clipping the new ones.
        if (next == HubView)
            next.UpdateLayout();
        next.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        // The screenshot capsule floats 8 below the edge with a stroke all round; every other
        // shape hangs from the edge. Only the gap is animated, the stroke just switches.
        var floatTop = next == ScreenshotView ? FloatingGap : 0;
        Shell.BorderThickness = next == ScreenshotView ? new Thickness(1) : new Thickness(1, 0, 1, 1);
        var border = Shell.BorderThickness;
        var width = next.DesiredSize.Width + border.Left + border.Right;
        var height = next.DesiredSize.Height + border.Top + border.Bottom;

        // Same view, same size (the timer ticking, a media event): its text is already
        // updated, so don't restart the animations or resize the window.
        if (previous == next && width == _morphWidth && height == _morphHeight)
            return;
        _morphWidth = width;
        _morphHeight = height;

        // While morphing, the window is tall enough for both the old and the new shape (plus
        // the ease's overshoot); once done it shrinks to fit the new one. The compact
        // notification also needs room for its countdown bar below.
        var fitHeight = Math.Max(height + floatTop, next == CompactView ? Countdown.Margin.Top + Countdown.Height : 0);
        if (next == HubView)
            fitHeight = Math.Max(fitHeight, HubWindowHeight);
        var id = ++_morphId;
        FitWindow(Math.Max(fitHeight, Math.Max(height, Shell.ActualHeight) * 1.06 + 4 + FloatingGap));

        var grow = new BackEase { Amplitude = 0.2, EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(320 * PanelWindow.SlowMotion);
        Shell.BeginAnimation(MarginProperty, new ThicknessAnimation(new Thickness(0, floatTop, 0, 0), duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        var heightAnimation = new DoubleAnimation(height, duration) { EasingFunction = grow };
        heightAnimation.Completed += (_, _) =>
        {
            if (id == _morphId)
                FitWindow(fitHeight);
        };
        Shell.BeginAnimation(WidthProperty, new DoubleAnimation(width, duration) { EasingFunction = grow });
        Shell.BeginAnimation(HeightProperty, heightAnimation);

        if (previous == next)
            return;
        next.Opacity = 0;
        next.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180 * PanelWindow.SlowMotion))
        {
            BeginTime = TimeSpan.FromMilliseconds(80 * PanelWindow.SlowMotion),
        });
        if (previous is null)
            return;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(100 * PanelWindow.SlowMotion));
        fade.Completed += (_, _) =>
        {
            if (_shown != previous)
                previous.Visibility = Visibility.Collapsed;
        };
        previous.BeginAnimation(OpacityProperty, fade);
    }

    private bool IsTab(FrameworkElement view) => view == IdleView || view == PendingView;

    /// <summary>
    /// Fits the window's height to the island; never shorter than the edge strip. The width
    /// stays fixed (wide enough for the hub): changing it means moving the window too, and
    /// those two steps showed as a jump sideways. Height alone keeps the top edge still.
    /// </summary>
    private void FitWindow(double height)
    {
        height = Math.Ceiling(Math.Max(height, EdgeHit.Height));
        if (Height != height)
            Height = height;
    }

    /// <summary>
    /// Every shape hangs from the top edge: square top corners, rounded bottom ones. Pills
    /// are fully rounded and taller cards get a fixed radius. Content is clipped to the shape.
    /// </summary>
    private void UpdateShape()
    {
        var width = Shell.ActualWidth;
        var height = Shell.ActualHeight;
        // The screenshot capsule floats below the edge, so it is round on all four corners.
        var floating = _shown == ScreenshotView;
        var radius = height <= 60 || floating ? height / 2 : 24;
        var bottom = _shown is not null && IsTab(_shown) ? Math.Min(8, radius) : radius;
        var top = floating ? radius : 0;
        Shell.CornerRadius = new CornerRadius(top, top, bottom, bottom);
        var b = Shell.BorderThickness;
        Views.Clip = RoundedRect(Math.Max(0, width - b.Left - b.Right), Math.Max(0, height - b.Top - b.Bottom),
            Math.Max(0, top - 1), Math.Max(0, bottom - 1));
    }

    private static Geometry RoundedRect(double w, double h, double top, double bottom)
    {
        top = Math.Min(top, Math.Min(w, h) / 2);
        bottom = Math.Min(bottom, Math.Min(w, h) / 2);
        var figure = new PathFigure { StartPoint = new Point(top, 0), IsClosed = true };
        figure.Segments.Add(new LineSegment(new Point(w - top, 0), false));
        figure.Segments.Add(new ArcSegment(new Point(w, top), new Size(top, top), 0, false, SweepDirection.Clockwise, false));
        figure.Segments.Add(new LineSegment(new Point(w, h - bottom), false));
        figure.Segments.Add(new ArcSegment(new Point(w - bottom, h), new Size(bottom, bottom), 0, false, SweepDirection.Clockwise, false));
        figure.Segments.Add(new LineSegment(new Point(bottom, h), false));
        figure.Segments.Add(new ArcSegment(new Point(0, h - bottom), new Size(bottom, bottom), 0, false, SweepDirection.Clockwise, false));
        figure.Segments.Add(new LineSegment(new Point(0, top), false));
        figure.Segments.Add(new ArcSegment(new Point(top, 0), new Size(top, top), 0, false, SweepDirection.Clockwise, false));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>A ring of <paramref name="size"/> with a stroke of <paramref name="stroke"/>, filled to <paramref name="fraction"/>.</summary>
    private static Geometry Ring(double size, double stroke, double fraction) =>
        Arc(size / 2, size / 2, (size - stroke) / 2, fraction);

    /// <summary>A clockwise arc from 12 o'clock covering <paramref name="fraction"/> of the circle.</summary>
    private static Geometry Arc(double cx, double cy, double r, double fraction)
    {
        if (fraction <= 0)
            return Geometry.Empty;
        if (fraction >= 0.999)
            return new EllipseGeometry(new Point(cx, cy), r, r);
        var angle = fraction * 2 * Math.PI;
        var end = new Point(cx + r * Math.Sin(angle), cy - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = new Point(cx, cy - r) };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true));
        return new PathGeometry([figure]);
    }

    /// <summary>The source's glyph on a soft accent circle, or the sender's initials on a coloured one.</summary>
    private void SetIcon(Ellipse circle, TextBlock initials, TextBlock glyph, Border art, IslandNotification n)
    {
        art.Visibility = n.Image is null ? Visibility.Collapsed : Visibility.Visible;
        art.Background = n.Image is null ? null : new ImageBrush(n.Image) { Stretch = Stretch.UniformToFill };
        glyph.Text = n.Image is null ? n.Glyph ?? "" : "";
        initials.Visibility = n.Glyph is null && n.Image is null ? Visibility.Visible : Visibility.Collapsed;
        glyph.SetResourceReference(TextBlock.ForegroundProperty, n.Warning ? "Danger" : "Accent");
        if (n.Glyph is null && n.Image is null)
            SetAvatar(circle, initials, n.Title);
        else
            circle.SetResourceReference(Shape.FillProperty, n.Warning ? "DangerSoft" : "AccentSoft");
    }

    private void SetAvatar(Ellipse circle, TextBlock initials, string name)
    {
        // A stable colour per sender.
        Color[] palette = [Color.FromRgb(0x6B, 0x4F, 0xA8), Color.FromRgb(0x1F, 0x7A, 0x8C), Color.FromRgb(0xC4, 0x3E, 0x1C),
            Color.FromRgb(0x10, 0x7C, 0x41), Color.FromRgb(0x18, 0x5A, 0xBD), Color.FromRgb(0x8E, 0x56, 0x2E)];
        var hash = name.Aggregate(17, (h, c) => h * 31 + c);
        circle.Fill = new SolidColorBrush(palette[Math.Abs(hash % palette.Length)]);
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        initials.Text = words.Length switch
        {
            0 => "?",
            1 => words[0][..1].ToUpperInvariant(),
            _ => $"{words[0][0]}{words[^1][0]}".ToUpperInvariant(),
        };
    }

    private static string Ago(DateTime time)
    {
        var ago = DateTime.Now - time;
        return ago.TotalMinutes < 1 ? "now" : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago" : time.ToString("t");
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    // ---- Window setup and full-screen apps ----

    private void SetUpWindow()
    {
        var exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        exStyle = (exStyle | WS_EX_TOOLWINDOW) & ~(long)WS_EX_APPWINDOW;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

        // Top centre of the primary monitor's work area.
        var (area, scale) = Monitors.Primary();
        _centerX = (area.Left + (area.Right - area.Left) / 2.0) / scale;
        Top = area.Top / scale;
        Left = _centerX - Width / 2;

        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _foregroundChanged, 0, 0, WINEVENT_OUTOFCONTEXT);
        HwndSource.FromHwnd(_hwnd).AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SETTINGCHANGE && System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            Theme.Apply(this, hwnd);
            // The list rows hold the old theme's brushes; make the next fill rebuild them.
            _homeTodoShape = _homeDevicesShape = _mediaAppsShape = null;
            Update();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Steps aside while a full-screen app or presentation is in front, using the same
    /// check Windows uses to hold back its own notifications.
    /// </summary>
    private void CheckFullscreen()
    {
        var busy = SHQueryUserNotificationState(out var state) == 0
            && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;
        if (busy == _hiddenForFullscreen)
            return;
        _hiddenForFullscreen = busy;
        Log.Info($"island {(busy ? "hidden for a full-screen app" : "back")}");
        if (busy)
        {
            CloseHub();
            Hide();
        }
        else
        {
            Show();
            ShowPendingShots();
        }
    }

    /// <summary>One row of the agenda list.</summary>
    private sealed class AgendaRow
    {
        public required string Title { get; init; }
        public required string Time { get; init; }
        public required string Detail { get; init; }
        public required Brush Background { get; init; }
        public required Brush TimeBrush { get; init; }
        public required Brush TitleBrush { get; init; }
        public required Brush DetailBrush { get; init; }
        public required Brush Dot { get; init; }
        public TextDecorationCollection? Decorations { get; init; }
        public required Visibility JoinVisibility { get; init; }
        public required ICommand Join { get; init; }
    }

    private sealed class Command(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => action();
    }
}
