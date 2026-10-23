using System.Windows.Threading;

namespace GlideWidget.Island;

internal enum FocusPhase
{
    /// <summary>A plain countdown, not part of a Pomodoro cycle.</summary>
    Timer,
    Focus,
    ShortBreak,
    LongBreak,
}

/// <summary>
/// A countdown timer and Pomodoro cycle (by default 25 min focus, 5 min break, a long
/// break of 15 after round 4). Wakes up only when a phase ends; whoever shows the time
/// left asks for it. Changing the lengths affects the phases still to come.
/// </summary>
internal sealed class FocusTimer
{
    public TimeSpan FocusLength { get; set; } = TimeSpan.FromMinutes(25);
    public TimeSpan ShortBreakLength { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan LongBreakLength { get; set; } = TimeSpan.FromMinutes(15);
    public int Rounds { get; set; } = 4;

    private readonly DispatcherTimer _end;
    private DateTime _endsAt;
    private TimeSpan _pausedLeft;

    public FocusTimer(Dispatcher dispatcher)
    {
        _end = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
        _end.Tick += (_, _) => Finish();
    }

    /// <summary>Something changed: started, paused, extended, stopped or finished.</summary>
    public event Action? Changed;

    /// <summary>A phase ran out (the timer is no longer active; <see cref="Phase"/> says which one).</summary>
    public event Action? Finished;

    /// <summary>The length of a Pomodoro phase as currently set.</summary>
    public TimeSpan LengthOf(FocusPhase phase) => phase switch
    {
        FocusPhase.Focus => FocusLength,
        FocusPhase.ShortBreak => ShortBreakLength,
        FocusPhase.LongBreak => LongBreakLength,
        _ => Length,
    };

    public FocusPhase Phase { get; private set; }

    /// <summary>The Pomodoro round, 1 to <see cref="Rounds"/>; 0 for a plain timer.</summary>
    public int Round { get; private set; }

    public TimeSpan Length { get; private set; }

    /// <summary>Running or paused.</summary>
    public bool IsActive { get; private set; }

    public bool IsPaused { get; private set; }

    public bool IsPomodoro => Phase != FocusPhase.Timer;

    public TimeSpan Left => !IsActive ? TimeSpan.Zero
        : IsPaused ? _pausedLeft
        : _endsAt - DateTime.Now is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    /// <summary>How much of the phase is left, 1 at the start down to 0.</summary>
    public double FractionLeft => Length > TimeSpan.Zero ? Math.Clamp(Left / Length, 0, 1) : 0;

    public string PhaseName => Phase switch
    {
        FocusPhase.Focus => "Focus",
        FocusPhase.ShortBreak => "Break",
        FocusPhase.LongBreak => "Long break",
        _ => "Timer",
    };

    /// <summary>What <see cref="StartNext"/> starts after the current (or just finished) phase.</summary>
    public string NextName => Phase switch
    {
        FocusPhase.Focus when Round >= Rounds => $"{LongBreakLength.TotalMinutes:0} min break",
        FocusPhase.Focus => $"{ShortBreakLength.TotalMinutes:0} min break",
        FocusPhase.ShortBreak => $"round {Round + 1} of {Rounds}",
        FocusPhase.LongBreak => $"round 1 of {Rounds}",
        _ => "",
    };

    public void StartTimer(TimeSpan length)
    {
        Phase = FocusPhase.Timer;
        Round = 0;
        Begin(length);
    }

    public void StartPomodoro()
    {
        Phase = FocusPhase.Focus;
        Round = 1;
        Begin(FocusLength);
    }

    /// <summary>The Pomodoro phase after the current one: focus, then a break, then the next round.</summary>
    public void StartNext()
    {
        // A round past the cycle (fewer rounds set meanwhile) goes straight to the long break.
        if (Phase == FocusPhase.Focus && Round > Rounds)
            Round = Rounds;
        switch (Phase)
        {
            case FocusPhase.Focus:
                Phase = Round >= Rounds ? FocusPhase.LongBreak : FocusPhase.ShortBreak;
                Begin(Phase == FocusPhase.LongBreak ? LongBreakLength : ShortBreakLength);
                break;
            case FocusPhase.ShortBreak or FocusPhase.LongBreak:
                Round = Phase == FocusPhase.LongBreak ? 1 : Round + 1;
                Phase = FocusPhase.Focus;
                Begin(FocusLength);
                break;
        }
    }

    /// <summary>More time: extends a running phase, or restarts a finished one with just this much.</summary>
    public void Add(TimeSpan extra)
    {
        if (!IsActive)
        {
            Begin(extra);
            return;
        }
        Length += extra;
        if (IsPaused)
            _pausedLeft += extra;
        else
            Schedule(_endsAt + extra);
        Log.Info($"timer +{extra.TotalMinutes:0} min");
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!IsActive || IsPaused)
            return;
        _pausedLeft = Left;
        IsPaused = true;
        _end.Stop();
        Log.Info("timer paused");
        Changed?.Invoke();
    }

    public void Resume()
    {
        if (!IsActive || !IsPaused)
            return;
        IsPaused = false;
        Schedule(DateTime.Now + _pausedLeft);
        Log.Info("timer resumed");
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (!IsActive && Phase == FocusPhase.Timer)
            return;
        _end.Stop();
        IsActive = false;
        IsPaused = false;
        Phase = FocusPhase.Timer;
        Round = 0;
        Log.Info("timer stopped");
        Changed?.Invoke();
    }

    /// <summary>Stops waking up for good, without raising events: the island is closing.</summary>
    public void Shutdown() => _end.Stop();

    private void Begin(TimeSpan length)
    {
        Length = length;
        IsActive = true;
        IsPaused = false;
        Schedule(DateTime.Now + length);
        Log.Info($"timer started: {PhaseName}, {length.TotalMinutes:0.#} min{(Round > 0 ? $", round {Round}" : "")}");
        Changed?.Invoke();
    }

    private void Schedule(DateTime endsAt)
    {
        _endsAt = endsAt;
        _end.Stop();
        _end.Interval = endsAt - DateTime.Now is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        _end.Start();
    }

    private void Finish()
    {
        _end.Stop();
        if (!IsActive)
            return;
        IsActive = false;
        Log.Info($"timer finished: {PhaseName}");
        Changed?.Invoke();
        Finished?.Invoke();
    }
}
