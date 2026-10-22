// Milestone 13a spike: can Glide Widget read classic Outlook without any permission?
// Attaches to a running Outlook (never starts it), reads today's meetings and the
// unread count, then logs new-mail and reminder events for a while.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Outlook = Microsoft.Office.Interop.Outlook;

var listenSeconds = args.Length > 0 && int.TryParse(args[0], out var s) ? s : 120;

if (Process.GetProcessesByName("OUTLOOK").Length == 0)
{
    Console.WriteLine("Outlook isn't running; start it first.");
    return 1;
}

var clock = Stopwatch.StartNew();
Outlook.Application app;
try
{
    // Outlook is single-instance, so this attaches to the running one.
    app = new Outlook.Application();
}
catch (COMException ex)
{
    Console.WriteLine($"Couldn't attach to Outlook: 0x{ex.HResult:X8} {ex.Message}");
    return 2;
}
Console.WriteLine($"attached to Outlook {app.Version} in {clock.ElapsedMilliseconds} ms");

var ns = app.GetNamespace("MAPI");

clock.Restart();
var inbox = ns.GetDefaultFolder(Outlook.OlDefaultFolders.olFolderInbox);
Console.WriteLine($"inbox unread: {inbox.UnReadItemCount} ({clock.ElapsedMilliseconds} ms)");

clock.Restart();
var today = DateTime.Today;
// Restrict takes dates in the Windows short date/time format.
var filter = $"[Start] < '{today.AddDays(1):g}' AND [End] > '{today:g}'";
var count = 0;
foreach (Outlook.Store store in ns.Stores)
{
    Outlook.Items items;
    try
    {
        items = store.GetDefaultFolder(Outlook.OlDefaultFolders.olFolderCalendar).Items;
    }
    catch (COMException)
    {
        continue;
    }
    items.IncludeRecurrences = true;
    items.Sort("[Start]");
    foreach (Outlook.AppointmentItem meeting in items.Restrict(filter))
    {
        count++;
        string join;
        try
        {
            // Body is "guarded": with Outlook's programmatic-access protection on, this is
            // where a security prompt or an exception would show up.
            var body = meeting.Body ?? "";
            join = body.Contains("teams.microsoft.com/l/meetup-join") ? "Teams link" : "no Teams link";
        }
        catch (COMException ex)
        {
            join = $"body blocked: 0x{ex.HResult:X8}";
        }
        var subject = meeting.Subject ?? "";
        if (subject.Length > 24)
            subject = subject[..24] + "...";
        Console.WriteLine($"  {meeting.Start:HH:mm}-{meeting.End:HH:mm}  {subject}  ({join}, {store.DisplayName.Split('@')[^1]})");
        Marshal.ReleaseComObject(meeting);
    }
}
Console.WriteLine($"today's meetings: {count} ({clock.ElapsedMilliseconds} ms)");

var events = (Outlook.ApplicationEvents_11_Event)app;
events.NewMailEx += ids =>
{
    foreach (var id in ids.Split(','))
    {
        try
        {
            if (ns.GetItemFromID(id) is Outlook.MailItem mail)
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} new mail from {mail.SenderName}: {mail.Subject}");
        }
        catch (COMException ex)
        {
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} new mail, details blocked: 0x{ex.HResult:X8}");
        }
    }
};
events.Reminder += item => Console.WriteLine($"{DateTime.Now:HH:mm:ss} reminder fired");
Console.WriteLine($"listening for new mail and reminders for {listenSeconds} s...");
Thread.Sleep(TimeSpan.FromSeconds(listenSeconds));
Console.WriteLine("done");
return 0;
