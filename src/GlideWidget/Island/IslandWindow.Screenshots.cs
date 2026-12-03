using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GlideWidget.Shelf;

namespace GlideWidget.Island;

/// <summary>
/// The island's screenshot alert: the screenshot just taken (or the last five) as thumbnails
/// to drag into another app, with Delete. Dragging works like Explorer: an
/// unselected thumbnail drags only itself, a click selects, and dragging a selected one
/// takes the whole selection. The alert isn't kept as unseen if it's missed.
/// </summary>
public partial class IslandWindow
{
    // A second screenshot this soon after the first joins it; later ones start over.
    private static readonly TimeSpan ShotWindow = TimeSpan.FromSeconds(60);

    // Long enough to reach for a thumbnail and drag it; held while hovering or dragging.
    private static readonly TimeSpan ShotTime = TimeSpan.FromSeconds(15);

    // A screenshot taken while the island was hidden is only worth showing for this long.
    private static readonly TimeSpan PendingShotAge = TimeSpan.FromSeconds(30);

    private const int MaxShots = 5;

    // Layout: a 96 high view (98 with the stroke), 16 above and below the 64 high thumbnails and
    // 20 at the sides (the ends are round, so the sides need more). Thumbnails are 16:10 while
    // they fit; the capsule stops at the hub's width (560), so more of them get narrower and cropped.
    private const double ThumbWidth = 102.4;
    private const double ThumbHeight = 64;
    private const double ThumbGap = 8;
    private const double ScreenshotChrome = 84; // side padding, gap and the delete button
    private const double ScreenshotMaxWidth = 558;
    // A little under twice the tile, enough for high-DPI screens.
    private const int AlertDecodeWidth = 192;

    private sealed class Shot(string path, DateTime taken)
    {
        public string Path { get; } = path;
        public DateTime Taken { get; } = taken;
        public BitmapSource? Thumb { get; set; }
        public Brush? ThumbBrush { get; set; }
        public bool Selected { get; set; }
    }

    /// <summary>What a thumbnail tile binds to. Fill and Stroke change in place, so a click or a loaded picture never rebuilds the list.</summary>
    private sealed class ShotRow(Shot shot, double width, double height) : System.ComponentModel.INotifyPropertyChanged
    {
        private Brush? _fill;
        private Brush? _stroke;

        public Shot Shot { get; } = shot;
        public double Width { get; } = width;
        public double Height { get; } = height;

        public Brush? Fill
        {
            get => _fill;
            set { _fill = value; PropertyChanged?.Invoke(this, new(nameof(Fill))); }
        }

        public Brush? Stroke
        {
            get => _stroke;
            set { _stroke = value; PropertyChanged?.Invoke(this, new(nameof(Stroke))); }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private bool _captureHidden;
    private ScreenshotSource? _screenshots;
    private DispatcherTimer? _shotTimer;
    private DispatcherTimer? _shotRecheckTimer;
    private int _shotRechecks;
    private readonly List<Shot> _shots = [];
    private bool _shotsVisible;
    private bool _shotDragging;
    private Shot? _shotPressed;
    private Point _shotPressPoint;

    private void SetUpScreenshots()
    {
        _shotTimer = new DispatcherTimer(ShotTime, DispatcherPriority.Normal, (_, _) =>
        {
            _shotTimer!.Stop();
            if (_hovering || _shotDragging)
            {
                _shotTimer.Start();
                return;
            }
            HideShots();
        }, Dispatcher);
        _shotTimer.Stop();

        ScreenshotDeleteButton.Click += async (_, _) => await DeleteShotsAsync();

        if (ScreenshotsEnabled)
            StartScreenshotSource();
    }

    /// <summary>False when the user turned screenshots off in the tray menu: no watcher, no alert, no tab.</summary>
    internal bool ScreenshotsEnabled => _state.Screenshots ?? true;

    private void StartScreenshotSource()
    {
        _screenshots = new ScreenshotSource(Dispatcher);
        _screenshots.Captured += OnScreenshot;
        _screenshots.Start();
    }

    /// <summary>Turns screenshots on or off and remembers it. Off also stops the folder watcher.</summary>
    internal void SetScreenshotsEnabled(bool enabled)
    {
        if (enabled == ScreenshotsEnabled)
            return;
        _state.Screenshots = enabled;
        _state.Save();
        Log.Info($"island screenshots {(enabled ? "on" : "off")}");
        if (enabled)
        {
            StartScreenshotSource();
            Update();
            return;
        }
        _screenshots?.Dispose();
        _screenshots = null;
        _shotRecheckTimer?.Stop();
        _shots.Clear();
        _shotsVisible = false;
        _shotTimer?.Stop();
        ClearLibrary();
        if (_hubTab == HubTab.Screenshots)
            RememberTab(HubTab.Home);
        Update();
    }

    /// <summary>
    /// While the alert shows, keep the island out of screenshots: a Win+PrtScn or Win+Shift+S taken
    /// then would otherwise capture the alert itself. It stays visible on screen; only captures skip it.
    /// </summary>
    private void SetCaptureHidden(bool hidden)
    {
        if (hidden == _captureHidden)
            return;
        _captureHidden = hidden;
        if (!NativeMethods.SetWindowDisplayAffinity(_hwnd, hidden ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE))
            Log.Warn($"screenshots: couldn't {(hidden ? "hide the island from" : "show the island in")} captures (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
    }

    private void StopScreenshots()
    {
        _shotTimer?.Stop();
        _shotRecheckTimer?.Stop();
        _screenshots?.Dispose();
    }

    private void OnScreenshot(string path)
    {
        Log.Info($"screenshot saved: {Path.GetFileName(path)}");
        // With the hub open there is no alert; its Screenshots tab shows the new one.
        if (_hubOpen)
        {
            if (_hubTab == HubTab.Screenshots)
                LoadLibrary();
            return;
        }
        var now = DateTime.Now;
        if (_shots.Count > 0 && now - _shots[^1].Taken > ShotWindow)
            _shots.Clear();
        var shot = new Shot(path, now);
        _shots.Add(shot);
        if (_shots.Count > MaxShots)
            _shots.RemoveAt(0);
        _shotsVisible = true;
        LoadThumbnail(shot);
        if (_hiddenForFullscreen)
        {
            // Windows counts Snipping Tool's selection overlay (Win+Shift+S) as a full-screen
            // app and the file is saved while it's still up. Show the alert once the island is
            // back, and look for that every second instead of waiting for the next focus change.
            WatchForIslandBack();
            return;
        }
        _shotTimer!.Stop();
        _shotTimer.Start();
        Update();
    }

    private void WatchForIslandBack()
    {
        _shotRechecks = 0;
        _shotRecheckTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
        {
            CheckFullscreen();
            if (!_hiddenForFullscreen || ++_shotRechecks >= 15)
                _shotRecheckTimer!.Stop();
        }, Dispatcher);
        _shotRecheckTimer.Start();
    }

    /// <summary>The island is back from a full-screen app: show screenshots taken meanwhile, if still fresh.</summary>
    private void ShowPendingShots()
    {
        _shotRecheckTimer?.Stop();
        var now = DateTime.Now;
        _shots.RemoveAll(s => now - s.Taken > PendingShotAge);
        if (_shots.Count == 0)
            _shotsVisible = false;
        if (!_shotsVisible)
            return;
        _shotTimer!.Stop();
        _shotTimer.Start();
        Update();
    }

    /// <summary>Decodes the picture small and off the UI thread; the file isn't kept open.</summary>
    private void LoadThumbnail(Shot shot) => Task.Run(() =>
    {
        var thumb = DecodeThumbnail(shot.Path, AlertDecodeWidth);
        Dispatcher.BeginInvoke(() =>
        {
            shot.Thumb = thumb;
            if (_shotsVisible && _shots.Contains(shot))
                FillScreenshot();
        });
    });

    /// <summary>The picture decoded to <paramref name="pixelWidth"/> pixels wide, or null.</summary>
    private static BitmapSource? DecodeThumbnail(string path, int pixelWidth)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = pixelWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            Log.Warn($"screenshots: couldn't read {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Sets a tile's picture (or a placeholder until it loads) and its outline (accent while selected).</summary>
    private void Look(ShotRow row)
    {
        var shot = row.Shot;
        if (shot.Thumb is not null && shot.ThumbBrush is null)
        {
            // High quality scaling keeps small text in a screenshot readable when it is shrunk.
            var brush = new ImageBrush(shot.Thumb) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            shot.ThumbBrush = Frozen(brush);
        }
        row.Fill = shot.ThumbBrush ?? (Brush)FindResource("IslandChip");
        row.Stroke = (Brush)FindResource(shot.Selected ? "Accent" : "IslandStroke");
    }

    private void FillScreenshot()
    {
        var count = _shots.Count;
        var thumbWidth = Math.Min(ThumbWidth, (ScreenshotMaxWidth - ScreenshotChrome - (count - 1) * ThumbGap) / count);
        ScreenshotView.Width = ScreenshotChrome + count * thumbWidth + (count - 1) * ThumbGap;

        var rows = _shots.Select(shot => new ShotRow(shot, thumbWidth, ThumbHeight)).ToList();
        foreach (var row in rows)
            Look(row);
        ScreenshotList.ItemsSource = rows;
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void HideShots(bool forget = false)
    {
        _shotsVisible = false;
        _shotTimer?.Stop();
        if (forget)
            _shots.Clear();
        Update();
    }

    // ---- Selecting and dragging ----

    private void Screenshot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _shotPressed = RowOf(sender)?.Shot;
        _shotPressPoint = e.GetPosition(this);
        // A double-click in the Screenshots tab opens the picture; the second press must not also toggle the selection.
        if (e.ClickCount == 2 && _shotPressed is Shot opened && _library.Contains(opened))
        {
            _shotPressed = null;
            if (FileActions.Open(opened.Path) is string error)
                Log.Warn(error);
        }
    }

    private void Screenshot_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _shotPressed is not Shot pressed)
            return;
        var moved = e.GetPosition(this) - _shotPressPoint;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _shotPressed = null;
        DragShots(pressed, (DependencyObject)sender);
    }

    /// <summary>A click that didn't turn into a drag selects or unselects the thumbnail.</summary>
    private void Screenshot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Handled, so a click on a tile doesn't also count as a click on the alert behind it.
        e.Handled = true;
        if (_shotPressed is not Shot pressed || RowOf(sender) is not { } row || row.Shot != pressed)
            return;
        _shotPressed = null;
        pressed.Selected = !pressed.Selected;
        if (_library.Contains(pressed))
        {
            Look(row);
            FillLibraryFooter();
        }
        else
            FillScreenshot();
    }

    private static ShotRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as ShotRow;

    private void DragShots(Shot pressed, DependencyObject source)
    {
        // The alert's screenshots and the Screenshots tab's are separate lists.
        var inTab = _library.Contains(pressed);
        var dragged = pressed.Selected ? (inTab ? _library : _shots).Where(s => s.Selected).ToList() : [pressed];
        var data = new DataObject(DataFormats.FileDrop, dragged.Select(s => s.Path).ToArray());
        _shotDragging = true;
        DragDropEffects result;
        try
        {
            result = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        }
        finally
        {
            _shotDragging = false;
        }
        Log.Info($"screenshot drag of {dragged.Count} file(s): {result}");
        if (inTab)
            return; // The files stay where they are; the tab keeps showing them.
        if (result == DragDropEffects.None)
        {
            // Cancelled or dropped nowhere: leave it, with a fresh chance to try again.
            _shotTimer!.Stop();
            _shotTimer.Start();
            return;
        }
        // Handed over: those are done; the other one, if any, stays for its own drag.
        _shots.RemoveAll(dragged.Contains);
        if (_shots.Count == 0)
            HideShots();
        else
        {
            _shotTimer!.Stop();
            _shotTimer.Start();
            Update();
        }
    }

    // ---- Delete ----

    /// <summary>What the buttons act on: the selection, or the newest screenshot when nothing is selected.</summary>
    private List<Shot> ShotTargets()
    {
        var selected = _shots.Where(s => s.Selected).ToList();
        return selected.Count > 0 ? selected : [_shots[^1]];
    }

    private async Task DeleteShotsAsync()
    {
        var targets = ShotTargets();
        // The Recycle Bin dialog (if Windows asks anything) shouldn't make the island let go of the alert.
        _shotDragging = true;
        bool ok;
        try
        {
            ok = await FileActions.RecycleAsync(_hwnd, targets.Select(s => s.Path).ToList());
        }
        finally
        {
            _shotDragging = false;
        }
        if (!ok)
            return;
        _shots.RemoveAll(targets.Contains);
        if (_shots.Count == 0)
            HideShots();
        else
            Update();
    }
}
