using System.Diagnostics;
using System.IO;

namespace GlideWidget;

/// <summary>
/// Appends timestamped lines to %LOCALAPPDATA%\GlideWidget\log.txt, kept open for the whole
/// run. The previous log is kept as log.prev.txt: the last run's, or the first part of this
/// one once the log grew past <see cref="MaxBytes"/>.
/// </summary>
internal static class Log
{
    // A busy day writes a few hundred KB, so this is days of use.
    private const long MaxBytes = 5 * 1024 * 1024;

    private static readonly object Gate = new();
    private static string? _filePath;
    private static string? _prevPath;
    private static StreamWriter? _writer;
    // The size at which to rotate next. Pushed on by MaxBytes when the move fails, so a held
    // file is retried now and then rather than on every line.
    private static long _rotateAt;

    public static string? FilePath => _filePath;

    /// <summary>
    /// Starts a new log. Call only from the instance that owns the single-instance mutex: it
    /// moves log.txt aside, which would pull the log away from a running instance.
    /// </summary>
    public static void Init()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlideWidget");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "log.txt");
        _prevPath = Path.Combine(dir, "log.prev.txt");
        lock (Gate)
            Rotate();
        Info($"start version={AppInfo.FullVersion} pid={Environment.ProcessId} runtime={Environment.Version} os={Environment.OSVersion.Version}");
    }

    /// <summary>Closes the log at exit; later lines are dropped.</summary>
    public static void Close()
    {
        lock (Gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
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
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (_writer is null)
                return;
            try
            {
                _writer.Write(line);
                // The stream keeps its own position, so the size costs nothing to read.
                if (_writer.BaseStream.Position >= _rotateAt && Rotate())
                    _writer?.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INFO  log continues from log.prev.txt (size limit){Environment.NewLine}");
            }
            catch (IOException)
            {
                // Logging must never take the app down.
            }
        }
    }

    /// <summary>
    /// Moves log.txt to log.prev.txt and opens a fresh log.txt; false if the move failed and
    /// the old log was reopened. Called under the lock.
    /// </summary>
    private static bool Rotate()
    {
        _writer?.Dispose();
        _writer = null;
        var moved = true;
        try
        {
            if (File.Exists(_filePath))
                File.Move(_filePath!, _prevPath!, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Something holds one of the logs open; keep adding to the old one rather than lose lines.
            moved = false;
        }
        try
        {
            // Opened once and kept open; others may still read it (an editor, tail from WSL).
            // AutoFlush hands every line to Windows at once, so a crash loses nothing.
            var stream = new FileStream(_filePath!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream) { AutoFlush = true };
            _rotateAt = stream.Position + MaxBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No log this run; the app works without it.
        }
        return moved;
    }
}
