using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlideWidget.Shelf;

/// <summary>
/// Browses the user's pinned folders. Never navigates above a pinned folder, and
/// watches the current folder for changes only while the panel is open.
/// </summary>
public partial class FileShelfView : UserControl, IPanelContent
{
    private const double IconSize = 20;

    private readonly DispatcherTimer _refreshTimer;
    private IReadOnlyList<string> _pinnedFolders = [];
    private bool _showHidden;
    private bool _isOpen;
    private int _loadId;
    private ListCollectionView? _view;

    // Drag-out state, set on mouse down over an item.
    private Point? _dragStart;
    private ShelfItem? _pressedItem;
    private bool _deferredSelect;
    private FileSystemWatcher? _watcher;

    // Null while showing the pinned folders.
    private string? _root;
    private string? _current;

    public FileShelfView()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => { _refreshTimer!.Stop(); Reload(); }, Dispatcher);
        _refreshTimer.Stop();

        BackButton.Click += (_, _) => GoUp();
        SearchBox.TextChanged += (_, _) => OnFilterChanged();
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        Items.PreviewKeyDown += OnItemsKeyDown;
        Items.MouseDoubleClick += OnItemsDoubleClick;
        Items.PreviewMouseLeftButtonDown += OnItemsMouseDown;
        Items.PreviewMouseMove += OnItemsMouseMove;
        Items.PreviewMouseLeftButtonUp += OnItemsMouseUp;
        Items.SelectionChanged += (_, _) => UpdateStatus();
        ShowHome();
    }

    private bool AtHome => _current is null;

    void IPanelContent.Configure(PanelSettings panel, Settings settings)
    {
        _pinnedFolders = settings.Shelf.PinnedFolders;
        _showHidden = settings.Shelf.ShowHidden;
        // The folder being browsed may have been unpinned.
        if (_root is not null && !_pinnedFolders.Contains(_root, StringComparer.OrdinalIgnoreCase))
            ShowHome();
        else
            Reload();
    }

    void IPanelContent.Opened()
    {
        _isOpen = true;
        ShelfItem.IconPixels = (int)Math.Round(IconSize * VisualTreeHelper.GetDpi(this).DpiScaleX);
        Reload();
        StartWatching();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void IPanelContent.Closed()
    {
        _isOpen = false;
        StopWatching();
    }

    bool IPanelContent.HandleEscape()
    {
        if (SearchBox.Text.Length == 0)
            return false;
        SearchBox.Clear();
        return true;
    }

    private void ShowHome(string? select = null)
    {
        _root = null;
        _current = null;
        StopWatching();
        SearchBox.Clear();
        Show(_pinnedFolders.Select(path => new ShelfItem
        {
            Name = DisplayName(path),
            FullPath = path,
            IsFolder = true,
            IsPinned = true,
        }).ToList(), select is null ? [] : [select]);
    }

    private void Navigate(string root, string folder, string? select = null)
    {
        _root = root;
        _current = folder;
        SearchBox.Clear();
        Reload(select is null ? null : [select]);
        if (_isOpen)
            StartWatching();
        Log.Info($"shelf browsing {folder}");
    }

    private void GoUp()
    {
        if (AtHome)
            return;
        var from = _current!;
        if (SamePath(from, _root!))
            ShowHome(select: from);
        else
            Navigate(_root!, Path.GetDirectoryName(from)!, select: from);
    }

    private void Open(ShelfItem item)
    {
        if (item.IsPinned)
            Navigate(item.FullPath, item.FullPath);
        else if (item.IsFolder)
            Navigate(_root!, item.FullPath);
        // Opening files comes with the file actions (milestone 8).
    }

    /// <summary>Re-lists the current folder in the background, keeping the selection.</summary>
    private async void Reload(IReadOnlyCollection<string>? select = null)
    {
        if (AtHome)
        {
            ShowHome();
            return;
        }

        var id = ++_loadId;
        var folder = _current!;
        var keep = select ?? Items.SelectedItems.Cast<ShelfItem>().Select(i => i.FullPath).ToList();
        var showHidden = _showHidden;
        var items = await Task.Run(() => List(folder, showHidden));
        if (id != _loadId)
            return; // A newer navigation or refresh won.

        if (items is null)
        {
            // The folder was deleted or renamed: fall back to the nearest folder that still exists.
            Log.Warn($"shelf folder {folder} is gone");
            var parent = Path.GetDirectoryName(folder);
            if (parent is not null && !SamePath(folder, _root!) && IsInside(parent, _root!))
                Navigate(_root!, parent);
            else
                ShowHome();
            return;
        }
        Show(items, keep);
    }

    private static List<ShelfItem>? List(string folder, bool showHidden)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            };
            var items = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options)
                .Select(info => new ShelfItem
                {
                    Name = info.Name,
                    FullPath = info.FullName,
                    IsFolder = info is DirectoryInfo,
                    Detail = info is FileInfo file ? ShelfItem.FormatSize(file.Length) : null,
                })
                .ToList();
            // Folders first, then names in Explorer's natural order ("file2" before "file10").
            items.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : StrCmpLogicalW(a.Name, b.Name));
            return items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Show(List<ShelfItem> items, IReadOnlyCollection<string> select)
    {
        _view = new ListCollectionView(items) { Filter = Matches };
        Items.ItemsSource = _view;
        foreach (var item in items.Where(i => select.Contains(i.FullPath, StringComparer.OrdinalIgnoreCase)))
            Items.SelectedItems.Add(item);
        if (Items.SelectedItem is not null)
            Items.ScrollIntoView(Items.SelectedItem);

        BackButton.Visibility = AtHome ? Visibility.Collapsed : Visibility.Visible;
        LocationText.Text = AtHome ? "Pinned folders" : Breadcrumb();
        UpdateStatus();
    }

    private bool Matches(object item) =>
        SearchBox.Text.Length == 0 || ((ShelfItem)item).Name.Contains(SearchBox.Text, StringComparison.CurrentCultureIgnoreCase);

    private void OnFilterChanged()
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _view?.Refresh();
        UpdateStatus();
    }

    private string Breadcrumb()
    {
        var relative = Path.GetRelativePath(_root!, _current!);
        var parts = new List<string> { DisplayName(_root!) };
        if (relative != ".")
            parts.AddRange(relative.Split(Path.DirectorySeparatorChar));
        return string.Join("  ›  ", parts);
    }

    private void UpdateStatus()
    {
        var count = _view?.Count ?? 0;
        var noun = AtHome ? (count == 1 ? "pinned folder" : "pinned folders") : (count == 1 ? "item" : "items");
        var text = Items.SelectedItems.Count > 1 ? $"{Items.SelectedItems.Count} of {count} {noun} selected" : $"{count} {noun}";
        if (SearchBox.Text.Length > 0)
            text += " match the filter";
        if (AtHome && _pinnedFolders.Count == 0)
            text = "No pinned folders. Add some under shelf.pinnedFolders in the config.";
        StatusText.Text = text;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down when Items.Items.Count > 0:
                if (Items.SelectedIndex < 0)
                    Items.SelectedIndex = 0;
                FocusSelectedItem();
                e.Handled = true;
                break;
            case Key.Enter when Items.Items.Count > 0:
                Open((ShelfItem)(Items.SelectedItem ?? Items.Items[0]));
                e.Handled = true;
                break;
            case Key.Back when SearchBox.Text.Length == 0:
                GoUp();
                e.Handled = true;
                break;
        }
    }

    private void OnItemsKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when Items.SelectedItem is ShelfItem item:
                Open(item);
                e.Handled = true;
                break;
            case Key.Back:
                GoUp();
                e.Handled = true;
                break;
            case Key.Up when Items.SelectedIndex == 0 && Keyboard.Modifiers == ModifierKeys.None:
                SearchBox.Focus();
                e.Handled = true;
                break;
        }
    }

    private void OnItemsMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        _deferredSelect = false;
        _pressedItem = ItemUnderMouse(e);
        if (AtHome || _pressedItem is null)
            return;
        _dragStart = e.GetPosition(Items);

        // Pressing on an item of a multi-selection would normally reselect just that
        // item; hold off until mouse up so the whole selection can be dragged.
        if (e.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None
            && Items.SelectedItems.Count > 1 && Items.SelectedItems.Contains(_pressedItem))
        {
            _deferredSelect = true;
            e.Handled = true;
            Items.Focus();
        }
    }

    private void OnItemsMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not Point start || e.LeftButton != MouseButtonState.Pressed)
            return;
        var moved = e.GetPosition(Items) - start;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _dragStart = null;
        _deferredSelect = false;
        DragOut(_pressedItem!);
    }

    // Pinned folders open on a single click; inside a folder a click selects and a double-click opens.
    private void OnItemsMouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        if (_deferredSelect && _pressedItem is not null)
        {
            // It was a plain click after all: select just that item.
            _deferredSelect = false;
            Items.SelectedItems.Clear();
            Items.SelectedItem = _pressedItem;
            return;
        }
        if (AtHome && Keyboard.Modifiers == ModifierKeys.None && ItemUnderMouse(e) is ShelfItem item)
            Open(item);
    }

    /// <summary>
    /// Starts a standard Windows file drag (CF_HDROP) of the selection, or of the
    /// pressed item if it isn't selected. Copy only, so nothing leaves the pinned folders.
    /// </summary>
    private void DragOut(ShelfItem pressed)
    {
        var items = Items.SelectedItems.Contains(pressed) ? Items.SelectedItems.Cast<ShelfItem>().ToList() : [pressed];
        var paths = items.Select(i => i.FullPath).ToArray();
        var panel = Window.GetWindow(this) as PanelWindow;

        Log.Info($"shelf drag started: {paths.Length} item(s) from {_current}");
        panel?.BeginDrag();
        var result = DragDropEffects.None;
        try
        {
            result = DragDrop.DoDragDrop(Items, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Log.Error("shelf drag failed", ex);
        }
        finally
        {
            panel?.EndDrag(dropped: result != DragDropEffects.None);
        }
        Log.Info($"shelf drag ended: {(result == DragDropEffects.None ? "cancelled or refused" : result.ToString())}");
    }

    private void OnItemsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!AtHome && ItemUnderMouse(e) is ShelfItem item)
            Open(item);
    }

    private ShelfItem? ItemUnderMouse(MouseEventArgs e) =>
        (ItemsControl.ContainerFromElement(Items, (DependencyObject)e.OriginalSource) as ListBoxItem)?.DataContext as ShelfItem;

    private void FocusSelectedItem()
    {
        Items.UpdateLayout();
        (Items.ItemContainerGenerator.ContainerFromIndex(Items.SelectedIndex) as ListBoxItem)?.Focus();
    }

    private void StartWatching()
    {
        StopWatching();
        if (AtHome)
            return;
        try
        {
            _watcher = new FileSystemWatcher(_current!)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            _watcher.Created += OnFolderChanged;
            _watcher.Deleted += OnFolderChanged;
            _watcher.Changed += OnFolderChanged;
            _watcher.Renamed += OnFolderChanged;
            _watcher.Error += (_, args) =>
            {
                Log.Warn($"shelf watcher error: {args.GetException().Message}");
                OnFolderChanged(null, null!);
            };
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Log.Warn($"shelf can't watch {_current}: {ex.Message}");
        }
    }

    private void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        _refreshTimer.Stop();
    }

    // Watcher events arrive on a pool thread, often in bursts; refresh once they settle.
    private void OnFolderChanged(object? sender, FileSystemEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (_watcher is null)
            return;
        _refreshTimer.Stop();
        _refreshTimer.Start();
    });

    private static string DisplayName(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!relative.StartsWith("..") && !Path.IsPathRooted(relative));
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);
}
