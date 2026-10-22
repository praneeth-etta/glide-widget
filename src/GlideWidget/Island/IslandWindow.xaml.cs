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
/// The top island: a small pill at the top of the screen that grows to show a new
/// notification, a meeting about to start, or (on demand) today's agenda. One transparent
/// window; only the island shape is drawn, so clicks elsewhere pass through.
/// </summary>
public partial class IslandWindow : Window
{
    private enum View
    {
        Idle,
        Pending,
        Peek,
        Compact,
        Expanded,
        Live,
        Agenda,
    }

    // A meeting shows as "live" from this long before its start until this long after.
    private static readonly TimeSpan LiveBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LiveAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NotificationTime = TimeSpan.FromSeconds(6);
    private const int MaxQueued = 5;
    private const int MaxMissed = 9;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _dismissTimer;
    private readonly DispatcherTimer _hoverLeaveTimer;
    private readonly DispatcherTimer _meetingTimer;
    private readonly List<IslandNotification> _notifications = [];

    // Notifications that went away on their own (or arrived during full screen) without
    // being hovered or clicked; the edge tab shows how many.
    private readonly List<IslandNotification> _missed = [];
    private readonly HashSet<IslandNotification> _seen = [];
    private readonly HashSet<IslandMeeting> _dismissedLive = [];
    private readonly WinEventDelegate _foregroundChanged;
    private IntPtr _foregroundHook;
    private IReadOnlyList<IslandMeeting> _meetings = [];
    private string? _meetingsNote;
    private FrameworkElement? _shown;
    private View _view = View.Idle;
    private bool _hovering;
    private bool _agendaOpen;
    private bool _hiddenForFullscreen;
    private double _centerX;
    private int _morphId;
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
            if (Shell.IsMouseOver || EdgeHit.IsMouseOver)
                return;
            _hovering = false;
            ResumeCountdown();
            Update();
        }, Dispatcher);
        _hoverLeaveTimer.Stop();
        // Fires only at the next moment something changes (a meeting going live, the countdown ticking).
        _meetingTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _meetingTimer.Tick += (_, _) => Update();

        Shell.MouseEnter += (_, _) => OnHoverStart();
        Shell.MouseLeave += (_, _) => _hoverLeaveTimer.Start();
        Shell.SizeChanged += (_, _) => UpdateShape();
        EdgeHit.MouseEnter += (_, _) => OnHoverStart();
        EdgeHit.MouseLeave += (_, _) => _hoverLeaveTimer.Start();
        EdgeHit.MouseLeftButtonUp += (_, _) => OnTabClick();
        IdleView.MouseLeftButtonUp += (_, _) => OnTabClick();
        PendingView.MouseLeftButtonUp += (_, _) => OnTabClick();
        PeekView.MouseLeftButtonUp += (_, _) => OpenAgenda();
        CompactView.MouseLeftButtonUp += (_, _) => OpenNotification();
        OpenButton.Click += (_, _) => OpenNotification();
        DismissButton.Click += (_, _) => DismissNotification();
        JoinButton.Click += (_, _) => Join(LiveMeeting());
        LiveView.MouseRightButtonUp += (_, _) => DismissLive();
        CloseAgendaButton.Click += (_, _) => CloseAgenda();
        Deactivated += (_, _) => CloseAgenda();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseAgenda();
                e.Handled = true;
            }
        };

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
        if (_foregroundHook != IntPtr.Zero)
            UnhookWinEvent(_foregroundHook);
        _foregroundHook = IntPtr.Zero;
        Close();
    }

    /// <summary>The top panel's hotkey: opens or closes today's agenda.</summary>
    internal void ToggleAgenda()
    {
        if (_agendaOpen)
            CloseAgenda();
        else
            OpenAgenda();
    }

    internal void ShowNotification(IslandNotification notification)
    {
        if (_hiddenForFullscreen)
        {
            // Nobody can see it now; it waits behind the edge tab.
            AddMissed(notification);
            Log.Info($"island notification held during full screen: {notification.Source}");
            return;
        }
        _notifications.Add(notification);
        if (_notifications.Count > MaxQueued)
            _notifications.RemoveAt(0);
        Log.Info($"island notification: {notification.Source}");
        if (_notifications.Count == 1 || _notifications[0] == notification)
            RestartCountdown();
        Update();
    }

    /// <summary>Today's meetings; <paramref name="note"/> explains an empty list (e.g. Outlook isn't running).</summary>
    internal void SetMeetings(IReadOnlyList<IslandMeeting> meetings, string? note = null)
    {
        _meetingsNote = note;
        _meetings = meetings.OrderBy(m => m.Start).ToList();
        _dismissedLive.RemoveWhere(m => !_meetings.Contains(m));
        Log.Info($"island has {_meetings.Count} meetings today");
        Update();
    }

    // ---- Choosing and filling the view ----

    private View Choose()
    {
        if (_agendaOpen)
            return View.Agenda;
        if (_notifications.Count > 0)
            return _hovering ? View.Expanded : View.Compact;
        if (LiveMeeting() is not null)
            return View.Live;
        if (_hovering)
            return View.Peek;
        return _missed.Count > 0 ? View.Pending : View.Idle;
    }

    private void Update()
    {
        var view = Choose();
        switch (view)
        {
            case View.Pending: PendingCount.Text = _missed.Count > MaxMissed - 1 ? $"{MaxMissed}+" : _missed.Count.ToString(); break;
            case View.Peek: FillPeek(); break;
            case View.Compact: FillCompact(); break;
            case View.Expanded: FillExpanded(); break;
            case View.Live: FillLive(); break;
            case View.Agenda: FillAgenda(); break;
        }
        Countdown.Visibility = view == View.Compact ? Visibility.Visible : Visibility.Collapsed;
        if (view != _view)
            Log.Info($"island {_view} -> {view}");
        _view = view;
        MorphTo(view switch
        {
            View.Idle => IdleView,
            View.Pending => PendingView,
            View.Peek => PeekView,
            View.Compact => CompactView,
            View.Expanded => ExpandedView,
            View.Live => LiveView,
            _ => AgendaView,
        });
        ScheduleMeetingCheck();
    }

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
        SetAvatar(CompactAvatar, CompactInitials, n.Title);
        CompactTitle.Text = n.Title;
        CompactSource.Text = $"{n.Source.Split(" · ")[0]} · {Ago(n.Time)}";
        CompactText.Text = OneLine(n.Text);
        CompactMoreText.Text = $"+{_notifications.Count - 1}";
        CompactMore.Visibility = _notifications.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillExpanded()
    {
        // Expanded means the user is looking: none of these count as missed any more.
        _seen.UnionWith(_notifications);
        var n = _notifications[0];
        SetAvatar(ExpandedAvatar, ExpandedInitials, n.Title);
        ExpandedTitle.Text = n.Title;
        ExpandedSource.Text = $"{n.Source} · {Ago(n.Time)}";
        ExpandedText.Text = n.Text;
        OpenButton.Content = $"Open in {n.Source.Split(" · ")[0]}";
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
            LiveMinutes.Text = minutes.ToString();
            LiveWhen.Text = $"Starts in {minutes} min";
        }
        else
        {
            LiveMinutes.Text = "";
            var late = (int)-left.TotalMinutes;
            LiveWhen.Text = late < 1 ? "Starting now" : $"Started {late} min ago";
        }
        LiveRing.Data = Arc(14, 14, 11, Math.Clamp(left / LiveBefore, 0, 1));
        JoinButton.Visibility = meeting.JoinUrl is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FillAgenda()
    {
        var now = DateTime.Now;
        var next = _meetings.FirstOrDefault(m => m.End > now);
        AgendaDate.Text = now.ToString("dddd, d MMMM");
        AgendaHint.Text = $"{_hotkeyText} or Esc to close";
        AgendaEmpty.Visibility = _meetings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaEmpty.Text = _meetingsNote ?? "No meetings today.";
        AgendaList.ItemsSource = _meetings.Select(m =>
        {
            var isNext = m == next;
            return new AgendaRow
            {
                Title = m.Title,
                Time = m.Start.ToString("t"),
                Detail = string.Join(" · ", new[] { $"{m.Start:t}–{m.End:t}", m.Detail }.Where(t => !string.IsNullOrEmpty(t))),
                Background = isNext ? (Brush)FindResource("ItemSelected") : Brushes.Transparent,
                TimeBrush = (Brush)FindResource(isNext ? "Accent" : "PanelForeground"),
                Dot = (Brush)FindResource(isNext ? "Accent" : "TextTertiary"),
                Opacity = m.End <= now ? 0.5 : 1,
                JoinVisibility = isNext && m.JoinUrl is not null ? Visibility.Visible : Visibility.Collapsed,
                Join = new Command(() => Join(m)),
            };
        }).ToList();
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
            return; // Hover already shows them; a click shouldn't jump to the agenda.
        OpenAgenda();
    }

    private void OpenAgenda()
    {
        if (_agendaOpen || _hiddenForFullscreen)
            return;
        _agendaOpen = true;
        Update();
        // Take focus so Esc works and clicking elsewhere closes it.
        Activate();
    }

    private void CloseAgenda()
    {
        if (!_agendaOpen)
            return;
        _agendaOpen = false;
        Update();
    }

    private void OpenNotification()
    {
        if (_notifications.Count == 0)
            return;
        var n = _notifications[0];
        DismissNotification();
        n.Open?.Invoke();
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
        if (!_seen.Remove(n))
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
        CloseAgenda();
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

    private IslandMeeting? LiveMeeting()
    {
        var now = DateTime.Now;
        return _meetings.FirstOrDefault(m => !_dismissedLive.Contains(m) && now >= m.Start - LiveBefore && now < m.Start + LiveAfter);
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
        if (_hovering)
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
        next.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        // The edge tab hangs from the top edge (no top border or gap); everything else floats.
        var tab = IsTab(next);
        Shell.BorderThickness = tab ? new Thickness(1, 0, 1, 1) : new Thickness(1);
        var drop = new ThicknessAnimation(new Thickness(0, tab ? 0 : 6, 0, 0), TimeSpan.FromMilliseconds(220 * PanelWindow.SlowMotion))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        drop.CurrentTimeInvalidated += (_, _) => UpdateShape();
        Shell.BeginAnimation(MarginProperty, drop);

        var border = Shell.BorderThickness;
        var width = next.DesiredSize.Width + border.Left + border.Right;
        var height = next.DesiredSize.Height + border.Top + border.Bottom;

        // While morphing, the window holds both the old and the new shape (plus the ease's
        // overshoot); once done it shrinks to fit the new one. The compact notification
        // also needs room for its countdown bar below.
        var fitWidth = width;
        var fitHeight = Math.Max((tab ? 0 : 6) + height, next == CompactView ? Countdown.Margin.Top + Countdown.Height : 0);
        var id = ++_morphId;
        FitWindow(Math.Max(fitWidth, Shell.ActualWidth) * 1.06 + 4,
            Math.Max(fitHeight, Shell.Margin.Top + Shell.ActualHeight) * 1.06 + 4);

        var grow = new BackEase { Amplitude = 0.2, EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(320 * PanelWindow.SlowMotion);
        var heightAnimation = new DoubleAnimation(height, duration) { EasingFunction = grow };
        heightAnimation.Completed += (_, _) =>
        {
            if (id == _morphId)
                FitWindow(fitWidth, fitHeight);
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

    /// <summary>Resizes the window around the island, keeping it centred. Never smaller than the edge strip.</summary>
    private void FitWindow(double width, double height)
    {
        width = Math.Ceiling(Math.Max(width, EdgeHit.Width));
        height = Math.Ceiling(Math.Max(height, EdgeHit.Height));
        if (Width == width && Height == height)
            return;
        Width = width;
        Height = height;
        Left = _centerX - width / 2;
    }

    /// <summary>
    /// Pills are fully rounded and taller cards get a fixed radius. The edge tab has square
    /// top corners against the screen edge; they round off as the island drops away from it.
    /// Content is clipped to the shape.
    /// </summary>
    private void UpdateShape()
    {
        var width = Shell.ActualWidth;
        var height = Shell.ActualHeight;
        var radius = height <= 60 ? height / 2 : 20;
        var bottom = _shown is not null && IsTab(_shown) ? Math.Min(8, radius * 2) : radius;
        var top = radius * Math.Clamp(Shell.Margin.Top / 6, 0, 1);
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
            CloseAgenda();
            Hide();
        }
        else
            Show();
    }

    /// <summary>One row of the agenda list.</summary>
    private sealed class AgendaRow
    {
        public required string Title { get; init; }
        public required string Time { get; init; }
        public required string Detail { get; init; }
        public required Brush Background { get; init; }
        public required Brush TimeBrush { get; init; }
        public required Brush Dot { get; init; }
        public required double Opacity { get; init; }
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
