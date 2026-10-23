using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;

namespace GlideWidget.Island;

/// <summary>What one app is playing, as Windows' media flyout shows it.</summary>
internal sealed record MediaSession(
    string Id,
    string App,
    string Title,
    string Artist,
    bool Playing,
    TimeSpan? Position,
    TimeSpan? Duration,
    DateTime PositionAt,
    double Rate,
    ImageSource? Art)
{
    /// <summary>The position now, moved on from when the app last reported it.</summary>
    public TimeSpan? PositionNow => Position is not TimeSpan position ? null
        : !Playing ? position
        : TimeSpan.FromTicks(Math.Min(position.Ticks + (long)((DateTime.Now - PositionAt).Ticks * Rate), Duration?.Ticks ?? long.MaxValue));
}

/// <summary>
/// Now playing, from Windows' media sessions (Spotify, browsers, Media Player, ...): the
/// same source as the volume flyout, no permission needed. Session events arrive on
/// background threads; everything here runs on the UI thread.
/// </summary>
internal sealed class MediaSource
{
    private readonly Dispatcher _ui;
    private readonly Dictionary<string, Entry> _entries = [];
    private static readonly Dictionary<string, string> AppNames = [];
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs>? _onSessionsChanged;
    private TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs>? _onCurrentSessionChanged;
    private bool _stopped;
    private DateTime _skippedAt;

    public MediaSource(Dispatcher ui) => _ui = ui;

    /// <summary>Sessions came or went, or one's track, state or position changed.</summary>
    public event Action? Changed;

    /// <summary>A playing session moved on to another track (not when the island skipped it).</summary>
    public event Action<MediaSession>? TrackChanged;

    /// <summary>Sessions with something to show, the one Windows considers current first.</summary>
    public IReadOnlyList<MediaSession> Sessions
    {
        get
        {
            var current = Current()?.SourceAppUserModelId;
            return _entries.Values.Select(e => e.Info).OfType<MediaSession>()
                .OrderByDescending(s => s.Id == current).ThenByDescending(s => s.Playing).ToList();
        }
    }

    public bool AnyPlaying => _entries.Values.Any(e => e.Info?.Playing == true);

    public async void Start()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_stopped)
                return; // The island closed while Windows was answering.
            _manager = manager;
            _onSessionsChanged = (_, _) => _ui.BeginInvoke(Sync);
            _onCurrentSessionChanged = (_, _) => _ui.BeginInvoke(() => Changed?.Invoke());
            _manager.SessionsChanged += _onSessionsChanged;
            _manager.CurrentSessionChanged += _onCurrentSessionChanged;
            Sync();
            Log.Info($"media: {_entries.Count} sessions");
        }
        catch (Exception ex)
        {
            Log.Warn($"media sessions unavailable: {ex.Message}");
        }
    }

    public void TogglePlayPause(string id) => Control(id, s => s.TryTogglePlayPauseAsync(), "play/pause");

    public void Next(string id) => Control(id, s => s.TrySkipNextAsync(), "next");

    public void Previous(string id) => Control(id, s => s.TrySkipPreviousAsync(), "previous");

    private GlobalSystemMediaTransportControlsSession? Current()
    {
        try
        {
            return _manager?.GetCurrentSession();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async void Control(string id, Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> action, string what)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return;
        if (what is "next" or "previous")
            _skippedAt = DateTime.Now;
        try
        {
            var done = await action(entry.Session);
            Log.Info($"media {what}{(done ? "" : " refused")}");
        }
        catch (Exception ex)
        {
            Log.Warn($"media {what} failed: {ex.Message}");
        }
    }

    /// <summary>Stops listening to Windows for good: the island is closing.</summary>
    public void Stop()
    {
        _stopped = true;
        if (_manager is not null)
        {
            try
            {
                _manager.SessionsChanged -= _onSessionsChanged;
                _manager.CurrentSessionChanged -= _onCurrentSessionChanged;
            }
            catch (Exception ex)
            {
                Log.Warn($"media sessions couldn't be let go: {ex.Message}");
            }
        }
        foreach (var entry in _entries.Values)
            Release(entry);
        _entries.Clear();
        _manager = null;
    }

    /// <summary>
    /// Removes the handlers from the entry's session. The session holds them and they hold
    /// the entry (with its art); left subscribed, the pair can outlive the session, as the
    /// GC can't see past Windows.
    /// </summary>
    private static void Release(Entry entry)
    {
        try
        {
            entry.Unsubscribe();
        }
        catch (Exception)
        {
            // The session is already gone on Windows' side, and its handlers with it.
        }
    }

    /// <summary>Matches the entries to the current sessions, subscribing to new ones.</summary>
    private void Sync()
    {
        if (_manager is null)
            return;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = _manager.GetSessions();
        }
        catch (Exception ex)
        {
            Log.Warn($"media sessions couldn't be read: {ex.Message}");
            return;
        }
        var ids = sessions.Select(s => s.SourceAppUserModelId).ToHashSet();
        foreach (var gone in _entries.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _entries.Remove(gone, out var ended);
            Release(ended!);
            Log.Info($"media session ended: {AppName(gone)}");
        }
        foreach (var session in sessions)
        {
            if (_entries.ContainsKey(session.SourceAppUserModelId))
                continue;
            var entry = new Entry(session);
            _entries[session.SourceAppUserModelId] = entry;
            TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> onTrack =
                (_, _) => _ui.BeginInvoke(() => Refresh(entry, track: true));
            TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> onPlayback =
                (_, _) => _ui.BeginInvoke(() => Refresh(entry, track: false));
            TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> onTimeline =
                (_, _) => _ui.BeginInvoke(() => Refresh(entry, track: false));
            session.MediaPropertiesChanged += onTrack;
            session.PlaybackInfoChanged += onPlayback;
            session.TimelinePropertiesChanged += onTimeline;
            entry.Unsubscribe = () =>
            {
                session.MediaPropertiesChanged -= onTrack;
                session.PlaybackInfoChanged -= onPlayback;
                session.TimelinePropertiesChanged -= onTimeline;
            };
            Log.Info($"media session: {AppName(session.SourceAppUserModelId)}");
            Refresh(entry, track: true);
        }
        Changed?.Invoke();
    }

    private async void Refresh(Entry entry, bool track)
    {
        if (!_entries.ContainsValue(entry))
            return;
        try
        {
            var session = entry.Session;
            if (track || entry.Info is null)
            {
                var properties = await session.TryGetMediaPropertiesAsync();
                var key = $"{properties.Title}\n{properties.Artist}";
                if (key != entry.TrackKey)
                {
                    var first = entry.TrackKey is null;
                    entry.TrackKey = key;
                    entry.Title = properties.Title ?? "";
                    entry.Artist = string.IsNullOrEmpty(properties.Artist) ? properties.AlbumArtist ?? "" : properties.Artist;
                    entry.Art = await LoadArt(properties.Thumbnail);
                    entry.NewTrack = !first;
                }
            }
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var duration = timeline.EndTime - timeline.StartTime;
            var playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            entry.Info = entry.Title.Length == 0 ? null : new MediaSession(
                session.SourceAppUserModelId,
                AppName(session.SourceAppUserModelId),
                entry.Title,
                entry.Artist,
                playing,
                duration > TimeSpan.Zero ? timeline.Position : null,
                duration > TimeSpan.Zero ? duration : null,
                timeline.LastUpdatedTime.LocalDateTime,
                playback.PlaybackRate ?? 1,
                entry.Art);
            // Announce a new track once it plays, unless the island just skipped to it.
            if (entry.NewTrack && entry.Info?.Playing == true)
            {
                entry.NewTrack = false;
                if (DateTime.Now - _skippedAt > TimeSpan.FromSeconds(3))
                    TrackChanged?.Invoke(entry.Info);
            }
        }
        catch (Exception ex)
        {
            // A session can end while it's being read.
            Log.Warn($"media session couldn't be read: {ex.Message}");
        }
        Changed?.Invoke();
    }

    private static async Task<ImageSource?> LoadArt(Windows.Storage.Streams.IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail is null)
            return null;
        try
        {
            using var stream = (await thumbnail.OpenReadAsync()).AsStreamForRead();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 264; // Enough for the hub's largest art at 200% scaling.
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            Log.Warn($"media art couldn't be loaded: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The app's name as the Start menu shows it, looked up by its AppUserModelID (needed for
    /// web apps and Store apps, whose IDs are codes); a short guess from the ID otherwise.
    /// </summary>
    private static string AppName(string id)
    {
        if (AppNames.TryGetValue(id, out var cached))
            return cached;
        var name = ShellName(id) ?? GuessName(id);
        AppNames[id] = name;
        return name;
    }

    private static string? ShellName(string id)
    {
        var iid = typeof(IShellItem).GUID;
        if (SHCreateItemFromParsingName($@"shell:AppsFolder\{id}", IntPtr.Zero, ref iid, out var item) != 0)
            return null;
        try
        {
            if (item.GetDisplayName(SigdnNormalDisplay, out var pointer) != 0)
                return null;
            var name = Marshal.PtrToStringUni(pointer);
            Marshal.FreeCoTaskMem(pointer);
            return string.IsNullOrWhiteSpace(name) || name == id ? null : name;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    // "Spotify.exe", "MSEdge", "Microsoft.ZuneMusic_...!App".
    private static string GuessName(string id)
    {
        var lower = id.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("msedge")) return "Edge";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("firefox") || lower == "308046b0af4a39cb") return "Firefox";
        if (lower.Contains("zunemusic")) return "Media Player";
        if (lower.Contains("vlc")) return "VLC";
        var name = id.Split('!')[0].Split('_')[0];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.Split('.').Last();
    }

    private const int SigdnNormalDisplay = 0;

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();

        [PreserveSig]
        int GetDisplayName(int sigdn, out IntPtr name);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    private sealed class Entry(GlobalSystemMediaTransportControlsSession session)
    {
        public GlobalSystemMediaTransportControlsSession Session { get; } = session;
        public string? TrackKey { get; set; }
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public ImageSource? Art { get; set; }
        public bool NewTrack { get; set; }
        public MediaSession? Info { get; set; }

        /// <summary>Removes the handlers <see cref="Sync"/> added to the session.</summary>
        public Action Unsubscribe { get; set; } = () => { };
    }
}
