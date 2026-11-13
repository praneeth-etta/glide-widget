using System.IO;
using System.Text.Json;

namespace GlideWidget.Island;

/// <summary>
/// Small things the island remembers between runs (the hub's last tab, the Pomodoro
/// cycle), in `state.json` next to the log. Kept apart from `config.json`, which is the
/// user's to edit.
/// </summary>
internal sealed class IslandState
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlideWidget", "state.json");

    public string? HubTab { get; set; }

    // The screenshot alert and the hub's Screenshots tab; null (never set) means on.
    public bool? Screenshots { get; set; }

    // Pomodoro lengths in minutes, and rounds before the long break; null for the defaults.
    public int? FocusMinutes { get; set; }
    public int? BreakMinutes { get; set; }
    public int? LongBreakMinutes { get; set; }
    public int? Rounds { get; set; }

    public static IslandState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<IslandState>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn($"island state couldn't be read: {ex.Message}");
        }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"island state couldn't be saved: {ex.Message}");
        }
    }
}
