namespace GlideWidget.Island;

/// <summary>
/// A button on a notification (Snooze, Dismiss, ...). Running it also clears the notification.
/// With a <paramref name="Glyph"/> it is a round icon button and the label is its tooltip; without
/// one it is a text pill. <paramref name="Danger"/> colours the icon as a warning (Delete).
/// </summary>
internal sealed record IslandAction(string Label, Action Run, bool Primary = false, string? Glyph = null, bool Danger = false);

/// <summary>Something that just happened, shown briefly in the island (new mail, a reminder, ...).</summary>
/// <param name="Glyph">A Segoe Fluent Icons glyph shown instead of the sender's initials.</param>
/// <param name="Sticky">Stays until acted on instead of going away after a few seconds.</param>
/// <param name="Key">Lets the source take the notification back (e.g. a reminder dismissed in Outlook).</param>
/// <param name="Image">A picture shown instead of the glyph or initials (album art).</param>
/// <param name="Transient">Only matters right now (track changed, device connected): not kept as unseen.</param>
/// <param name="Warning">Shown in the warning colour (battery low).</param>
/// <param name="StayCompact">Does not grow on hover (its buttons are text pills, which would not fit in the compact width and the expanded one).</param>
internal sealed record IslandNotification(
    string Title,
    string Source,
    string Text,
    DateTime Time,
    Action? Open = null,
    string? Glyph = null,
    IReadOnlyList<IslandAction>? Actions = null,
    bool Sticky = false,
    string? Key = null,
    System.Windows.Media.ImageSource? Image = null,
    bool Transient = false,
    bool Warning = false,
    bool StayCompact = false);

/// <summary>A meeting on today's calendar.</summary>
internal sealed record IslandMeeting(
    string Title,
    DateTime Start,
    DateTime End,
    string? Detail,
    string? JoinUrl);
