using System.IO;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>
/// New screenshots in Windows' Screenshots folder (Win+PrtScn and Snipping Tool save there),
/// from one folder watcher: no polling, and no permission needed. The folder is Pictures\Screenshots,
/// so a OneDrive-redirected Pictures folder works too. A screenshot that is only on the
/// clipboard never reaches a file and isn't seen. <see cref="Captured"/> is raised on the UI thread.
/// </summary>
internal sealed class ScreenshotSource : IDisposable
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];

    /// <summary>Windows' Screenshots folder (it may not exist yet), or null without a Pictures folder.</summary>
    public static string? FolderPath()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return string.IsNullOrEmpty(pictures) ? null : Path.Combine(pictures, "Screenshots");
    }

    public static bool IsImage(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // How long a file may take to finish being written before it's given up on.
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(3);

    private readonly Dispatcher _ui;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _recent = [];
    private FileSystemWatcher? _folderWatcher;
    private FileSystemWatcher? _parentWatcher;
    private bool _stopped;

    public ScreenshotSource(Dispatcher ui) => _ui = ui;

    /// <summary>A new screenshot file is complete and readable.</summary>
    public event Action<string>? Captured;

    public void Start()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrEmpty(pictures) || !Directory.Exists(pictures))
        {
            Log.Warn("screenshots: no Pictures folder to watch");
            return;
        }
        var folder = Path.Combine(pictures, "Screenshots");
        if (Directory.Exists(folder))
        {
            Watch(folder);
            return;
        }
        // Windows creates the folder at the first screenshot, so wait for it to appear.
        try
        {
            var parent = new FileSystemWatcher(pictures) { NotifyFilter = NotifyFilters.DirectoryName };
            parent.Created += (_, e) =>
            {
                if (!string.Equals(e.Name, "Screenshots", StringComparison.OrdinalIgnoreCase))
                    return;
                lock (_lock)
                {
                    _parentWatcher?.Dispose();
                    _parentWatcher = null;
                }
                Watch(e.FullPath);
            };
            parent.EnableRaisingEvents = true;
            lock (_lock)
                _parentWatcher = parent;
            Log.Info($"screenshots: {folder} doesn't exist yet, waiting for it");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Warn($"screenshots: couldn't watch {pictures}: {ex.Message}");
        }
    }

    private void Watch(string folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName };
            watcher.Created += (_, e) => OnFile(e.FullPath);
            // Some tools write a temporary name and rename it when done.
            watcher.Renamed += (_, e) => OnFile(e.FullPath);
            watcher.Error += (_, e) => Log.Warn($"screenshots: watcher error: {e.GetException().Message}");
            lock (_lock)
            {
                if (_stopped)
                {
                    watcher.Dispose();
                    return;
                }
                _folderWatcher?.Dispose();
                _folderWatcher = watcher;
            }
            watcher.EnableRaisingEvents = true;
            Log.Info($"screenshots: watching {folder}");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Warn($"screenshots: couldn't watch {folder}: {ex.Message}");
        }
    }

    /// <summary>Runs on a thread-pool thread.</summary>
    private void OnFile(string path)
    {
        if (!IsImage(path))
            return;
        lock (_lock)
        {
            // One file can raise a few events (created, then renamed).
            var now = DateTime.UtcNow;
            foreach (var old in _recent.Where(r => now - r.Value > TimeSpan.FromSeconds(10)).Select(r => r.Key).ToList())
                _recent.Remove(old);
            if (!_recent.TryAdd(path, now))
                return;
        }
        Task.Run(() =>
        {
            if (!WaitUntilReady(path))
            {
                Log.Warn($"screenshots: {Path.GetFileName(path)} never became readable");
                return;
            }
            _ui.BeginInvoke(() =>
            {
                if (!_stopped)
                    Captured?.Invoke(path);
            });
        });
    }

    /// <summary>The writer may still hold the file: wait until it opens and its size has settled.</summary>
    private static bool WaitUntilReady(string path)
    {
        var until = DateTime.UtcNow + ReadyTimeout;
        long last = -1;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 0 && stream.Length == last)
                    return true;
                last = stream.Length;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                // Still being written.
            }
            catch (UnauthorizedAccessException)
            {
            }
            Thread.Sleep(150);
        }
        return false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _stopped = true;
            _folderWatcher?.Dispose();
            _folderWatcher = null;
            _parentWatcher?.Dispose();
            _parentWatcher = null;
        }
    }
}
