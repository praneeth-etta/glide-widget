using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GlideWidget.Shelf;

/// <summary>
/// Browses the user's pinned folders and acts on their files. Never navigates above a
/// pinned folder, and watches the current folder for changes only while the panel is open.
/// </summary>
public partial class FileShelfView : UserControl, IPanelContent
{
    private enum SortOrder
    {
        Newest,
        Name,
    }

    private const double IconSize = 20;

    // Opening more files than this at once asks first.
    private const int OpenWithoutAsking = 5;

    // Counting a subfolder's items stops here ("999+ items").
    private const int CountLimit = 999;

    // Subfolder item counts, with the folder's modified time when counted. Adding, removing
    // or renaming an item inside a folder changes its modified time, so a count is redone
    // only then, not on every refresh (each open and each change in the browsed folder).
    // Listing runs on pool threads, hence the concurrent dictionary.
    private static readonly ConcurrentDictionary<string, (DateTime Modified, string Text)> Counts =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _messageTimer;
    private IReadOnlyList<string> _pinnedFolders = [];
    private bool _showHidden;
    private SortOrder _sort = SortOrder.Newest;
    private bool _isOpen;
    private int _loadId;
    private ListCollectionView? _view;

    // Drag-out state, set on mouse down over an item.
    private Point? _dragStart;
    private ShelfItem? _pressedItem;
    private bool _deferredSelect;
    private FileSystemWatcher? _watcher;

    // The item whose name is being edited, the action waiting for confirmation,
    // and a message shown in the status line for a few seconds.
    private ShelfItem? _renaming;
    private Func<Task>? _pendingAction;
    private string? _message;

    // The pinned folder being browsed and the folder inside it; null when nothing is pinned.
    private string? _root;
    private string? _current;

    public FileShelfView()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) =>
            {
                // Re-listing would throw away a name being typed; wait for the rename to finish.
                if (_renaming is not null)
                    return;
                _refreshTimer!.Stop();
                _ = Reload();
            }, Dispatcher);
        _refreshTimer.Stop();
        _messageTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background,
            (_, _) => { _messageTimer!.Stop(); _message = null; UpdateStatus(); }, Dispatcher);
        _messageTimer.Stop();

        BackButton.Click += (_, _) => GoUp();
        NewFolderButton.Click += (_, _) => _ = NewFolder();
        ExplorerButton.Click += (_, _) => OpenInExplorer();
        MoreButton.Click += (_, _) => ShowMoreMenu();
        SortButton.Click += (_, _) => ToggleSort();
        ClearFilterButton.Click += (_, _) => { SearchBox.Clear(); SearchBox.Focus(); };
        EmptyPinButton.Click += (_, _) => PinFolder();
        CopySelectionButton.Click += (_, _) => CopySelection(cut: false);
        CutSelectionButton.Click += (_, _) => CopySelection(cut: true);
        DeleteSelectionButton.Click += (_, _) => DeleteSelection();
        ClearSelectionButton.Click += (_, _) => { Items.SelectedItems.Clear(); SearchBox.Focus(); };
        PreviewKeyDown += OnShelfKeyDown;
        SearchBox.TextChanged += (_, _) => OnFilterChanged();
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        Items.PreviewKeyDown += OnItemsKeyDown;
        Items.MouseDoubleClick += OnItemsDoubleClick;
        Items.PreviewMouseLeftButtonDown += OnItemsMouseDown;
        Items.PreviewMouseMove += OnItemsMouseMove;
        Items.PreviewMouseLeftButtonUp += OnItemsMouseUp;
        Items.PreviewMouseWheel += OnItemsMouseWheel;
        Items.SelectionChanged += (_, _) => UpdateStatus();
        Items.ContextMenuOpening += OnContextMenuOpening;
        // A menu must exist for ContextMenuOpening to fire; the real one is built when it opens.
        Items.ContextMenu = new ContextMenu();
        ConfirmOk.Click += async (_, _) => await Confirm();
        ConfirmCancel.Click += (_, _) => CancelConfirm();
        ShowNothingPinned();
    }

    private bool HasFolder => _current is not null;

    bool IPanelContent.HasOwnHeader => true;

    void IPanelContent.Configure(PanelSettings panel, Settings settings)
    {
        _showHidden = settings.Shelf.ShowHidden;
        SetPinnedFolders(settings.Shelf.PinnedFolders);
    }

    /// <summary>Updates the chips; if the folder being browsed was unpinned, moves to the first pin.</summary>
    private void SetPinnedFolders(IReadOnlyList<string> folders)
    {
        _pinnedFolders = folders;
        if (_root is not null && _pinnedFolders.Contains(_root, StringComparer.OrdinalIgnoreCase))
        {
            UpdateChips();
            _ = Reload();
        }
        else if (_pinnedFolders.Count > 0)
            Navigate(_pinnedFolders[0], _pinnedFolders[0]);
        else
            ShowNothingPinned();
    }

    void IPanelContent.Opened()
    {
        _isOpen = true;
        ShelfItem.IconPixels = (int)Math.Round(IconSize * VisualTreeHelper.GetDpi(this).DpiScaleX);
        _ = Reload();
        StartWatching();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    void IPanelContent.Closed()
    {
        _isOpen = false;
        CancelConfirm();
        StopWatching();
    }

    // Esc backs out of whatever is in progress before it closes the panel.
    bool IPanelContent.HandleEscape()
    {
        if (_renaming is not null)
        {
            CancelRename();
            return true;
        }
        if (_pendingAction is not null)
        {
            CancelConfirm();
            return true;
        }
        if (SearchBox.Text.Length == 0)
            return false;
        SearchBox.Clear();
        return true;
    }

    private PanelWindow? Panel => Window.GetWindow(this) as PanelWindow;

    private List<ShelfItem> SelectedItems() => Items.SelectedItems.Cast<ShelfItem>().ToList();

    private void ShowNothingPinned()
    {
        _root = null;
        _current = null;
        CancelConfirm();
        StopWatching();
        SearchBox.Clear();
        UpdateChips();
        Show([], []);
    }

    private void Navigate(string root, string folder, string? select = null)
    {
        var switched = _root is null || !SamePath(root, _root);
        _root = root;
        _current = folder;
        CancelConfirm();
        SearchBox.Clear();
        if (switched)
            UpdateChips();
        _ = Reload(select is null ? null : [select]);
        if (_isOpen)
            StartWatching();
        Log.Info($"shelf browsing {folder}");
    }

    private void GoUp()
    {
        if (!HasFolder || SamePath(_current!, _root!))
            return;
        var from = _current!;
        Navigate(_root!, Path.GetDirectoryName(from)!, select: from);
    }

    private void Open(ShelfItem item)
    {
        if (item.IsFolder)
            Navigate(_root!, item.FullPath);
        else
            OpenFiles([item]);
    }

    /// <summary>Re-lists the current folder in the background, keeping the selection.</summary>
    private async Task Reload(IReadOnlyCollection<string>? select = null)
    {
        if (!HasFolder)
            return;

        var id = ++_loadId;
        var folder = _current!;
        var keep = select ?? Items.SelectedItems.Cast<ShelfItem>().Select(i => i.FullPath).ToList();
        var showHidden = _showHidden;
        var sort = _sort;
        var items = await Task.Run(() => List(folder, showHidden, sort, DateTime.Now));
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
                ShowNothingPinned();
            return;
        }
        Show(items, keep);
    }

    private static List<ShelfItem>? List(string folder, bool showHidden, SortOrder sort, DateTime now)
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
                    Modified = info.LastWriteTime,
                    Size = info is FileInfo file ? file.Length : 0,
                })
                .ToList();

            // Newest first mixes folders in by date, so a new download is always near the
            // top. By name puts folders first, in Explorer's natural order ("file2" before "file10").
            if (sort == SortOrder.Newest)
                items.Sort((a, b) => b.Modified.CompareTo(a.Modified));
            else
                items.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : StrCmpLogicalW(a.Name, b.Name));
            foreach (var item in items)
            {
                item.Group = DateGroup(item.Modified, now);
                item.Detail = item.IsFolder ? ItemCount(item.FullPath, item.Modified, options)
                    : sort == SortOrder.Newest ? RelativeTime(item.Modified, now)
                    : ShelfItem.FormatSize(item.Size);
            }
            return items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ItemCount(string folder, DateTime modified, EnumerationOptions options)
    {
        // Hidden items count only when shown, so the setting is part of the key.
        var key = $"{options.AttributesToSkip}|{folder}";
        if (Counts.TryGetValue(key, out var cached) && cached.Modified == modified)
            return cached.Text;
        try
        {
            var count = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).Take(CountLimit + 1).Count();
            var text = count switch
            {
                0 => "Empty",
                1 => "1 item",
                > CountLimit => $"{CountLimit}+ items",
                _ => $"{count} items",
            };
            Counts[key] = (modified, text);
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Thresholds are checked newest first, so a list sorted newest first gets its groups in order.
    private static string DateGroup(DateTime time, DateTime now)
    {
        var today = now.Date;
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7)); // Monday
        var monthStart = new DateTime(today.Year, today.Month, 1);
        if (time >= today)
            return "Today";
        if (time >= today.AddDays(-1))
            return "Yesterday";
        if (time >= weekStart)
            return "Earlier this week";
        if (time >= weekStart.AddDays(-7))
            return "Last week";
        if (time >= monthStart)
            return "Earlier this month";
        if (time >= monthStart.AddMonths(-1))
            return "Last month";
        if (time >= new DateTime(today.Year, 1, 1))
            return "Earlier this year";
        return "Older";
    }

    // "3 min" and "2 h" today, a time yesterday, a weekday this week, then a date.
    private static string RelativeTime(DateTime time, DateTime now)
    {
        var culture = CultureInfo.CurrentCulture;
        if (time >= now.Date)
        {
            var ago = now - time;
            return ago.TotalMinutes < 1 ? "now" : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min" : $"{(int)ago.TotalHours} h";
        }
        if (time >= now.Date.AddDays(-1))
            return time.ToString("t", culture);
        if (time >= now.Date.AddDays(-6))
            return time.ToString("ddd", culture);
        return time.ToString(time.Year == now.Year ? "d MMM" : "d MMM yyyy", culture);
    }

    private void Show(List<ShelfItem> items, IReadOnlyCollection<string> select)
    {
        _view = new ListCollectionView(items) { Filter = Matches };
        if (_sort == SortOrder.Newest)
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ShelfItem.Group)));
        Items.ItemsSource = _view;
        foreach (var item in items.Where(i => select.Contains(i.FullPath, StringComparer.OrdinalIgnoreCase)))
            Items.SelectedItems.Add(item);
        if (Items.SelectedItem is not null)
            Items.ScrollIntoView(Items.SelectedItem);

        BackButton.IsEnabled = HasFolder && !SamePath(_current!, _root!);
        NewFolderButton.IsEnabled = ExplorerButton.IsEnabled = HasFolder;
        FilterBox.IsEnabled = HasFolder;
        SortText.Text = _sort == SortOrder.Newest ? "Newest first" : "Name";
        UpdateLocation();
        OnFilterChanged();
    }

    private bool Matches(object item) =>
        SearchBox.Text.Length == 0 || ((ShelfItem)item).Name.Contains(SearchBox.Text, StringComparison.CurrentCultureIgnoreCase);

    private void OnFilterChanged()
    {
        var filtering = SearchBox.Text.Length > 0;
        SearchPlaceholder.Visibility = filtering ? Visibility.Collapsed : Visibility.Visible;
        SearchPlaceholder.Text = HasFolder ? $"Filter {DisplayName(_current!)}" : "Filter";
        ClearFilterButton.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
        _view?.Refresh();
        MatchCount.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
        if (filtering && _view is not null)
            MatchCount.Text = $"{_view.Count} of {_view.SourceCollection.Cast<object>().Count()}";
        UpdateStatus();
    }

    /// <summary>"Downloads › Invoices": the parents muted, the current folder in bold.</summary>
    private void UpdateLocation()
    {
        LocationText.Inlines.Clear();
        if (!HasFolder)
        {
            LocationText.Inlines.Add(new Run("File shelf") { FontWeight = FontWeights.SemiBold });
            return;
        }
        var relative = Path.GetRelativePath(_root!, _current!);
        var parts = new List<string> { DisplayName(_root!) };
        if (relative != ".")
            parts.AddRange(relative.Split(Path.DirectorySeparatorChar));
        for (var i = 0; i < parts.Count - 1; i++)
        {
            var parent = new Run(parts[i]);
            parent.SetResourceReference(TextElement.ForegroundProperty, "TextTertiary");
            var separator = new Run("  ›  ");
            separator.SetResourceReference(TextElement.ForegroundProperty, "TextTertiary");
            LocationText.Inlines.Add(parent);
            LocationText.Inlines.Add(separator);
        }
        LocationText.Inlines.Add(new Run(parts[^1]) { FontWeight = FontWeights.SemiBold });
    }

    /// <summary>One chip per pinned folder, the browsed one highlighted, then "+" to pin another.</summary>
    private void UpdateChips()
    {
        Chips.Children.Clear();
        var chipStyle = (Style)FindResource("Chip");
        for (var i = 0; i < _pinnedFolders.Count; i++)
        {
            var folder = _pinnedFolders[i];
            var chip = new Button
            {
                Content = DisplayName(folder),
                Style = chipStyle,
                Tag = _root is not null && SamePath(folder, _root) ? "active" : null,
                ToolTip = i < 9 ? $"{folder} (Ctrl+{i + 1})" : folder,
            };
            chip.Click += (_, _) => Navigate(folder, folder);
            chip.ContextMenu = new ContextMenu();
            chip.ContextMenuOpening += (_, e) => chip.ContextMenu = PinnedFolderMenu(folder);
            Chips.Children.Add(chip);
        }
        var add = new Button { Style = (Style)FindResource("AddChip"), ToolTip = "Pin a folder" };
        add.Click += (_, _) => PinFolder();
        Chips.Children.Add(add);
        Chips.Visibility = _pinnedFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleSort()
    {
        _sort = _sort == SortOrder.Newest ? SortOrder.Name : SortOrder.Newest;
        Log.Info($"shelf sort {_sort}");
        _ = Reload();
    }

    private void OpenInExplorer()
    {
        if (HasFolder && FileActions.Open(_current!) is string error)
            ShowMessage(error);
    }

    /// <summary>
    /// Bottom of the panel: the confirmation sheet while asking, the selection bar when
    /// several items are selected, otherwise the footer with counts or a message.
    /// </summary>
    private void UpdateStatus()
    {
        var asking = _pendingAction is not null;
        var selected = SelectedItems();
        var selecting = !asking && _renaming is null && _message is null && selected.Count > 1;
        ConfirmSheet.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        SelectionBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = asking || selecting ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in new UIElement[] { Header, Chips, FilterBox, Items })
            part.Opacity = asking ? 0.4 : 1;

        if (selecting)
        {
            SelectionTitle.Text = $"{selected.Count} selected";
            var files = selected.Where(i => !i.IsFolder).ToList();
            var size = files.Count > 0 ? ShelfItem.FormatSize(files.Sum(i => i.Size)) : "Folders only";
            SelectionDetail.Text = $"{size} · drag out to share";
        }

        var all = _view?.SourceCollection.Cast<ShelfItem>().ToList() ?? [];
        SortButton.Visibility = HasFolder && _renaming is null && _message is null ? Visibility.Visible : Visibility.Collapsed;
        if (_renaming is not null)
            StatusText.Text = "Renaming · Enter to save · Esc to cancel";
        else if (_message is not null)
            StatusText.Text = _message;
        else if (!HasFolder)
            StatusText.Text = "";
        else
        {
            var folders = all.Count(i => i.IsFolder);
            var files = all.Count - folders;
            StatusText.Text = all.Count == 0 ? "Empty folder"
                : string.Join(" · ", new[] { Count(folders, "folder"), Count(files, "file") }.Where(t => t is not null));
        }

        // Empty states: nothing pinned, an empty folder, or no matches.
        var visible = _view?.Count ?? 0;
        EmptyState.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPinButton.Visibility = HasFolder ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = !HasFolder ? "No pinned folders yet. Pin the folders you grab files from most, like Downloads."
            : all.Count == 0 ? "This folder is empty."
            : $"Nothing here matches \u201c{SearchBox.Text}\u201d.";

        static string? Count(int n, string noun) => n == 0 ? null : n == 1 ? $"1 {noun}" : $"{n} {noun}s";
    }

    // Ctrl+1 to Ctrl+9 jump to a pinned folder, wherever the focus is.
    private void OnShelfKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key < Key.D1 || e.Key > Key.D9 || _renaming is not null)
            return;
        var index = e.Key - Key.D1;
        if (index < _pinnedFolders.Count)
        {
            Navigate(_pinnedFolders[index], _pinnedFolders[index]);
            SearchBox.Focus();
            e.Handled = true;
        }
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
            case Key.Enter when _pendingAction is not null:
                _ = Confirm();
                e.Handled = true;
                break;
            case Key.Enter when Items.Items.Count > 0:
                Open((ShelfItem)(Items.SelectedItem ?? Items.Items[0]));
                e.Handled = true;
                break;
            case Key.N when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                _ = NewFolder();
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
        // Keys typed into the rename box are its own.
        if (e.OriginalSource is TextBox)
            return;

        var modifiers = Keyboard.Modifiers;
        var handled = true;
        switch (e.Key)
        {
            case Key.Enter when _pendingAction is not null:
                _ = Confirm();
                break;
            case Key.Enter:
                OpenSelection();
                break;
            case Key.Back:
                GoUp();
                break;
            case Key.Up when Items.SelectedIndex == 0 && modifiers == ModifierKeys.None:
                SearchBox.Focus();
                break;
            case Key.Delete when modifiers == ModifierKeys.None:
                DeleteSelection();
                break;
            case Key.F2:
                BeginRename();
                break;
            case Key.C when modifiers == ModifierKeys.Control:
                CopySelection(cut: false);
                break;
            case Key.X when modifiers == ModifierKeys.Control:
                CopySelection(cut: true);
                break;
            case Key.V when modifiers == ModifierKeys.Control:
                _ = Paste();
                break;
            case Key.N when modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                _ = NewFolder();
                break;
            case Key.System when e.SystemKey == Key.Enter:
                ShowProperties();
                break;
            default:
                handled = false;
                break;
        }
        e.Handled = handled;
    }

    /// <summary>
    /// Scrolls in proportion to the wheel or touchpad movement. WPF on its own treats
    /// every event as a full notch (3 items), so a light touchpad swipe, which sends many
    /// small events, jumped far too much.
    /// </summary>
    private void OnItemsMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FindChild<ScrollViewer>(Items) is not ScrollViewer viewer)
            return;
        // One notch (delta 120) moves the Windows "lines per notch" setting at 16 px a line.
        var lines = SystemParameters.WheelScrollLines;
        var pixelsPerNotch = lines > 0 ? lines * 16.0 : viewer.ViewportHeight;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta * pixelsPerNotch / 120.0);
        e.Handled = true;
    }

    private void OnItemsMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        _deferredSelect = false;
        _pressedItem = ItemUnderMouse(e);
        if (_pressedItem is null)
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

    // A click selects and a double-click opens.
    private void OnItemsMouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        if (_deferredSelect && _pressedItem is not null)
        {
            // It was a plain click after all: select just that item.
            _deferredSelect = false;
            Items.SelectedItems.Clear();
            Items.SelectedItem = _pressedItem;
        }
    }

    /// <summary>
    /// Starts a standard Windows file drag (CF_HDROP) of the selection, or of the
    /// pressed item if it isn't selected. Copy only, so nothing leaves the pinned folders.
    /// </summary>
    private void DragOut(ShelfItem pressed)
    {
        var items = Items.SelectedItems.Contains(pressed) ? Items.SelectedItems.Cast<ShelfItem>().ToList() : [pressed];
        var paths = items.Select(i => i.FullPath).ToArray();
        var panel = Panel;

        Log.Info($"shelf drag started: {paths.Length} item(s) from {_current}");
        panel?.HoldOpen();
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
            // After a drop, take focus back from the drop target so the next file can follow.
            panel?.ReleaseHold(reclaimFocus: result != DragDropEffects.None);
        }
        Log.Info($"shelf drag ended: {(result == DragDropEffects.None ? "cancelled or refused" : result.ToString())}");
    }

    private void OnItemsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_renaming is null && ItemUnderMouse(e) is ShelfItem item)
            Open(item);
    }

    // ---- File actions ----

    private void OpenSelection()
    {
        var selected = SelectedItems();
        if (selected.Count == 1)
        {
            Open(selected[0]);
            return;
        }
        var files = selected.Where(i => !i.IsFolder).ToList();
        if (files.Count > OpenWithoutAsking)
            AskFirst($"Open {files.Count} files?", Names(files), "Open", danger: false,
                () => { OpenFiles(files); return Task.CompletedTask; });
        else
            OpenFiles(files);
    }

    private void OpenFiles(IReadOnlyList<ShelfItem> files)
    {
        foreach (var file in files)
        {
            if (FileActions.Open(file.FullPath) is string error)
            {
                ShowMessage(error);
                break;
            }
        }
    }

    private void DeleteSelection()
    {
        var selected = SelectedItems();
        if (selected.Count == 1)
            _ = Recycle(selected);
        else if (selected.Count > 1)
            AskFirst($"Move {selected.Count} items to the Recycle Bin?",
                $"{Names(selected)} · you can restore them from the Recycle Bin.", "Delete", danger: true,
                () => Recycle(selected));
    }

    // "a.pdf, b.pdf and 3 more" for the confirmation sheet.
    private static string Names(IReadOnlyList<ShelfItem> items) =>
        string.Join(", ", items.Take(2).Select(i => i.Name)) + (items.Count > 2 ? $" and {items.Count - 2} more" : "");

    private async Task Recycle(IReadOnlyList<ShelfItem> items)
    {
        // Select whatever follows the deleted items, as Explorer does.
        var visible = _view!.Cast<ShelfItem>().ToList();
        var after = visible.Skip(items.Max(i => visible.IndexOf(i)) + 1).FirstOrDefault(i => !items.Contains(i))
            ?? visible.LastOrDefault(i => !items.Contains(i));

        var panel = Panel;
        panel?.HoldOpen();
        try
        {
            if (!await FileActions.RecycleAsync(panel?.Handle ?? IntPtr.Zero, items.Select(i => i.FullPath).ToList()))
                ShowMessage("Some items weren't deleted.");
        }
        finally
        {
            panel?.ReleaseHold(reclaimFocus: true);
        }
        await Reload(after is null ? [] : [after.FullPath]);
        FocusSelectedItem();
    }

    private void CopySelection(bool cut)
    {
        if (!HasFolder)
            return;
        var selected = SelectedItems();
        if (selected.Count == 0)
            return;
        var error = FileActions.CopyToClipboard(selected.Select(i => i.FullPath).ToList(), cut);
        var noun = selected.Count == 1 ? selected[0].Name : $"{selected.Count} items";
        ShowMessage(error ?? $"{(cut ? "Cut" : "Copied")} {noun}. Paste with Ctrl+V here or in Explorer.");
    }

    private async Task Paste()
    {
        if (!HasFolder)
            return;
        var panel = Panel;
        panel?.HoldOpen();
        try
        {
            if (await FileActions.PasteAsync(panel?.Handle ?? IntPtr.Zero, _current!) is string error)
                ShowMessage(error);
        }
        finally
        {
            panel?.ReleaseHold(reclaimFocus: true);
        }
        await Reload();
    }

    private async Task NewFolder()
    {
        if (!HasFolder)
            return;
        string path;
        try
        {
            path = FileActions.NewFolder(_current!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"Couldn't create a folder: {ex.Message}");
            return;
        }
        SearchBox.Clear();
        await Reload([path]);
        BeginRename();
    }

    private void ShowProperties()
    {
        if (Items.SelectedItem is ShelfItem item)
            FileActions.ShowProperties(Panel?.Handle ?? IntPtr.Zero, item.FullPath);
    }

    // ---- Rename in place ----

    private void BeginRename()
    {
        if (Items.SelectedItems.Count != 1 || Items.SelectedItem is not ShelfItem item)
            return;
        CancelConfirm();
        Items.ScrollIntoView(item);
        Items.UpdateLayout();
        if (Items.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container)
            return;

        _renaming = item;
        item.IsRenaming = true;
        UpdateStatus();
        container.UpdateLayout();
        if (FindChild<TextBox>(container) is not TextBox box)
            return;
        box.Text = item.Name;
        box.Focus();
        // Like Explorer, select the name but not the extension.
        var extension = item.IsFolder ? "" : Path.GetExtension(item.Name);
        box.Select(0, item.Name.Length - extension.Length);
    }

    private void OnRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = CommitRename((TextBox)sender);
        }
    }

    // Clicking elsewhere keeps the new name, as in Explorer.
    private void OnRenameLostFocus(object sender, KeyboardFocusChangedEventArgs e) => _ = CommitRename((TextBox)sender);

    private async Task CommitRename(TextBox box)
    {
        if (_renaming is not ShelfItem item)
            return;
        _renaming = null;
        item.IsRenaming = false;
        UpdateStatus();

        var error = FileActions.Rename(item.FullPath, box.Text);
        if (error is not null)
            ShowMessage(error);
        var newPath = error is null && box.Text.Trim().Length > 0
            ? Path.Combine(Path.GetDirectoryName(item.FullPath)!, box.Text.Trim())
            : item.FullPath;
        await Reload([newPath]);
        FocusSelectedItem();
    }

    private void CancelRename()
    {
        if (_renaming is not ShelfItem item)
            return;
        _renaming = null;
        item.IsRenaming = false;
        UpdateStatus();
        FocusSelectedItem();
    }

    // ---- Confirmation and messages ----

    /// <summary>Shows a question in a sheet at the bottom; Enter or the button runs the action.</summary>
    private void AskFirst(string question, string detail, string actionLabel, bool danger, Func<Task> action)
    {
        _pendingAction = action;
        ConfirmText.Text = question;
        ConfirmDetail.Text = detail;
        ConfirmOk.Content = actionLabel;
        ConfirmHint.Text = $"Enter to {actionLabel.ToLowerInvariant()} · Esc to cancel";
        ConfirmIcon.Text = danger ? "\uE74D" : "\uE8E5";
        ConfirmIcon.SetResourceReference(TextBlock.ForegroundProperty, danger ? "Danger" : "Accent");
        ConfirmIconCircle.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, danger ? "DangerSoft" : "AccentSoft");
        ConfirmOk.SetResourceReference(BackgroundProperty, danger ? "DangerFill" : "Accent");
        if (danger)
            ConfirmOk.Foreground = Brushes.White;
        else
            ConfirmOk.SetResourceReference(ForegroundProperty, "OnAccent");
        UpdateStatus();
    }

    private async Task Confirm()
    {
        var action = _pendingAction;
        CancelConfirm();
        if (action is not null)
            await action();
    }

    private void CancelConfirm()
    {
        if (_pendingAction is null)
            return;
        _pendingAction = null;
        UpdateStatus();
    }

    private void ShowMessage(string message)
    {
        _message = message;
        UpdateStatus();
        _messageTimer.Stop();
        _messageTimer.Start();
    }

    // ---- Right-click and "More" menus ----

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!HasFolder)
        {
            e.Handled = true;
            return;
        }
        // Right-clicking empty space acts on the folder itself, not the old selection.
        var fromKeyboard = e.CursorLeft < 0;
        if (!fromKeyboard && ItemsControl.ContainerFromElement(Items, (DependencyObject)e.OriginalSource) is null)
            Items.SelectedItems.Clear();

        var selected = SelectedItems();
        var menu = NewMenu();
        if (selected.Count > 0)
        {
            AddIconRow(menu,
                ("\uE8C6", "Cut (Ctrl+X)", () => CopySelection(cut: true), true, false),
                ("\uE8C8", "Copy (Ctrl+C)", () => CopySelection(cut: false), true, false),
                ("\uE8AC", "Rename (F2)", BeginRename, selected.Count == 1, false),
                ("\uE74D", "Delete (Del)", DeleteSelection, true, true));
            Add(menu, "Open", "Enter", OpenSelection);
            Add(menu, "Show in Explorer", null, () => FileActions.ShowInExplorer(selected[0].FullPath));
            AddSeparator(menu);
        }
        Add(menu, "Paste", "Ctrl+V", () => _ = Paste(), FileActions.ClipboardHasFiles());
        Add(menu, "New folder", "Ctrl+Shift+N", () => _ = NewFolder());
        if (selected.Count > 0)
        {
            AddSeparator(menu);
            Add(menu, "Properties", "Alt+Enter", ShowProperties, selected.Count == 1);
        }
        Items.ContextMenu = menu;
    }

    private void ShowMoreMenu()
    {
        var menu = NewMenu();
        if (HasFolder && !_pinnedFolders.Contains(_current!, StringComparer.OrdinalIgnoreCase))
            Add(menu, $"Pin \u201c{DisplayName(_current!)}\u201d", null, () => Pin(_current!));
        Add(menu, "Pin another folder\u2026", null, PinFolder);
        if (_root is not null)
            Add(menu, $"Unpin \u201c{DisplayName(_root)}\u201d", null, () => Unpin(_root));
        AddSeparator(menu);
        Add(menu, _sort == SortOrder.Newest ? "Sort by name" : "Sort newest first", null, ToggleSort, HasFolder);
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu PinnedFolderMenu(string folder)
    {
        var menu = NewMenu();
        Add(menu, "Open in File Explorer", null, () => FileActions.Open(folder));
        Add(menu, "Unpin from shelf", null, () => Unpin(folder));
        return menu;
    }

    private ContextMenu NewMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("ShelfMenu") };
        // The menu opens in its own popup; give it the panel's current theme brushes.
        foreach (var key in Theme.BrushKeys)
            menu.Resources[key] = FindResource(key);
        return menu;
    }

    private void Add(ContextMenu menu, string header, string? gesture, Action action, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = gesture ?? "",
            IsEnabled = enabled,
            Style = (Style)FindResource("ShelfMenuItem"),
        };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void AddIconRow(ContextMenu menu, params (string Glyph, string Tip, Action Action, bool Enabled, bool Danger)[] buttons)
    {
        var row = new UniformGrid { Rows = 1 };
        foreach (var (glyph, tip, action, enabled, danger) in buttons)
        {
            var button = new Button
            {
                Content = glyph,
                ToolTip = tip,
                IsEnabled = enabled,
                Style = (Style)FindResource("ShelfMenuIconButton"),
            };
            if (danger)
                button.SetResourceReference(ForegroundProperty, "Danger");
            button.Click += (_, _) =>
            {
                menu.IsOpen = false;
                action();
            };
            row.Children.Add(button);
        }
        menu.Items.Add(new MenuItem { Header = row, Style = (Style)FindResource("ShelfMenuIconRow") });
        AddSeparator(menu);
    }

    private void AddSeparator(ContextMenu menu) =>
        menu.Items.Add(new Separator { Style = (Style)FindResource("ShelfMenuSeparator") });

    // ---- Pinning ----

    /// <summary>Asks for a folder with the Windows folder picker and pins it.</summary>
    private void PinFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Pin a folder to the shelf" };
        if (HasFolder)
            dialog.InitialDirectory = _current;
        var panel = Panel;
        panel?.HoldOpen();
        bool picked;
        try
        {
            picked = dialog.ShowDialog(panel) == true;
        }
        finally
        {
            panel?.ReleaseHold(reclaimFocus: true);
        }
        if (picked)
            Pin(Path.TrimEndingDirectorySeparator(dialog.FolderName));
    }

    private void Pin(string folder)
    {
        if (!_pinnedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)
            && !SavePins([.. _pinnedFolders, folder]))
            return;
        Navigate(folder, folder);
        ShowMessage($"Pinned {DisplayName(folder)}.");
    }

    private void Unpin(string folder)
    {
        if (SavePins(_pinnedFolders.Where(f => !SamePath(f, folder)).ToList()))
            ShowMessage($"Unpinned {DisplayName(folder)}. The folder itself is untouched.");
    }

    private bool SavePins(IReadOnlyList<string> folders)
    {
        if (Config.SavePinnedFolders(folders) is string error)
        {
            ShowMessage(error);
            return false;
        }
        SetPinnedFolders(folders);
        return true;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;
            if (FindChild<T>(child) is T nested)
                return nested;
        }
        return null;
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
        if (!HasFolder)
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
