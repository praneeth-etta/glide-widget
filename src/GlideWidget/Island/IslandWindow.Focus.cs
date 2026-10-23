using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>The island's timer: glyph, live pill, side pill, the hub's Focus tab and Home section.</summary>
public partial class IslandWindow
{
    private const string TimerKey = "focus-timer";
    private const string PauseGlyph = "";
    private const string PlayGlyph = "";

    private DispatcherTimer? _tick;
    private bool _pomodoroMode = true;
    private TimeSpan _lastLength = TimeSpan.FromMinutes(25);
    private readonly List<Ellipse> _focusDots = [];

    private void SetUpFocus()
    {
        // Ticks once a second, only while a time is moving on screen (see UpdateTick).
        _tick = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => OnTick(), Dispatcher);
        _tick.Stop();
        _timer.Changed += () =>
        {
            if (_timer.IsActive)
                Withdraw(TimerKey);
            Update();
        };
        _timer.Finished += OnTimerFinished;

        TimerPauseButton.Click += (_, _) => PauseOrResume();
        TimerStopButton.Click += (_, _) => _timer.Stop();
        HomeFocusPauseButton.Click += (_, _) => PauseOrResume();
        HomeFocusStopButton.Click += (_, _) => _timer.Stop();
        HomeFocusActive.MouseLeftButtonUp += (_, _) => SelectTab(HubTab.Focus);
        FocusPlayButton.Click += (_, _) => Play();
        FocusStopButton.Click += (_, _) => _timer.Stop();
        FocusAdd1Button.Click += (_, _) => AddTime(1);
        FocusAdd5Button.Click += (_, _) => AddTime(5);
        TimerModeButton.Click += (_, _) => SetMode(pomodoro: false);
        PomodoroModeButton.Click += (_, _) => SetMode(pomodoro: true);
        HomeQuickStart.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnQuickStart));
        FocusQuickStart.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnQuickStart));
        CustomMinutes.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            if (double.TryParse(CustomMinutes.Text, out var minutes) && minutes is > 0 and <= 600)
            {
                StartTimer(TimeSpan.FromMinutes(minutes));
                CustomMinutes.Text = "";
            }
            e.Handled = true;
        };

        for (var i = 0; i < FocusTimer.Rounds; i++)
        {
            var dot = new Ellipse { Width = 10, Height = 10, Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0) };
            _focusDots.Add(dot);
            FocusDots.Children.Add(dot);
        }
    }

    /// <summary>
    /// Runs the one-second tick while a timer runs, or while the hub shows a playing track's
    /// position; stops it otherwise, so nothing wakes up for nothing.
    /// </summary>
    private void UpdateTick()
    {
        var timer = _timer.IsActive && !_timer.IsPaused;
        var position = _view == View.Hub && _hubTab == HubTab.Media && SelectedSession() is { Playing: true, Duration: not null };
        if (timer || position)
            _tick!.Start();
        else
            _tick!.Stop();
    }

    private void OnTick()
    {
        // The glyph and pills can change width (9:59 to 10:00), so let them re-fit; the hub
        // only needs its moving parts refreshed, not its lists rebuilt.
        if (_view is View.Glyph or View.Timer or View.Media or View.Live)
            Update();
        else if (_view == View.Hub && _hubTab == HubTab.Focus)
            FillFocusTab();
        else if (_view == View.Hub && _hubTab == HubTab.Home)
            FillHomeFocus();
        else if (_view == View.Hub && _hubTab == HubTab.Media)
            FillMediaTimeline();
        UpdateTick();
    }

    private void OnTimerFinished()
    {
        SystemSounds.Asterisk.Play();
        var title = _timer.Phase switch
        {
            FocusPhase.Focus => "Focus session done",
            FocusPhase.Timer => $"{FormatMinutes(_timer.Length)} timer done",
            _ => "Break over",
        };
        var text = _timer.IsPomodoro ? $"Round {_timer.Round} of {FocusTimer.Rounds} · next: {_timer.NextName}" : "Time's up";
        IslandAction next = _timer.IsPomodoro
            ? new(_timer.Phase == FocusPhase.Focus ? "Start break" : "Start focus", _timer.StartNext, Primary: true)
            : new("Done", _timer.Stop, Primary: true);
        ShowNotification(new IslandNotification(title, "Focus · Timer", text, DateTime.Now,
            () => OpenHub(HubTab.Focus),
            Glyph: "",
            Actions: [new("+5 min", () => _timer.Add(TimeSpan.FromMinutes(5))), next],
            Sticky: true,
            Key: TimerKey));
    }

    private void PauseOrResume()
    {
        if (_timer.IsPaused)
            _timer.Resume();
        else
            _timer.Pause();
    }

    private void Play()
    {
        if (_timer.IsActive)
            PauseOrResume();
        else if (_pomodoroMode)
            _timer.StartPomodoro();
        else
            StartTimer(_lastLength);
    }

    private void StartTimer(TimeSpan length)
    {
        _lastLength = length;
        _timer.StartTimer(length);
    }

    private void AddTime(int minutes)
    {
        if (_timer.IsActive)
            _timer.Add(TimeSpan.FromMinutes(minutes));
        else
            StartTimer(TimeSpan.FromMinutes(minutes));
    }

    private void SetMode(bool pomodoro)
    {
        // A running timer keeps its mode; the choice is for the next start.
        if (_timer.IsActive || _pomodoroMode == pomodoro)
            return;
        _pomodoroMode = pomodoro;
        Update();
    }

    private void OnQuickStart(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string tag })
            return;
        if (tag == "pomodoro")
            _timer.StartPomodoro();
        else
            StartTimer(TimeSpan.FromMinutes(double.Parse(tag)));
    }

    // ---- Filling the timer's views ----

    private void FillGlyph()
    {
        var timer = _timer.IsActive;
        var music = MusicLive();
        var pending = _missed.Count > 0;
        GlyphTimer.Visibility = timer ? Visibility.Visible : Visibility.Collapsed;
        GlyphRing.Data = Ring(14, 2, _timer.FractionLeft);
        GlyphTime.Text = _timer.IsPaused ? $"{FormatLeft(_timer.Left)} ‖" : FormatLeft(_timer.Left);
        GlyphMusic.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        foreach (Shape bar in GlyphMusic.Children)
            bar.SetResourceReference(Shape.FillProperty, _media.AnyPlaying ? "Accent" : "TextTertiary");
        GlyphMusicSeparator.Visibility = timer && music ? Visibility.Visible : Visibility.Collapsed;
        GlyphPending.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        GlyphCount.Text = MissedCount();
        GlyphSeparator.Visibility = pending && (timer || music) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillTimer()
    {
        TimerRing.Data = Ring(28, 2.5, _timer.FractionLeft);
        TimerTitle.Text = _timer.PhaseName;
        TimerWhen.Text = TimerDetail();
        TimerPauseButton.Content = _timer.IsPaused ? PlayGlyph : PauseGlyph;
        TimerPauseButton.ToolTip = _timer.IsPaused ? "Resume" : "Pause";
    }

    private void FillSideTimer()
    {
        SideRing.Data = Ring(30, 3, _timer.FractionLeft);
        SideMinutes.Text = Math.Ceiling(_timer.Left.TotalMinutes).ToString("0");
        Side.ToolTip = $"{_timer.PhaseName}: {TimerDetail()}";
    }

    private void FillHomeFocus()
    {
        HomeFocusActive.Visibility = _timer.IsActive ? Visibility.Visible : Visibility.Collapsed;
        HomeFocusIdle.Visibility = _timer.IsActive ? Visibility.Collapsed : Visibility.Visible;
        if (!_timer.IsActive)
            return;
        HomeFocusRing.Data = Ring(44, 4, _timer.FractionLeft);
        HomeFocusMinutes.Text = Math.Ceiling(_timer.Left.TotalMinutes).ToString("0");
        HomeFocusTitle.Text = _timer.PhaseName;
        HomeFocusWhen.Text = TimerDetail();
        HomeFocusPauseButton.Content = _timer.IsPaused ? PlayGlyph : PauseGlyph;
        HomeFocusPauseButton.ToolTip = _timer.IsPaused ? "Resume" : "Pause";
    }

    private void FillFocusTab()
    {
        var pomodoro = _timer.IsActive ? _timer.IsPomodoro : _pomodoroMode;
        SelectButton(TimerModeButton, !pomodoro);
        SelectButton(PomodoroModeButton, pomodoro);
        if (_timer.IsActive)
        {
            FocusRing.Data = Ring(168, 8, _timer.FractionLeft);
            FocusTime.Text = FormatLeft(_timer.Left);
            FocusPhaseText.Text = _timer.IsPaused ? $"{_timer.PhaseName} · paused" : _timer.PhaseName;
            FocusRoundText.Text = pomodoro
                ? $"Round {_timer.Round} of {FocusTimer.Rounds} · long break after round {FocusTimer.Rounds}"
                : $"{FormatMinutes(_timer.Length)} timer";
        }
        else
        {
            var length = pomodoro ? FocusTimer.FocusLength : _lastLength;
            FocusRing.Data = Ring(168, 8, 1);
            FocusTime.Text = FormatLeft(length);
            FocusPhaseText.Text = "Ready";
            FocusRoundText.Text = pomodoro
                ? $"{FocusTimer.FocusLength.TotalMinutes:0} min focus, {FocusTimer.ShortBreakLength.TotalMinutes:0} min break · long break after {FocusTimer.Rounds} rounds"
                : "Press play, or pick a length below";
        }
        FocusPlayButton.Content = _timer.IsActive && !_timer.IsPaused ? PauseGlyph : PlayGlyph;
        FocusPlayButton.ToolTip = !_timer.IsActive ? "Start" : _timer.IsPaused ? "Resume" : "Pause";
        FocusStopButton.Visibility = _timer.IsActive ? Visibility.Visible : Visibility.Hidden;
        FocusDots.Visibility = pomodoro ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < _focusDots.Count; i++)
            _focusDots[i].SetResourceReference(Shape.FillProperty, i < _timer.Round ? "Accent" : "IslandTrack");
    }

    /// <summary>"18:42 left · round 2 of 4", with "paused" when it is.</summary>
    private string TimerDetail()
    {
        var parts = new List<string> { _timer.IsPaused ? $"{FormatLeft(_timer.Left)} left, paused" : $"{FormatLeft(_timer.Left)} left" };
        if (_timer.IsPomodoro)
            parts.Add($"round {_timer.Round} of {FocusTimer.Rounds}");
        return string.Join(" · ", parts);
    }

    /// <summary>"18:42", or "1:05:00" from an hour; seconds round up so it never shows 0:00 early.</summary>
    private static string FormatLeft(TimeSpan left)
    {
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private static string FormatMinutes(TimeSpan length) =>
        length.TotalMinutes >= 60 && length.TotalMinutes % 60 == 0 ? $"{length.TotalHours:0} h" : $"{length.TotalMinutes:0.#} min";
}
