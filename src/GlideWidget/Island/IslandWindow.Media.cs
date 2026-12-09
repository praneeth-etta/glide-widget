using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>The island's now playing: music glyph, media pill, track alerts, the Media tab and Home section.</summary>
public partial class IslandWindow
{
    // Music stays "live" this long after it stops, so pausing from the pill doesn't make it vanish.
    private static readonly TimeSpan MusicGrace = TimeSpan.FromSeconds(60);

    private DispatcherTimer? _musicGraceTimer;
    private DateTime _musicPlayedAt;
    private bool _wasPlaying;
    private string? _selectedMedia;

    // The apps and the selected one, so the app buttons are rebuilt only when these change.
    private string? _mediaAppsShape;

    private void SetUpMedia()
    {
        _musicGraceTimer = new DispatcherTimer(MusicGrace, DispatcherPriority.Normal, (_, _) =>
        {
            _musicGraceTimer!.Stop();
            Update();
        }, Dispatcher);
        _musicGraceTimer.Stop();
        _media.Changed += OnMediaChanged;
        _media.TrackChanged += OnTrackChanged;

        MediaPillPlayButton.Click += (_, _) => WithSession(s => _media.TogglePlayPause(s.Id));
        MediaPillNextButton.Click += (_, _) => WithSession(s => _media.Next(s.Id));
        MediaView.MouseLeftButtonUp += (_, _) => OpenHub(HubTab.Media);
        HomeMediaPlayButton.Click += (_, _) => WithSession(s => _media.TogglePlayPause(s.Id));
        HomeMediaNextButton.Click += (_, _) => WithSession(s => _media.Next(s.Id));
        HomeMediaPreviousButton.Click += (_, _) => WithSession(s => _media.Previous(s.Id));
        HomeMediaText.MouseLeftButtonUp += (_, _) => SelectTab(HubTab.Media);
        MediaPlayButton.Click += (_, _) => WithSession(s => _media.TogglePlayPause(s.Id));
        MediaNextButton.Click += (_, _) => WithSession(s => _media.Next(s.Id));
        MediaPreviousButton.Click += (_, _) => WithSession(s => _media.Previous(s.Id));
        _media.Start();
    }

    private void OnMediaChanged()
    {
        var playing = _media.AnyPlaying;
        if (playing)
            _musicPlayedAt = DateTime.Now;
        if (_wasPlaying && !playing)
        {
            // Stopped: keep the glyph a little longer, then let it go.
            _musicGraceTimer!.Stop();
            _musicGraceTimer.Start();
        }
        var changedState = playing != _wasPlaying;
        _wasPlaying = playing;
        // Position updates come often; only redraw what shows media.
        var shown = _view is View.Glyph or View.Media or View.Live
            || (_view == View.Hub && _hubTab is HubTab.Home or HubTab.Media);
        if (changedState || shown)
            Update();
    }

    private void OnTrackChanged(MediaSession session)
    {
        // Already in view, or the user is busy with the hub: no need to announce it.
        if (_hubOpen || _view == View.Media)
            return;
        ShowNotification(new IslandNotification(session.Title, $"Now playing · {session.App}", session.Artist, DateTime.Now,
            () => OpenHub(HubTab.Media),
            Glyph: "",
            Actions: [new("Next", () => _media.Next(session.Id), Glyph: "\uE893")],
            Image: session.Art,
            Transient: true));
    }

    /// <summary>Music is playing, or was until a moment ago.</summary>
    private bool MusicLive() =>
        _media.Sessions.Count > 0 && (_media.AnyPlaying || DateTime.Now - _musicPlayedAt < MusicGrace || (_hovering && _view == View.Media));

    /// <summary>The session the hub and pills show: the one picked in the Media tab, else the current one.</summary>
    private MediaSession? SelectedSession()
    {
        var sessions = _media.Sessions;
        return sessions.FirstOrDefault(s => s.Id == _selectedMedia) ?? sessions.FirstOrDefault();
    }

    private void WithSession(Action<MediaSession> action)
    {
        if (SelectedSession() is MediaSession session)
            action(session);
    }

    private void FillMediaPill()
    {
        if (SelectedSession() is not MediaSession s)
            return;
        SetArt(MediaPillArt, MediaPillGlyph, s.Art);
        MediaPillTitle.Text = s.Title;
        MediaPillDetail.Text = Detail(s);
        SetPlayButton(MediaPillPlayButton, s.Playing);
    }

    private void FillSideMusic()
    {
        var s = SelectedSession();
        SideArt.Visibility = s?.Art is null ? Visibility.Collapsed : Visibility.Visible;
        SideArt.Fill = s?.Art is null ? null : new ImageBrush(s.Art) { Stretch = Stretch.UniformToFill };
        SideMusicGlyph.Visibility = s?.Art is null ? Visibility.Visible : Visibility.Collapsed;
        Side.ToolTip = s is null ? null : $"{s.Title} · {Detail(s)}";
    }

    private void FillHomeMedia()
    {
        var s = SelectedSession();
        HomeMedia.Visibility = s is null ? Visibility.Collapsed : Visibility.Visible;
        if (s is null)
            return;
        SetArt(HomeMediaArt, HomeMediaGlyph, s.Art);
        HomeMediaTitle.Text = s.Title;
        HomeMediaDetail.Text = Detail(s);
        SetPlayButton(HomeMediaPlayButton, s.Playing);
        FillHomeMediaTimeline();
    }

    /// <summary>Home's progress bar and times; hidden when the app reports none.</summary>
    private void FillHomeMediaTimeline()
    {
        var s = SelectedSession();
        if (s?.PositionNow is not TimeSpan position || s.Duration is not TimeSpan duration || duration <= TimeSpan.Zero)
        {
            HomeMediaTimeline.Visibility = Visibility.Collapsed;
            return;
        }
        HomeMediaTimeline.Visibility = Visibility.Visible;
        var done = Math.Clamp(position / duration, 0, 1);
        HomeProgressDone.Width = new GridLength(done, GridUnitType.Star);
        HomeProgressLeft.Width = new GridLength(1 - done, GridUnitType.Star);
        HomeMediaPositionText.Text = FormatLeft(position);
        HomeMediaDurationText.Text = FormatLeft(duration);
    }

    private void FillMediaTab()
    {
        var sessions = _media.Sessions;
        var s = SelectedSession();
        MediaEmpty.Visibility = s is null ? Visibility.Visible : Visibility.Collapsed;
        MediaPlayer.Visibility = s is null ? Visibility.Collapsed : Visibility.Visible;

        // One button per app playing, when there's more than one to choose from.
        MediaApps.Visibility = sessions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var shape = $"{s?.Id}|" + string.Join("\n", sessions.Select(session => $"{session.Id}|{session.App}"));
        if (shape != _mediaAppsShape)
        {
            _mediaAppsShape = shape;
            FillMediaApps(sessions, s);
        }
        if (s is null)
            return;

        SetArt(MediaArt, MediaGlyph, s.Art);
        MediaTitle.Text = s.Title;
        MediaArtist.Text = s.Artist;
        MediaArtist.Visibility = s.Artist.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        MediaAppName.Text = s.App;
        SetPlayButton(MediaPlayButton, s.Playing);
        FillMediaTimeline();
    }

    private void FillMediaApps(IReadOnlyList<MediaSession> sessions, MediaSession? selected)
    {
        MediaApps.Children.Clear();
        foreach (var session in sessions)
        {
            var button = new Button { Content = session.App, Style = (Style)FindResource("TabButton") };
            SelectButton(button, session.Id == selected?.Id);
            var id = session.Id;
            button.Click += (_, _) =>
            {
                _selectedMedia = id;
                Update();
            };
            MediaApps.Children.Add(button);
        }
    }

    /// <summary>The progress bar and times; browsers often report none, and then it hides.</summary>
    private void FillMediaTimeline()
    {
        var s = SelectedSession();
        if (s?.PositionNow is not TimeSpan position || s.Duration is not TimeSpan duration)
        {
            MediaTimeline.Visibility = Visibility.Collapsed;
            return;
        }
        MediaTimeline.Visibility = Visibility.Visible;
        MediaProgressFill.Width = 376 * Math.Clamp(position / duration, 0, 1);
        MediaPositionText.Text = FormatLeft(position);
        MediaDurationText.Text = FormatLeft(duration);
    }

    private static string Detail(MediaSession s) => s.Artist.Length == 0 ? s.App : $"{s.Artist} · {s.App}";

    private static void SetPlayButton(Button button, bool playing)
    {
        button.Content = playing ? PauseGlyph : PlayGlyph;
        button.ToolTip = playing ? "Pause" : "Play";
    }

    /// <summary>Album art filling the box, or the music note while there's none.</summary>
    private static void SetArt(Border box, TextBlock glyph, ImageSource? art)
    {
        box.Background = art is null ? null : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        if (art is null)
            box.SetResourceReference(Border.BackgroundProperty, "IslandChip");
        glyph.Visibility = art is null ? Visibility.Visible : Visibility.Collapsed;
    }
}
