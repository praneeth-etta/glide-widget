using System.Diagnostics;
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

    /// <summary>Logs process memory and how long ago the process started.</summary>
    public static void Memory(string when)
    {
        using var process = Process.GetCurrentProcess();
        var uptime = DateTime.Now - process.StartTime;
        Info($"memory {when}: private {Mb(process.PrivateMemorySize64)}, working set {Mb(process.WorkingSet64)}, " +
             $"GC heap {Mb(GC.GetTotalMemory(forceFullCollection: false))}, threads {process.Threads.Count}, " +
             $"uptime {uptime.TotalMilliseconds:0} ms");
    }

    private static string Mb(long bytes) => $"{bytes / (1024.0 * 1024):0.0} MB";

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
