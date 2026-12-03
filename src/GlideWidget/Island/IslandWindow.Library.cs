using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using GlideWidget.Shelf;

namespace GlideWidget.Island;

/// <summary>
/// The hub's Screenshots tab: the newest screenshots in the Windows Screenshots folder, by day,
/// as a grid. It holds what the transient alert can't: the folder is the store, so nothing is
/// saved by the app. Tiles, selection and drag-out are shared with the alert (see
/// IslandWindow.Screenshots.cs). The folder is listed when the tab is first shown and when a
/// new screenshot arrives; thumbnails are decoded small, a few at a time, and dropped when the hub closes.
/// </summary>
public partial class IslandWindow
{
    private const int LibraryMax = 30;

    // Three to a row in the 528 wide body (3 x (160 + gap) leaves room for the scroll bar), big
    // enough to tell screenshots apart. Decoded at twice the tile's width, so it stays sharp on
    // screens scaled to 125% or 150%.
    private const double LibraryTileWidth = 160;
    private const double LibraryTileHeight = 100;
    private const int LibraryDecodeWidth = (int)(LibraryTileWidth * 2);
    private const int LibraryColumns = 3;

    // The list shows this many rows (3 x 2), then scrolls, and ends on a whole row instead of
    // halfway through a picture. These sizes mirror the XAML: the ShotTile's bottom margin and
    // the day heading's height plus its SectionLabel margin.
    private const int LibraryVisibleRows = 2;
    private const double LibraryTileGap = 8;
    private const double LibraryRowHeight = LibraryTileHeight + LibraryTileGap;
    private const double LibraryHeadingHeight = 16 + 8;

    /// <summary>One day heading and its tiles.</summary>
    private sealed record LibraryGroup(string Name, List<ShotRow> Rows);

    private readonly List<Shot> _library = [];
    private readonly List<ShotRow> _libraryRows = [];
    private bool _libraryLoaded;
    private int _libraryLoadId;

    private void SetUpLibrary()
    {
        ScreenshotsTabButton.Click += (_, _) => SelectTab(HubTab.Screenshots);
        LibraryShowButton.Click += (_, _) => ShowLibrarySelection();
        LibraryDeleteButton.Click += async (_, _) => await DeleteLibrarySelectionAsync();
        LibraryClearButton.Click += (_, _) => ClearLibrarySelection();
        LibraryScroll.PreviewMouseWheel += OnScrollWheel;
        TodayTodoScroll.PreviewMouseWheel += OnScrollWheel;
        // A click on the alert itself (tiles and Delete handle their own) leads to the tab.
        ScreenshotView.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled)
                return;
            HideShots();
            OpenHub(HubTab.Screenshots);
        };
    }

    /// <summary>
    /// Scrolls in proportion to the wheel or touchpad movement, as the shelf does. WPF on its own
    /// treats every event as a full notch, so a light touchpad swipe, which sends many small
    /// events, jumped far too much.
    /// </summary>
    private static void OnScrollWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
            return;
        // One notch (delta 120) moves the Windows "lines per notch" setting at 16 px a line.
        var lines = SystemParameters.WheelScrollLines;
        var pixelsPerNotch = lines > 0 ? lines * 16.0 : viewer.ViewportHeight;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta * pixelsPerNotch / 120.0);
        e.Handled = true;
    }

    private void FillScreenshotsTab()
    {
        if (!_libraryLoaded)
            LoadLibrary();
    }

    /// <summary>Forgets the list and the thumbnails (and cancels a load in progress) when the hub closes.</summary>
    private void ClearLibrary()
    {
        _libraryLoaded = false;
        _libraryLoadId++;
        _library.Clear();
        _libraryRows.Clear();
        LibraryGroups.ItemsSource = null;
    }

    /// <summary>Lists the folder off the UI thread, shows the tiles, then fills in the pictures.</summary>
    private void LoadLibrary()
    {
        _libraryLoaded = true;
        var id = ++_libraryLoadId;
        Task.Run(() =>
        {
            var files = ListScreenshots();
            Dispatcher.BeginInvoke(() =>
            {
                if (id == _libraryLoadId)
                    ApplyLibrary(files, id);
            });
        });
    }

    private static List<(string Path, DateTime Time)> ListScreenshots()
    {
        try
        {
            var folder = ScreenshotSource.FolderPath();
            if (folder is null || !Directory.Exists(folder))
                return [];
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => ScreenshotSource.IsImage(f.Name))
                .OrderByDescending(f => f.LastWriteTime)
                .Take(LibraryMax)
                .Select(f => (f.FullName, f.LastWriteTime))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"screenshots: couldn't list the folder: {ex.Message}");
            return [];
        }
    }

    private void ApplyLibrary(List<(string Path, DateTime Time)> files, int id)
    {
        // A reload (a new screenshot arrived) keeps what is selected and what is already decoded.
        var known = _library.ToDictionary(s => s.Path);
        _library.Clear();
        foreach (var (path, time) in files)
            _library.Add(known.TryGetValue(path, out var shot) ? shot : new Shot(path, time));
        RebuildLibrary();
        Log.Info($"screenshots tab: {_library.Count} screenshot(s)");

        var missing = _library.Where(s => s.Thumb is null).ToList();
        if (missing.Count > 0)
            LoadLibraryThumbnails(missing, id);
    }

    private void RebuildLibrary()
    {
        _libraryRows.Clear();
        var today = DateTime.Today;
        var groups = new List<LibraryGroup>();
        foreach (var shot in _library)
        {
            var name = shot.Taken.Date == today ? "Today" : shot.Taken.Date == today.AddDays(-1) ? "Yesterday" : "Earlier";
            if (groups.Count == 0 || groups[^1].Name != name)
                groups.Add(new LibraryGroup(name, []));
            var row = new ShotRow(shot, LibraryTileWidth, LibraryTileHeight);
            Look(row);
            _libraryRows.Add(row);
            groups[^1].Rows.Add(row);
        }
        LibraryGroups.ItemsSource = groups;
        LibraryScroll.MaxHeight = WholeRowsHeight(groups);
        LibraryScroll.Visibility = _library.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LibraryEmpty.Visibility = _library.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FillLibraryFooter();
        // The list arrives after the hub has sized itself to the empty tab (or a delete shortened
        // it), so the shell has to measure again or it clips the tiles at the old height.
        if (_hubOpen && _hubTab == HubTab.Screenshots)
            Update();
    }

    /// <summary>The list's height: the first <see cref="LibraryVisibleRows"/> rows of tiles, with the day headings above them.</summary>
    private static double WholeRowsHeight(List<LibraryGroup> groups)
    {
        var height = 0.0;
        var rows = 0;
        foreach (var group in groups)
        {
            if (rows == LibraryVisibleRows)
                break;
            var shown = Math.Min((group.Rows.Count + LibraryColumns - 1) / LibraryColumns, LibraryVisibleRows - rows);
            height += LibraryHeadingHeight + shown * LibraryRowHeight;
            rows += shown;
        }
        return height;
    }

    /// <summary>Decodes in order on one thread and hands the pictures over in small batches.</summary>
    private void LoadLibraryThumbnails(List<Shot> shots, int id) => Task.Run(() =>
    {
        var batch = new List<(Shot Shot, BitmapSource Thumb)>();
        foreach (var shot in shots)
        {
            if (id != _libraryLoadId)
                return;
            if (DecodeThumbnail(shot.Path, LibraryDecodeWidth) is BitmapSource thumb)
                batch.Add((shot, thumb));
            if (batch.Count >= 6)
            {
                ShowLibraryThumbnails(batch, id);
                batch = [];
            }
        }
        if (batch.Count > 0)
            ShowLibraryThumbnails(batch, id);
    });

    private void ShowLibraryThumbnails(List<(Shot Shot, BitmapSource Thumb)> batch, int id) => Dispatcher.BeginInvoke(() =>
    {
        if (id != _libraryLoadId)
            return;
        foreach (var (shot, thumb) in batch)
        {
            shot.Thumb = thumb;
            if (_libraryRows.FirstOrDefault(r => r.Shot == shot) is { } row)
                Look(row);
        }
    });

    private void FillLibraryFooter()
    {
        var selected = _library.Where(s => s.Selected).ToList();
        LibraryCount.Text = _library.Count == 0 ? "" : _library.Count == 1 ? "1 screenshot" : $"{_library.Count} screenshots";
        LibraryCount.Visibility = selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibrarySelection.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LibrarySelectionText.Text = $"{selected.Count} selected";
        LibrarySelectionSize.Text = ShelfItem.FormatSize(selected.Sum(SizeOf));
    }

    private static long SizeOf(Shot shot)
    {
        try
        {
            var file = new FileInfo(shot.Path);
            return file.Exists ? file.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private void ClearLibrarySelection()
    {
        foreach (var shot in _library)
            shot.Selected = false;
        foreach (var row in _libraryRows)
            Look(row);
        FillLibraryFooter();
    }

    /// <summary>Opens Explorer with the first selected screenshot highlighted.</summary>
    private void ShowLibrarySelection()
    {
        if (_library.FirstOrDefault(s => s.Selected) is { } shot)
            FileActions.ShowInExplorer(shot.Path);
    }

    private async Task DeleteLibrarySelectionAsync()
    {
        var targets = _library.Where(s => s.Selected).ToList();
        if (targets.Count == 0)
            return;
        // Windows may ask something (a file that can't be recycled); the hub mustn't close under it.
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
        _library.RemoveAll(targets.Contains);
        RebuildLibrary();
    }
}
