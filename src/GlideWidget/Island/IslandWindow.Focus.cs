using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>The island's timer: glyph, live pill, side pill, the hub's Focus tab and Home section.</summary>
public partial class IslandWindow
{
    private const string TimerKey = "focus-timer";
    private const string PauseGlyph = "";
    private const string PlayGlyph = "";

    // The values each settings chip steps through, in minutes (rounds for the last).
    private static readonly int[] FocusChoices = [15, 20, 25, 30, 45, 50, 60];
    private static readonly int[] BreakChoices = [3, 5, 10, 15];
    private static readonly int[] LongBreakChoices = [10, 15, 20, 30];
    private static readonly int[] RoundChoices = [2, 3, 4, 5, 6];

    /// <summary>One of the Focus tab's settings: its choices, how to read and set it, and its - and + buttons.</summary>
    private sealed record Setting(int[] Choices, Func<double> Current, Action<int> Apply, Button Down, Button Up);

    private List<Setting> _settings = [];

    private DispatcherTimer? _tick;

    // The timeline's bars and their filled part, rebuilt only when the phases change.
    private readonly List<(FocusPhase Phase, ColumnDefinition Bar, ColumnDefinition Done, ColumnDefinition Remaining)> _timeline = [];
    private string _timelineShape = "";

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
        FocusSkipButton.Click += (_, _) => _timer.StartNext();
        _settings =
        [
            new(FocusChoices, () => _timer.FocusLength.TotalMinutes, m => _timer.FocusLength = TimeSpan.FromMinutes(m), FocusLengthDown, FocusLengthUp),
            new(BreakChoices, () => _timer.ShortBreakLength.TotalMinutes, m => _timer.ShortBreakLength = TimeSpan.FromMinutes(m), BreakLengthDown, BreakLengthUp),
            new(LongBreakChoices, () => _timer.LongBreakLength.TotalMinutes, m => _timer.LongBreakLength = TimeSpan.FromMinutes(m), LongBreakLengthDown, LongBreakLengthUp),
            new(RoundChoices, () => _timer.Rounds, r => _timer.Rounds = r, RoundsDown, RoundsUp),
        ];
        foreach (var setting in _settings)
        {
            setting.Down.Click += (_, _) => ChangeSetting(setting, -1);
            setting.Up.Click += (_, _) => ChangeSetting(setting, 1);
        }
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

        // The cycle as last set up.
        if (_state.FocusMinutes is int focus)
            _timer.FocusLength = TimeSpan.FromMinutes(focus);
        if (_state.BreakMinutes is int pause)
            _timer.ShortBreakLength = TimeSpan.FromMinutes(pause);
        if (_state.LongBreakMinutes is int longBreak)
            _timer.LongBreakLength = TimeSpan.FromMinutes(longBreak);
        if (_state.Rounds is int rounds)
            _timer.Rounds = rounds;
    }

    /// <summary>
    /// Runs the one-second tick while a timer runs, or while the hub shows a playing track's
    /// position; stops it otherwise, so nothing wakes up for nothing.
    /// </summary>
    private void UpdateTick()
    {
        var timer = _timer.IsActive && !_timer.IsPaused;
        var position = _view == View.Hub && _hubTab is HubTab.Home or HubTab.Media && SelectedSession() is { Playing: true, Duration: not null };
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
        {
            FillHomeFocus();
            FillHomeMediaTimeline();
        }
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
        var text = _timer.IsPomodoro ? $"Next: {_timer.NextName}" : "Time's up";
        IslandAction next = _timer.IsPomodoro
            ? new(_timer.Phase == FocusPhase.Focus ? "Start break" : "Start focus", _timer.StartNext, Primary: true)
            : new("Done", _timer.Stop, Primary: true);
        ShowNotification(new IslandNotification(title, "Focus · Timer", text, DateTime.Now,
            () => OpenHub(HubTab.Focus),
            Glyph: "",
            Actions: [new("+5 min", () => _timer.Add(TimeSpan.FromMinutes(5))), next],
            Sticky: true,
            Key: TimerKey,
            StayCompact: true));
    }

    private void PauseOrResume()
    {
        if (_timer.IsPaused)
            _timer.Resume();
        else
            _timer.Pause();
    }

    /// <summary>The Focus tab's play button: starts the Pomodoro cycle, or pauses and resumes.</summary>
    private void Play()
    {
        if (_timer.IsActive)
            PauseOrResume();
        else
            _timer.StartPomodoro();
    }

    private void StartTimer(TimeSpan length) => _timer.StartTimer(length);

    /// <summary>The next choice up (<paramref name="direction"/> 1) or down (-1) from <paramref name="current"/>, or null at the end of the list.</summary>
    private static int? Step(int[] choices, double current, int direction) => direction > 0
        ? choices.Where(c => c > current).Cast<int?>().FirstOrDefault()
        : choices.Where(c => c < current).Cast<int?>().LastOrDefault();

    /// <summary>Steps a setting one choice up or down, and remembers it.</summary>
    private void ChangeSetting(Setting setting, int direction)
    {
        if (Step(setting.Choices, setting.Current(), direction) is not int next)
            return;
        setting.Apply(next);
        _state.FocusMinutes = (int)_timer.FocusLength.TotalMinutes;
        _state.BreakMinutes = (int)_timer.ShortBreakLength.TotalMinutes;
        _state.LongBreakMinutes = (int)_timer.LongBreakLength.TotalMinutes;
        _state.Rounds = _timer.Rounds;
        _state.Save();
        Log.Info($"timer cycle set: {_state.FocusMinutes}/{_state.BreakMinutes}/{_state.LongBreakMinutes} min, {_state.Rounds} rounds");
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
        GlyphRing.Data = Ring(12, 2, _timer.FractionLeft);
        GlyphTime.Text = FormatLeft(_timer.Left);
        var paused = _timer.IsPaused;
        GlyphPaused.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        GlyphTimer.ToolTip = paused ? "Timer paused" : null;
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
        SideRing.Data = Ring(32, 2.5, _timer.FractionLeft);
        SideMinutes.Text = Math.Ceiling(_timer.Left.TotalMinutes).ToString("0");
        Side.ToolTip = $"{_timer.PhaseName}: {TimerDetail()}";
    }

    private void FillHomeFocus()
    {
        HomeFocusActive.Visibility = _timer.IsActive ? Visibility.Visible : Visibility.Collapsed;
        HomeFocusIdle.Visibility = _timer.IsActive ? Visibility.Collapsed : Visibility.Visible;
        if (!_timer.IsActive)
        {
            HomeFocusRound.Text = "";
            return;
        }
        HomeFocusRing.Data = Ring(40, 3, _timer.FractionLeft);
        // The time is the big line; the round sits in the card's header.
        HomeFocusTitle.Text = FormatLeft(_timer.Left);
        HomeFocusWhen.Text = _timer.IsPaused ? "paused" : _timer.IsPomodoro ? $"left in {_timer.PhaseName.ToLowerInvariant()}" : $"left · {_timer.PhaseName.ToLowerInvariant()}";
        HomeFocusRound.Text = _timer.IsPomodoro ? $"Round {_timer.Round} of {Math.Max(_timer.Rounds, _timer.Round)}" : "";
        HomeFocusPauseButton.Content = _timer.IsPaused ? PlayGlyph : PauseGlyph;
        HomeFocusPauseButton.ToolTip = _timer.IsPaused ? "Resume" : "Pause";
    }

    private void FillFocusTab()
    {
        var now = DateTime.Now;
        var active = _timer.IsActive;
        var paused = _timer.IsPaused ? " · paused" : "";
        if (!active)
        {
            FocusTime.Text = FormatLeft(_timer.FocusLength);
            FocusPhaseText.Text = $"Pomodoro · {_timer.Rounds} rounds, ends about {now + CycleLength():t}";
        }
        else if (_timer.IsPomodoro)
        {
            FocusTime.Text = FormatLeft(_timer.Left);
            FocusPhaseText.Text = $"{_timer.PhaseName} · round {_timer.Round} of {Math.Max(_timer.Rounds, _timer.Round)}{paused}";
        }
        else
        {
            FocusTime.Text = FormatLeft(_timer.Left);
            FocusPhaseText.Text = $"left · {FormatMinutes(_timer.Length)} timer{paused}";
        }
        FocusPlayButton.Content = active && !_timer.IsPaused ? PauseGlyph : PlayGlyph;
        FocusPlayButton.ToolTip = !active ? "Start the cycle" : _timer.IsPaused ? "Resume" : "Pause";
        FocusStopButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        FillTimeline(now);

        // What comes next, or (idle) a plain timer instead.
        FocusQuickStart.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        FocusNextRow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        var phaseEnd = now + _timer.Left;
        var toBreak = _timer.Phase == FocusPhase.Focus;
        FocusNextText.Text = _timer.Phase switch
        {
            FocusPhase.Focus when _timer.Round >= _timer.Rounds => $"Next: {_timer.LongBreakLength.TotalMinutes:0} min long break at {phaseEnd:t}",
            FocusPhase.Focus => $"Next: {_timer.ShortBreakLength.TotalMinutes:0} min break at {phaseEnd:t}",
            FocusPhase.ShortBreak => $"Next: round {_timer.Round + 1} focus at {phaseEnd:t}",
            FocusPhase.LongBreak => $"Next: a new cycle at {phaseEnd:t}",
            _ => $"Ends at {phaseEnd:t}",
        };
        FocusSkipButton.Content = toBreak ? "Skip to break" : "Skip to focus";
        FocusSkipButton.Visibility = _timer.IsPomodoro ? Visibility.Visible : Visibility.Collapsed;

        FocusLengthValue.Text = $"{_timer.FocusLength.TotalMinutes:0} min";
        BreakLengthValue.Text = $"{_timer.ShortBreakLength.TotalMinutes:0} min";
        LongBreakLengthValue.Text = $"{_timer.LongBreakLength.TotalMinutes:0} min";
        RoundsValue.Text = _timer.Rounds.ToString();
        foreach (var setting in _settings)
        {
            var current = setting.Current();
            setting.Down.IsEnabled = Step(setting.Choices, current, -1) is not null;
            setting.Up.IsEnabled = Step(setting.Choices, current, 1) is not null;
        }
    }

    /// <summary>The phases of the cycle in order (a plain timer is one phase), with their lengths.</summary>
    private List<(FocusPhase Phase, TimeSpan Length)> CyclePhases()
    {
        if (_timer.IsActive && !_timer.IsPomodoro)
            return [(FocusPhase.Timer, _timer.Length)];
        var phases = new List<(FocusPhase, TimeSpan)>();
        var rounds = Math.Max(_timer.Rounds, _timer.Round);
        for (var round = 1; round <= rounds; round++)
        {
            var phase = round < rounds ? FocusPhase.ShortBreak : FocusPhase.LongBreak;
            // The running phase counts with its actual length (extended with +5 min, say).
            phases.Add((FocusPhase.Focus, IsCurrent(FocusPhase.Focus, round) ? _timer.Length : _timer.FocusLength));
            phases.Add((phase, IsCurrent(phase, round) ? _timer.Length : _timer.LengthOf(phase)));
        }
        return phases;
    }

    private bool IsCurrent(FocusPhase phase, int round) =>
        _timer.IsActive && _timer.Phase == phase && (_timer.Round == round || phase == FocusPhase.LongBreak);

    /// <summary>Where the running phase is in <see cref="CyclePhases"/>; -1 when idle.</summary>
    private int CurrentIndex(int count) => !_timer.IsActive ? -1 : _timer.Phase switch
    {
        FocusPhase.Timer => 0,
        FocusPhase.Focus => (_timer.Round - 1) * 2,
        FocusPhase.ShortBreak => (_timer.Round - 1) * 2 + 1,
        _ => count - 1,
    };

    private TimeSpan CycleLength() => CyclePhases().Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Length);

    /// <summary>The bars, how full each is, and the times under them; worked out from now, so pauses shift them.</summary>
    private void FillTimeline(DateTime now)
    {
        var phases = CyclePhases();
        var shape = string.Join(",", phases.Select(p => p.Phase));
        if (shape != _timelineShape)
            BuildTimeline(phases);
        var current = CurrentIndex(phases.Count);

        // The running phase started this long ago; the ones before it, back from there.
        var currentStart = current < 0 ? now : now - (_timer.Length - _timer.Left);
        var start = currentStart - phases.Take(Math.Max(current, 0)).Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Length);
        var at = start;
        DateTime? longBreak = null;
        for (var i = 0; i < phases.Count; i++)
        {
            var (phase, length) = phases[i];
            var done = i < current ? 1 : i > current ? 0 : 1 - _timer.FractionLeft;
            var (_, bar, doneColumn, rest) = _timeline[i];
            bar.Width = new GridLength(length.TotalMinutes, GridUnitType.Star);
            doneColumn.Width = new GridLength(done, GridUnitType.Star);
            rest.Width = new GridLength(1 - done, GridUnitType.Star);
            if (phase == FocusPhase.LongBreak)
                longBreak = at;
            at += i == current ? _timer.Length : length;
        }
        FocusStartText.Text = start.ToString("t");
        FocusLongText.Text = longBreak is DateTime t ? $"Long break {t:t}" : "";
        FocusEndText.Text = at.ToString("t");
    }

    private void BuildTimeline(List<(FocusPhase Phase, TimeSpan Length)> phases)
    {
        _timelineShape = string.Join(",", phases.Select(p => p.Phase));
        FocusTimeline.Children.Clear();
        FocusTimeline.ColumnDefinitions.Clear();
        _timeline.Clear();
        for (var i = 0; i < phases.Count; i++)
        {
            var isBreak = phases[i].Phase is FocusPhase.ShortBreak or FocusPhase.LongBreak;
            var bar = new ColumnDefinition();
            FocusTimeline.ColumnDefinitions.Add(bar);

            // A rounded bar holding two columns: the done part filled, the rest the track.
            // Breaks are shorter than focus blocks and need no colour of their own.
            var segment = new Grid
            {
                Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                Height = isBreak ? 14 : 24,
                VerticalAlignment = VerticalAlignment.Center,
            };
            segment.SetResourceReference(Panel.BackgroundProperty, isBreak ? "IslandTrack" : "IslandChip");
            var done = new ColumnDefinition();
            var rest = new ColumnDefinition();
            segment.ColumnDefinitions.Add(done);
            segment.ColumnDefinitions.Add(rest);
            var fill = new Border();
            fill.SetResourceReference(Border.BackgroundProperty, "Accent");
            segment.Children.Add(fill);
            var corner = isBreak ? 5 : 6;
            segment.SizeChanged += (_, e) => segment.Clip = new RectangleGeometry(new Rect(e.NewSize), corner, corner);
            Grid.SetColumn(segment, i);
            FocusTimeline.Children.Add(segment);
            _timeline.Add((phases[i].Phase, bar, done, rest));
        }
    }

    /// <summary>"18:42 left · round 2 of 4", with "paused" when it is.</summary>
    private string TimerDetail()
    {
        var parts = new List<string> { _timer.IsPaused ? $"{FormatLeft(_timer.Left)} left, paused" : $"{FormatLeft(_timer.Left)} left" };
        if (_timer.IsPomodoro)
            parts.Add($"round {_timer.Round} of {Math.Max(_timer.Rounds, _timer.Round)}");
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
