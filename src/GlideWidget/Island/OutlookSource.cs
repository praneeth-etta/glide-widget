using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Outlook = Microsoft.Office.Interop.Outlook;

namespace GlideWidget.Island;

/// <summary>
/// Today's meetings, new mail and reminders from classic Outlook, through its COM object
/// model (no sign-in or permission needed). Attaches only to an Outlook that's already
/// running, never starts one. All Outlook calls run on a thread of their own, so a busy
/// Outlook can't freeze the panels; results are handed to the UI thread.
/// </summary>
internal sealed partial class OutlookSource : IDisposable
{
    // While Outlook isn't running, look for it this often (a cheap process lookup).
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);

    // Calendar changes come in bursts (a sync, a recurring series); reload once they settle.
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromSeconds(2);

    private readonly Dispatcher _ui;
    private readonly Thread _thread;
    private Dispatcher? _com;
    private DispatcherTimer? _retryTimer;
    private DispatcherTimer? _reloadTimer;
    private DispatcherTimer? _midnightTimer;

    private Outlook.Application? _app;
    private Outlook.NameSpace? _ns;

    // Calendar and inbox Items collections must stay referenced, or their change events stop firing.
    private readonly List<Outlook.Items> _calendars = [];
    private readonly List<Outlook.Items> _inboxes = [];

    // Mail shown in the island (by EntryID) and not yet read, so one read in Outlook can be taken back.
    private readonly HashSet<string> _shownMail = new(StringComparer.OrdinalIgnoreCase);
    private Outlook.Reminders? _reminders;

    // Reminders shown in the island (by item EntryID), so one handled in Outlook can be taken back.
    private readonly HashSet<string> _shownReminders = [];

    /// <summary>Today's meetings (on the UI thread), and a note for when there are none to show.</summary>
    public event Action<IReadOnlyList<IslandMeeting>, string?>? MeetingsChanged;

    /// <summary>New mail or a reminder (on the UI thread).</summary>
    public event Action<IslandNotification>? Notified;

    /// <summary>A notification's <see cref="IslandNotification.Key"/> that no longer applies (on the UI thread).</summary>
    public event Action<string>? Withdrawn;

    public OutlookSource(Dispatcher ui)
    {
        _ui = ui;
        _thread = new Thread(Run) { IsBackground = true, Name = "outlook" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start() => _thread.Start();

    public void Dispose() => _com?.BeginInvoke(() =>
    {
        Disconnect(report: false);
        _com.InvokeShutdown();
    });

    private void Run()
    {
        _com = Dispatcher.CurrentDispatcher;
        _retryTimer = new DispatcherTimer(RetryInterval, DispatcherPriority.Background, (_, _) => TryConnect(), _com);
        _retryTimer.Stop();
        _reloadTimer = new DispatcherTimer(ReloadDelay, DispatcherPriority.Background, (_, _) =>
        {
            _reloadTimer!.Stop();
            LoadMeetings();
        }, _com);
        _reloadTimer.Stop();
        _midnightTimer = new DispatcherTimer(DispatcherPriority.Background, _com);
        _midnightTimer.Tick += (_, _) => LoadMeetings();

        _com.BeginInvoke(TryConnect);
        // Pumps messages, which is also how Outlook's events reach this thread.
        Dispatcher.Run();
    }

    private void TryConnect()
    {
        _retryTimer!.Stop();
        if (Process.GetProcessesByName("OUTLOOK").Length == 0)
        {
            Report([], "Start Outlook to see today's meetings.");
            _retryTimer.Start();
            return;
        }
        try
        {
            // Outlook is single-instance, so this attaches to the running one.
            _app = new Outlook.Application();
            _ns = _app.GetNamespace("MAPI");
            var events = (Outlook.ApplicationEvents_11_Event)_app;
            events.NewMailEx += OnNewMail;
            events.Reminder += OnReminder;
            // Snoozed or dismissed in Outlook's own reminder window: the island's copy goes too.
            _reminders = _app.Reminders;
            var reminderEvents = (Outlook.ReminderCollectionEvents_Event)_reminders;
            reminderEvents.ReminderChange += _ => CheckShownReminders();
            reminderEvents.ReminderRemove += CheckShownReminders;
            reminderEvents.Snooze += _ => CheckShownReminders();
            events.Quit += () => _com!.BeginInvoke(() =>
            {
                Log.Info("outlook closed");
                Disconnect(report: true);
            });

            foreach (Outlook.Store store in _ns.Stores)
            {
                try
                {
                    var items = store.GetDefaultFolder(Outlook.OlDefaultFolders.olFolderCalendar).Items;
                    items.ItemAdd += _ => ScheduleReload();
                    items.ItemChange += _ => ScheduleReload();
                    items.ItemRemove += ScheduleReload;
                    _calendars.Add(items);
                }
                catch (COMException)
                {
                    // Not every store has a calendar (archives, shared mailboxes).
                }
                try
                {
                    var inbox = store.GetDefaultFolder(Outlook.OlDefaultFolders.olFolderInbox).Items;
                    inbox.ItemChange += OnInboxItemChange;
                    _inboxes.Add(inbox);
                }
                catch (COMException)
                {
                    // Nor an inbox.
                }
            }
            Log.Info($"outlook {_app.Version} connected, {_calendars.Count} calendars");
            LoadMeetings();
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't connect: 0x{ex.HResult:X8} {ex.Message}");
            Disconnect(report: true);
        }
    }

    /// <summary>Drops every Outlook object and, unless shutting down, waits for Outlook to come back.</summary>
    private void Disconnect(bool report)
    {
        _calendars.Clear();
        _inboxes.Clear();
        _shownMail.Clear();
        _reminders = null;
        foreach (var id in _shownReminders)
            Withdraw(ReminderKey(id));
        _shownReminders.Clear();
        _ns = null;
        _app = null;
        _reloadTimer?.Stop();
        _midnightTimer?.Stop();
        // Let the COM wrappers go now, so Outlook can close cleanly.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (!report)
            return;
        Report([], "Start Outlook to see today's meetings.");
        _retryTimer?.Start();
    }

    private void ScheduleReload() => _com?.BeginInvoke(() =>
    {
        _reloadTimer!.Stop();
        _reloadTimer.Start();
    });

    // ---- Meetings ----

    private void LoadMeetings()
    {
        if (_ns is null)
            return;
        var clock = Stopwatch.StartNew();
        var today = DateTime.Today;
        // Restrict takes dates in the Windows short date/time format ("g"), not US format.
        var filter = $"[Start] < '{today.AddDays(1):g}' AND [End] > '{today:g}'";
        var meetings = new Dictionary<(string, DateTime), IslandMeeting>();
        try
        {
            foreach (var calendar in _calendars)
            {
                calendar.IncludeRecurrences = true;
                calendar.Sort("[Start]");
                var found = calendar.Restrict(filter);
                try
                {
                    // GetFirst/GetNext instead of foreach, which leaves an enumerator open in
                    // Outlook; Count isn't usable once recurrences are included.
                    for (object? item = found.GetFirst(); item is not null; item = found.GetNext())
                    {
                        try
                        {
                            if (item is Outlook.AppointmentItem a && Shown(a))
                            {
                                // The same meeting can be in two of the user's mailboxes.
                                meetings.TryAdd((a.Subject ?? "", a.Start), ToMeeting(a));
                            }
                        }
                        finally
                        {
                            Release(item);
                        }
                    }
                }
                finally
                {
                    Release(found);
                }
            }
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't read the calendar: 0x{ex.HResult:X8} {ex.Message}");
            Disconnect(report: true);
            return;
        }
        Log.Info($"outlook: {meetings.Count} meetings today ({clock.ElapsedMilliseconds} ms)");
        Report(meetings.Values.OrderBy(m => m.Start).ToList(), null);

        _midnightTimer!.Stop();
        _midnightTimer.Interval = DateTime.Today.AddDays(1) - DateTime.Now + TimeSpan.FromSeconds(5);
        _midnightTimer.Start();
    }

    // All-day events, cancelled meetings and declined ones don't belong in a countdown.
    private static bool Shown(Outlook.AppointmentItem a) =>
        !a.AllDayEvent
        && a.MeetingStatus is not (Outlook.OlMeetingStatus.olMeetingCanceled or Outlook.OlMeetingStatus.olMeetingReceivedAndCanceled)
        && a.ResponseStatus != Outlook.OlResponseStatus.olResponseDeclined;

    private static IslandMeeting ToMeeting(Outlook.AppointmentItem a)
    {
        string? join = null;
        try
        {
            join = JoinLink().Match(a.Body ?? "") is { Success: true } match ? match.Value : null;
        }
        catch (COMException)
        {
            // The body can be blocked by Outlook's programmatic-access protection.
        }
        var location = a.Location?.Trim();
        if (location?.Contains("Microsoft Teams", StringComparison.OrdinalIgnoreCase) == true)
            location = "Teams";
        var detail = string.IsNullOrEmpty(location) ? a.Organizer : location;
        return new IslandMeeting(a.Subject ?? "(no subject)", a.Start, a.End, detail, join);
    }

    [GeneratedRegex(@"https://teams\.microsoft\.com/(l/meetup-join|meet)/[^\s<>""]+")]
    private static partial Regex JoinLink();

    // ---- New mail and reminders ----

    private void OnNewMail(string entryIds)
    {
        foreach (var id in entryIds.Split(','))
        {
            object? item = null;
            object? parent = null;
            Outlook.Store? store = null;
            try
            {
                item = _ns?.GetItemFromID(id);
                if (item is not Outlook.MailItem mail)
                    continue;
                parent = mail.Parent;
                store = (parent as Outlook.MAPIFolder)?.Store;
                var mailbox = store?.DisplayName;
                var preview = FirstLine(mail.Body);
                var text = string.IsNullOrEmpty(preview) ? mail.Subject ?? "" : $"{mail.Subject} — {preview}";
                Notify(new IslandNotification(
                    mail.SenderName ?? "New mail",
                    mailbox is null ? "Outlook" : $"Outlook · {Domain(mailbox)}",
                    text,
                    DateTime.Now,
                    OpenItem(id),
                    Actions:
                    [
                        new("Mark read", HandleMail(id, delete: false), Glyph: "\uE73E"),
                        new("Delete", HandleMail(id, delete: true), Glyph: "\uE74D", Danger: true),
                    ],
                    Key: MailKey(id)));
                _shownMail.Add(id);
            }
            catch (COMException ex)
            {
                Log.Warn($"outlook couldn't read new mail: 0x{ex.HResult:X8}");
            }
            finally
            {
                Release(store);
                Release(parent);
                Release(item);
            }
        }
    }

    private void OnReminder(object item)
    {
        try
        {
            var (subject, when) = item switch
            {
                Outlook.AppointmentItem a => (a.Subject, $"Meeting at {a.Start:t}"),
                Outlook.MailItem m => (m.Subject, "Follow up"),
                Outlook.TaskItem t => (t.Subject, t.DueDate.Year < 4000 ? $"Task due {t.DueDate:d}" : "Task"),
                _ => ((string?)null, ""),
            };
            if (subject is null || EntryId(item) is not string id)
                return;
            // A meeting's reminder (15 minutes before, by Outlook's default) is only a heads-up:
            // the countdown takes over shortly before the start. A sticky alert with buttons
            // would hold the island, and hovering it would grow it, for those whole 15 minutes.
            if (item is Outlook.AppointmentItem appointment)
            {
                // Outlook also fires reminders for cancelled meetings (their notices keep one) and
                // for ones already over (overdue reminders fire after it starts or the PC wakes).
                if (!Shown(appointment) || appointment.End <= DateTime.Now)
                {
                    Log.Info("outlook skipped a reminder for a cancelled or finished meeting");
                    return;
                }
                Notify(new IslandNotification(subject, "Outlook · Reminder", when, DateTime.Now, OpenItem(id),
                    Glyph: "",
                    Transient: true));
                return;
            }
            _shownReminders.Add(id);
            Notify(new IslandNotification(subject, "Outlook · Reminder", when, DateTime.Now, OpenItem(id),
                Glyph: "\uE7ED",
                Actions:
                [
                    new("Snooze", HandleReminder(id, snooze: true), Glyph: "\uE823"),
                    new("Dismiss", HandleReminder(id, snooze: false), Primary: true, Glyph: "\uE73E"),
                ],
                Sticky: true,
                Key: ReminderKey(id)));
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't read a reminder: 0x{ex.HResult:X8}");
        }
    }

    private static string? EntryId(object item) => item switch
    {
        Outlook.AppointmentItem a => a.EntryID,
        Outlook.MailItem m => m.EntryID,
        Outlook.TaskItem t => t.EntryID,
        _ => null,
    };

    /// <summary>
    /// Marks the mail read, or moves it to Deleted Items (so it can be got back), in the real
    /// Outlook; called from the UI thread. The island has already taken the notification away.
    /// </summary>
    private Action HandleMail(string entryId, bool delete) => () => _com?.BeginInvoke(() =>
    {
        _shownMail.Remove(entryId);
        object? item = null;
        try
        {
            item = _ns?.GetItemFromID(entryId);
            if (item is not Outlook.MailItem mail)
                return;
            if (delete)
                mail.Delete();
            else if (mail.UnRead)
                mail.UnRead = false;
            Log.Info(delete ? "outlook mail moved to Deleted Items" : "outlook mail marked read");
        }
        catch (COMException ex)
        {
            // Most likely the mail was already moved or deleted in Outlook.
            Log.Warn($"outlook couldn't {(delete ? "delete" : "mark read")} the mail: 0x{ex.HResult:X8}");
        }
        finally
        {
            Release(item);
        }
    });

    private static string ReminderKey(string entryId) => $"outlook-reminder:{entryId}";

    private static string MailKey(string entryId) => $"outlook-mail:{entryId}";

    /// <summary>A mail was read in Outlook: its notification, and its count on the pill, go too.</summary>
    private void OnInboxItemChange(object item)
    {
        try
        {
            // Inbox items change often (sync, categories); only the mails shown here matter.
            if (_shownMail.Count == 0 || item is not Outlook.MailItem { UnRead: false } mail)
                return;
            var id = mail.EntryID;
            if (_shownMail.Remove(id))
                Withdraw(MailKey(id));
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't check a changed mail: 0x{ex.HResult:X8}");
        }
        finally
        {
            Release(item);
        }
    }

    /// <summary>Snoozes (5 minutes) or dismisses the item's reminder, called from the UI thread.</summary>
    private Action HandleReminder(string entryId, bool snooze) => () => _com?.BeginInvoke(() =>
    {
        _shownReminders.Remove(entryId);
        if (_reminders is null)
            return;
        try
        {
            var handled = false;
            ForEachVisibleReminder((reminder, id) =>
            {
                if (id != entryId)
                    return false;
                if (snooze)
                    reminder.Snooze(5);
                else
                    reminder.Dismiss();
                handled = true;
                return true;
            });
            Log.Info(handled ? $"outlook reminder {(snooze ? "snoozed" : "dismissed")}" : "outlook reminder already handled");
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't {(snooze ? "snooze" : "dismiss")} the reminder: 0x{ex.HResult:X8}");
        }
    });

    /// <summary>Takes back island reminders that are no longer showing in Outlook.</summary>
    private void CheckShownReminders() => _com?.BeginInvoke(() =>
    {
        if (_reminders is null || _shownReminders.Count == 0)
            return;
        var visible = new HashSet<string>();
        try
        {
            ForEachVisibleReminder((_, id) =>
            {
                if (id is not null)
                    visible.Add(id);
                return false;
            });
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't read reminders: 0x{ex.HResult:X8}");
            return;
        }
        foreach (var id in _shownReminders.Where(id => !visible.Contains(id)).ToList())
        {
            _shownReminders.Remove(id);
            Withdraw(ReminderKey(id));
        }
    });

    /// <summary>Opens the item in Outlook, called from the UI thread.</summary>
    private Action OpenItem(string entryId) => () => _com?.BeginInvoke(() =>
    {
        object? item = null;
        try
        {
            item = _ns?.GetItemFromID(entryId);
            switch (item)
            {
                case Outlook.MailItem mail: mail.Display(); break;
                case Outlook.AppointmentItem appointment: appointment.Display(); break;
                case Outlook.TaskItem task: task.Display(); break;
            }
            Log.Info("outlook item opened");
        }
        catch (COMException ex)
        {
            Log.Warn($"outlook couldn't open the item: 0x{ex.HResult:X8}");
        }
        finally
        {
            Release(item);
        }
    });

    /// <summary>
    /// Calls <paramref name="visit"/> with each reminder showing in Outlook and its item's
    /// EntryID, releasing both after each; stops when <paramref name="visit"/> returns true.
    /// </summary>
    private void ForEachVisibleReminder(Func<Outlook.Reminder, string?, bool> visit)
    {
        for (var i = 1; i <= _reminders!.Count; i++)
        {
            var reminder = _reminders[i];
            object? item = null;
            try
            {
                if (!reminder.IsVisible)
                    continue;
                item = reminder.Item;
                if (visit(reminder, EntryId(item)))
                    return;
            }
            finally
            {
                Release(item);
                Release(reminder);
            }
        }
    }

    /// <summary>
    /// Lets Outlook free its side of the object now. Left to the GC, it can stay open in
    /// Outlook for hours, as this app makes little garbage.
    /// </summary>
    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }

    // Outlook's plain text of an HTML mail writes every link as "text <https://...>", and
    // newsletters open with "View in browser <url>" or invisible filler. Links, inline-image
    // markers and zero-width characters are dropped, and the first line with real text is used.
    // A line that held a link is kept only when it is a sentence, so "View in browser" and
    // "Unsubscribe" labels are skipped. No such line leaves the subject alone.
    [GeneratedRegex(@"<?https?://[^\s>]*>?|\[cid:[^\]]*\]|[​-‏­͏﻿]")]
    private static partial Regex PreviewNoise();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex ManySpaces();

    private static string FirstLine(string? body)
    {
        foreach (var raw in (body ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = ManySpaces().Replace(PreviewNoise().Replace(raw, " "), " ").Trim();
            if (!line.Any(char.IsLetterOrDigit))
                continue;
            if (raw.Contains("http", StringComparison.OrdinalIgnoreCase) && line.Count(c => c == ' ') < 4)
                continue;
            return line.Length > 200 ? line[..200] : line;
        }
        return "";
    }

    // "alice@example.com" -> "example.com", so several mailboxes can be told apart.
    private static string Domain(string mailbox) => mailbox.Contains('@') ? mailbox[(mailbox.IndexOf('@') + 1)..] : mailbox;

    private void Report(IReadOnlyList<IslandMeeting> meetings, string? note) =>
        _ui.BeginInvoke(() => MeetingsChanged?.Invoke(meetings, note));

    private void Withdraw(string key)
    {
        Log.Info("outlook notification withdrawn");
        _ui.BeginInvoke(() => Withdrawn?.Invoke(key));
    }

    private void Notify(IslandNotification notification)
    {
        Log.Info($"outlook notification: {notification.Source}");
        _ui.BeginInvoke(() => Notified?.Invoke(notification));
    }
}
