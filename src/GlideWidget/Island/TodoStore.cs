using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>One task on the to-do list.</summary>
internal sealed class TodoItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public DateTime? Due { get; set; }

    /// <summary>The due alert was shown (or snoozed until <see cref="Due"/>); don't show it again.</summary>
    public bool Alerted { get; set; }
}

/// <summary>
/// The to-do list, kept in a JSON file next to the log. A task can carry a due time
/// ("Send invoice @15:00"); a timer wakes up only at the next one.
/// </summary>
internal sealed partial class TodoStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly DispatcherTimer _dueTimer;
    private readonly List<TodoItem> _items = [];

    public TodoStore(Dispatcher dispatcher)
    {
        _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlideWidget", "todo.json");
        _dueTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
        _dueTimer.Tick += (_, _) => CheckDue();
        Load();
    }

    public event Action? Changed;

    /// <summary>A task's due time came (or had already passed when the app started).</summary>
    public event Action<TodoItem>? Due;

    /// <summary>Open tasks in the user's order, then done ones.</summary>
    public IReadOnlyList<TodoItem> Items => _items.Where(i => !i.Done).Concat(_items.Where(i => i.Done)).ToList();

    public int OpenCount => _items.Count(i => !i.Done);

    /// <summary>Adds a task; a trailing "@15:00" (or "@9") sets its due time, today or else tomorrow.</summary>
    public void Add(string text)
    {
        var (title, due) = ParseDue(text.Trim());
        if (title.Length == 0)
            return;
        // New tasks go after the open ones, before the done ones.
        var index = _items.FindIndex(i => i.Done);
        _items.Insert(index < 0 ? _items.Count : index, new TodoItem { Text = title, Due = due });
        Log.Info($"todo added{(due is null ? "" : $", due {due:g}")}");
        Save();
    }

    /// <summary>Changes a task's text. A trailing "@15:00" sets a new due time as when adding; without one the due time stays.</summary>
    public void Edit(TodoItem item, string text)
    {
        var (title, due) = ParseDue(text.Trim());
        if (title.Length == 0 || (title == item.Text && due is null))
            return;
        item.Text = title;
        if (due is not null)
        {
            item.Due = due;
            item.Alerted = false;
        }
        Log.Info("todo edited");
        Save();
    }

    /// <summary>Splits a trailing "@15:00" off the text; the due time is today, or tomorrow if that has passed.</summary>
    private static (string Text, DateTime? Due) ParseDue(string text)
    {
        if (DueSuffix().Match(text) is not { Success: true } match)
            return (text, null);
        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        if (hour >= 24 || minute >= 60)
            return (text, null);
        var due = DateTime.Today.AddHours(hour).AddMinutes(minute);
        if (due <= DateTime.Now)
            due = due.AddDays(1);
        return (text[..match.Index].TrimEnd(), due);
    }

    public void Toggle(TodoItem item)
    {
        item.Done = !item.Done;
        Log.Info($"todo {(item.Done ? "done" : "reopened")}");
        Save();
    }

    public void Remove(TodoItem item)
    {
        if (_items.Remove(item))
        {
            Log.Info("todo deleted");
            Save();
        }
    }

    public void ClearDone()
    {
        if (_items.RemoveAll(i => i.Done) > 0)
        {
            Log.Info("todo cleared done tasks");
            Save();
        }
    }

    /// <summary>Puts <paramref name="item"/> where <paramref name="target"/> is (dragged onto it).</summary>
    public void Move(TodoItem item, TodoItem target)
    {
        if (item == target || !_items.Remove(item))
            return;
        var index = _items.IndexOf(target);
        _items.Insert(index < 0 ? _items.Count : index, item);
        Save();
    }

    /// <summary>Stops waking up for due tasks: the island is closing. The list stays saved.</summary>
    public void Shutdown() => _dueTimer.Stop();

    public void Snooze(TodoItem item, TimeSpan time)
    {
        item.Due = DateTime.Now + time;
        item.Alerted = false;
        Log.Info($"todo snoozed {time.TotalMinutes:0} min");
        Save();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
                _items.AddRange(JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(_path)) ?? []);
            Log.Info($"todo loaded: {OpenCount} open, {_items.Count - OpenCount} done");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"todo couldn't be read: {ex.Message}");
        }
        ScheduleDue();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // Write a new file and swap it in, so a crash never leaves half a list.
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_items, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"todo couldn't be saved: {ex.Message}");
        }
        ScheduleDue();
        Changed?.Invoke();
    }

    private void ScheduleDue()
    {
        _dueTimer.Stop();
        var next = _items.Where(i => !i.Done && !i.Alerted && i.Due is not null).Min(i => i.Due);
        if (next is null)
            return;
        var wait = next.Value - DateTime.Now;
        _dueTimer.Interval = wait > TimeSpan.Zero ? wait + TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(1);
        _dueTimer.Start();
    }

    private void CheckDue()
    {
        _dueTimer.Stop();
        var due = _items.Where(i => !i.Done && !i.Alerted && i.Due <= DateTime.Now).ToList();
        foreach (var item in due)
            item.Alerted = true;
        if (due.Count > 0)
            Save();
        else
            ScheduleDue();
        foreach (var item in due)
            Due?.Invoke(item);
    }

    [GeneratedRegex(@"\s*@\s*(\d{1,2})(?::(\d{2}))?\s*$")]
    private static partial Regex DueSuffix();
}
