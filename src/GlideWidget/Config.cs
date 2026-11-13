using System.IO;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GlideWidget;

public enum ThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>One panel's resolved settings.</summary>
internal sealed record PanelSettings(PanelEdge Edge, bool Enabled, HotkeyBinding Hotkey, double Width, double Height);

/// <summary>The file shelf's resolved settings.</summary>
internal sealed record ShelfSettings(IReadOnlyList<string> PinnedFolders, bool ShowHidden);

/// <summary>Resolved settings: every value present and valid.</summary>
internal sealed record Settings(
    ThemeMode Theme,
    double EdgeGap,
    double OpenMilliseconds,
    double CloseMilliseconds,
    IReadOnlyList<PanelSettings> Panels,
    ShelfSettings Shelf);

/// <summary>
/// Loads %APPDATA%\GlideWidget\config.json. A missing file is created with the
/// defaults; a missing or invalid value falls back to its default and is reported.
/// </summary>
internal static class Config
{
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlideWidget", "config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Write "Ctrl+Alt+Down", not "Ctrl\u002BAlt\u002BDown"; the file is never served as HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static ConfigFile Defaults => new()
    {
        Theme = "system",
        EdgeGap = 8,
        Glide = new GlideSection { OpenMs = 200, CloseMs = 150 },
        Panels = new PanelsSection
        {
            Top = new PanelSection { Enabled = true, Hotkey = "Ctrl+Alt+Down", Width = 640, Height = 320 },
            Left = new PanelSection { Enabled = true, Hotkey = "Ctrl+Alt+Left", Width = 340 },
            Right = new PanelSection { Enabled = false, Hotkey = "Ctrl+Alt+Right", Width = 340 },
        },
        Shelf = new ShelfSection
        {
            PinnedFolders =
            [
                DownloadsFolder(),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ],
            ShowHidden = false,
        },
    };

    /// <summary>Loads the config. Problems are human-readable and already logged.</summary>
    public static (Settings Settings, List<string> Problems) Load()
    {
        var problems = new List<string>();
        var file = Read(problems);
        var settings = Resolve(file, Defaults, problems);
        foreach (var problem in problems)
            Log.Warn($"config: {problem}");
        Log.Info($"config loaded: theme={settings.Theme}, panels={string.Join(", ",
            settings.Panels.Select(p => $"{p.Edge}:{(p.Enabled ? p.Hotkey.Text : "off")}"))}");
        return (settings, problems);
    }

    /// <summary>
    /// Writes a new shelf.pinnedFolders list into config.json, keeping its other values
    /// (comments in the file are lost). Returns an error message, or null.
    /// </summary>
    public static string? SavePinnedFolders(IReadOnlyList<string> folders)
    {
        try
        {
            var root = File.Exists(FilePath)
                ? JsonNode.Parse(File.ReadAllText(FilePath), documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                }) as JsonObject
                : null;
            if (root is null)
                return "config.json can't be read, so the folder wasn't pinned. Fix or delete it first.";

            var shelfKey = root.Select(p => p.Key).FirstOrDefault(k => k.Equals("shelf", StringComparison.OrdinalIgnoreCase)) ?? "shelf";
            if (root[shelfKey] is not JsonObject shelf)
                root[shelfKey] = shelf = new JsonObject();
            var foldersKey = shelf.Select(p => p.Key).FirstOrDefault(k => k.Equals("pinnedFolders", StringComparison.OrdinalIgnoreCase)) ?? "pinnedFolders";
            shelf[foldersKey] = new JsonArray(folders.Select(f => (JsonNode)JsonValue.Create(f)).ToArray());

            File.WriteAllText(FilePath, root.ToJsonString(JsonOptions));
            Log.Info($"config: pinned folders saved ({folders.Count})");
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"config: couldn't save pinned folders: {ex.Message}");
            return $"Couldn't update config.json: {ex.Message}";
        }
    }

    private static ConfigFile Read(List<string> problems)
    {
        if (!File.Exists(FilePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Defaults, JsonOptions));
            Log.Info($"config created with defaults at {FilePath}");
            return Defaults;
        }

        try
        {
            return JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(FilePath), JsonOptions) ?? new ConfigFile();
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is long line ? $" near line {line + 1}" : "";
            Log.Warn($"config: JSON error: {ex.Message}");
            problems.Add($"config.json can't be read{where}, using all defaults");
            return new ConfigFile();
        }
        catch (IOException ex)
        {
            problems.Add($"config.json can't be opened, using all defaults ({ex.Message})");
            return new ConfigFile();
        }
    }

    private static Settings Resolve(ConfigFile file, ConfigFile defaults, List<string> problems)
    {
        var theme = ThemeMode.System;
        var themeText = file.Theme ?? defaults.Theme!;
        if (!Enum.TryParse(themeText, ignoreCase: true, out theme) || !Enum.IsDefined(theme))
        {
            problems.Add($"theme \"{themeText}\" isn't system, light or dark; using system");
            theme = ThemeMode.System;
        }

        return new Settings(
            theme,
            Number(file.EdgeGap, defaults.EdgeGap!.Value, 0, 64, "edgeGap", problems),
            Number(file.Glide?.OpenMs, defaults.Glide!.OpenMs!.Value, 0, 2000, "glide.openMs", problems),
            Number(file.Glide?.CloseMs, defaults.Glide!.CloseMs!.Value, 0, 2000, "glide.closeMs", problems),
            [
                Panel(PanelEdge.Top, file.Panels?.Top, defaults.Panels!.Top!, problems),
                Panel(PanelEdge.Left, file.Panels?.Left, defaults.Panels!.Left!, problems),
                Panel(PanelEdge.Right, file.Panels?.Right, defaults.Panels!.Right!, problems),
            ],
            Shelf(file.Shelf, defaults.Shelf!, problems));
    }

    private static ShelfSettings Shelf(ShelfSection? file, ShelfSection defaults, List<string> problems)
    {
        var folders = new List<string>();
        foreach (var entry in file?.PinnedFolders ?? defaults.PinnedFolders!)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            string path;
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.Trim())));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                problems.Add($"shelf.pinnedFolders \"{entry}\" isn't a valid path; skipped");
                continue;
            }
            if (!Directory.Exists(path))
                problems.Add($"shelf.pinnedFolders \"{entry}\" doesn't exist; skipped");
            else if (!folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                folders.Add(path);
        }
        return new ShelfSettings(folders, file?.ShowHidden ?? defaults.ShowHidden!.Value);
    }

    private static string DownloadsFolder()
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        return SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var path) == 0
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);

    private static PanelSettings Panel(PanelEdge edge, PanelSection? file, PanelSection defaults, List<string> problems)
    {
        var name = $"panels.{edge.ToString().ToLowerInvariant()}";
        var hotkeyText = file?.Hotkey ?? defaults.Hotkey!;
        if (!HotkeyBinding.TryParse(hotkeyText, out var hotkey, out var error))
        {
            problems.Add($"{name}.hotkey {error}; using {defaults.Hotkey}");
            HotkeyBinding.TryParse(defaults.Hotkey!, out hotkey, out _);
        }

        return new PanelSettings(
            edge,
            file?.Enabled ?? defaults.Enabled!.Value,
            hotkey,
            Number(file?.Width, defaults.Width!.Value, 160, 2000, $"{name}.width", problems),
            // Side panels always fill the screen height.
            edge == PanelEdge.Top ? Number(file?.Height, defaults.Height!.Value, 80, 2000, $"{name}.height", problems) : 0);
    }

    private static double Number(double? value, double fallback, double min, double max, string name, List<string> problems)
    {
        if (value is null)
            return fallback;
        if (value < min || value > max)
        {
            problems.Add($"{name} {value} must be between {min} and {max}; using {fallback}");
            return fallback;
        }
        return value.Value;
    }

    // The file's shape. Every field is optional.
    private sealed class ConfigFile
    {
        public string? Theme { get; set; }
        public double? EdgeGap { get; set; }
        public GlideSection? Glide { get; set; }
        public PanelsSection? Panels { get; set; }
        public ShelfSection? Shelf { get; set; }
    }

    private sealed class ShelfSection
    {
        public List<string>? PinnedFolders { get; set; }
        public bool? ShowHidden { get; set; }
    }

    private sealed class GlideSection
    {
        public double? OpenMs { get; set; }
        public double? CloseMs { get; set; }
    }

    private sealed class PanelsSection
    {
        public PanelSection? Top { get; set; }
        public PanelSection? Left { get; set; }
        public PanelSection? Right { get; set; }
    }

    private sealed class PanelSection
    {
        public bool? Enabled { get; set; }
        public string? Hotkey { get; set; }
        public double? Width { get; set; }
        public double? Height { get; set; }
    }
}
