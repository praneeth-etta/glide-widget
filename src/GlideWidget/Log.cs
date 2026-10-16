using System.IO;

namespace GlideWidget;

/// <summary>
/// Appends timestamped lines to %LOCALAPPDATA%\GlideWidget\log.txt.
/// The previous run's log is kept as log.prev.txt.
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static string? _filePath;

    public static string? FilePath => _filePath;

    public static void Init()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlideWidget");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "log.txt");
        try
        {
            if (File.Exists(_filePath))
                File.Move(_filePath, Path.Combine(dir, "log.prev.txt"), overwrite: true);
        }
        catch (IOException)
        {
            // Another instance may hold the file; keep appending to it.
        }
        Info($"start pid={Environment.ProcessId} runtime={Environment.Version} os={Environment.OSVersion.Version}");
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Warn(string message) => Write("WARN ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        if (_filePath is null)
            return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                File.AppendAllText(_filePath, line);
            }
            catch (IOException)
            {
                // Logging must never take the app down.
            }
        }
    }
}
