namespace GlideWidget.Island;

/// <summary>Made-up meetings and notifications for trying the island before real sources exist.</summary>
internal static class SampleData
{
    private static int _next;

    private static readonly (string Title, string Source, string Text)[] Notifications =
    [
        ("Priya Sharma", "Outlook · Inbox", "Can you share the Q3 deck before 3? I want to walk the team through the revenue section before the review."),
        ("Arjun Mehta", "Outlook · Inbox", "Invoice 0412 is approved. I've forwarded it to finance, nothing else needed from you."),
        ("Design sync", "Outlook · Reminder", "Meeting at 11:00"),
    ];

    public static IslandNotification NextNotification()
    {
        var (title, source, text) = Notifications[_next++ % Notifications.Length];
        Action open = () => Log.Info($"island sample: open \"{title}\"");
        if (!source.EndsWith("Reminder", StringComparison.Ordinal))
            return new IslandNotification(title, source, text, DateTime.Now, open);
        return new IslandNotification(title, source, text, DateTime.Now, open, Glyph: "", Sticky: true,
            Actions:
            [
                new("Snooze", () => Log.Info("island sample: snooze")),
                new("Dismiss", () => Log.Info("island sample: dismiss"), Primary: true),
            ]);
    }

    /// <summary>Today's sample agenda; <paramref name="soonMinutes"/> sets when the next meeting starts.</summary>
    public static List<IslandMeeting> Meetings(int soonMinutes = 40)
    {
        var now = DateTime.Now;
        var soon = now.AddMinutes(soonMinutes);
        soon = soon.AddSeconds(-soon.Second);
        return
        [
            new("Standup", now.AddHours(-3), now.AddHours(-2.75), "Teams · 6 people", "https://teams.microsoft.com/l/meetup-join/sample"),
            new("Design sync", soon, soon.AddMinutes(30), "Teams · Priya, Arjun +3", "https://teams.microsoft.com/l/meetup-join/sample"),
            new("1:1 with Priya", soon.AddHours(1.5), soon.AddHours(2), "Room 4B", null),
            new("Q3 review", soon.AddHours(3), soon.AddHours(4), "Teams · Leadership", "https://teams.microsoft.com/l/meetup-join/sample"),
        ];
    }
}
