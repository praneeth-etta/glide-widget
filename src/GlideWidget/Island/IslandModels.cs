namespace GlideWidget.Island;

/// <summary>Something that just happened, shown briefly in the island (new mail, a reminder, ...).</summary>
internal sealed record IslandNotification(
    string Title,
    string Source,
    string Text,
    DateTime Time,
    Action? Open = null);

/// <summary>A meeting on today's calendar.</summary>
internal sealed record IslandMeeting(
    string Title,
    DateTime Start,
    DateTime End,
    string? Detail,
    string? JoinUrl);
