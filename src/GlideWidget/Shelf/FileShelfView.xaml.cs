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
/// Browses the user's pinned folders and acts on their files. Never navigates above a
/// pinned folder, and watches the current folder for changes only while the panel is open.
/// </summary>
public partial class FileShelfView : UserControl, IPanelContent
{
    private const double IconSize = 20;

    // Opening more files than this at once asks first.
    private const int OpenWithoutAsking = 5;

    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _messageTimer;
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

    // The item whose name is being edited, the action waiting for confirmation,
    // and a message shown in the status line for a few seconds.
    private ShelfItem? _renaming;
    private Func<Task>? _pendingAction;
    private string? _message;

    // Null while showing the pinned folders.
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
        SearchBox.TextChanged += (_, _) => OnFilterChanged();
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        Items.PreviewKeyDown += OnItemsKeyDown;
        Items.MouseDoubleClick += OnItemsDoubleClick;
        Items.PreviewMouseLeftButtonDown += OnItemsMouseDown;
        Items.PreviewMouseMove += OnItemsMouseMove;
        Items.PreviewMouseLeftButtonUp += OnItemsMouseUp;
        Items.SelectionChanged += (_, _) => UpdateStatus();
        Items.ContextMenuOpening += OnContextMenuOpening;
        // A menu must exist for ContextMenuOpening to fire; the real one is built when it opens.
        Items.ContextMenu = new ContextMenu();
        ConfirmOk.Click += async (_, _) => await Confirm();
        ConfirmCancel.Click += (_, _) => CancelConfirm();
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
            _ = Reload();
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

    private void ShowHome(string? select = null)
    {
        _root = null;
        _current = null;
        CancelConfirm();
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
        CancelConfirm();
        SearchBox.Clear();
        _ = Reload(select is null ? null : [select]);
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
        else
            OpenFiles([item]);
    }

    /// <summary>Re-lists the current folder in the background, keeping the selection.</summary>
    private async Task Reload(IReadOnlyCollection<string>? select = null)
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
        if (_message is not null)
        {
            StatusText.Text = _message;
            return;
        }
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
        if (!AtHome && _renaming is null && ItemUnderMouse(e) is ShelfItem item)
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
            AskFirst($"Open {files.Count} files?", "Open", () => { OpenFiles(files); return Task.CompletedTask; });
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
        if (AtHome)
            return;
        var selected = SelectedItems();
        if (selected.Count == 1)
            _ = Recycle(selected);
        else if (selected.Count > 1)
            AskFirst($"Move {selected.Count} items to the Recycle Bin?", "Delete", () => Recycle(selected));
    }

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
        if (AtHome)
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
        if (AtHome)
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
        if (AtHome)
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
        if (AtHome || Items.SelectedItems.Count != 1 || Items.SelectedItem is not ShelfItem item)
            return;
        CancelConfirm();
        Items.ScrollIntoView(item);
        Items.UpdateLayout();
        if (Items.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container)
            return;

        _renaming = item;
        item.IsRenaming = true;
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
        FocusSelectedItem();
    }

    // ---- Confirmation and messages ----

    /// <summary>Shows a question above the status line; Enter or the button runs the action.</summary>
    private void AskFirst(string question, string actionLabel, Func<Task> action)
    {
        _pendingAction = action;
        ConfirmText.Text = question;
        ConfirmOk.Content = actionLabel;
        ConfirmBar.Visibility = Visibility.Visible;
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
        _pendingAction = null;
        ConfirmBar.Visibility = Visibility.Collapsed;
    }

    private void ShowMessage(string message)
    {
        _message = message;
        UpdateStatus();
        _messageTimer.Stop();
        _messageTimer.Start();
    }

    // ---- Right-click menu ----

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Right-clicking empty space acts on the folder itself, not the old selection.
        var fromKeyboard = e.CursorLeft < 0;
        if (!fromKeyboard && ItemsControl.ContainerFromElement(Items, (DependencyObject)e.OriginalSource) is null)
            Items.SelectedItems.Clear();

        var selected = SelectedItems();
        var menu = new ContextMenu { Style = (Style)FindResource("ShelfMenu") };
        // The menu opens in its own popup; give it the panel's current theme brushes.
        foreach (var key in new[] { "PanelForeground", "ItemHover", "MenuBackground", "MenuBorder" })
            menu.Resources[key] = FindResource(key);

        if (AtHome)
        {
            if (selected.Count != 1)
            {
                e.Handled = true;
                return;
            }
            Add(menu, "Open", "Enter", () => Open(selected[0]));
            Add(menu, "Show in Explorer", null, () => FileActions.ShowInExplorer(selected[0].FullPath));
        }
        else
        {
            if (selected.Count > 0)
            {
                Add(menu, "Open", "Enter", OpenSelection);
                Add(menu, "Show in Explorer", null, () => FileActions.ShowInExplorer(selected[0].FullPath));
                AddSeparator(menu);
                Add(menu, "Cut", "Ctrl+X", () => CopySelection(cut: true));
                Add(menu, "Copy", "Ctrl+C", () => CopySelection(cut: false));
            }
            Add(menu, "Paste", "Ctrl+V", () => _ = Paste(), FileActions.ClipboardHasFiles());
            if (selected.Count > 0)
            {
                AddSeparator(menu);
                Add(menu, "Rename", "F2", BeginRename, selected.Count == 1);
                Add(menu, "Delete", "Del", DeleteSelection);
            }
            AddSeparator(menu);
            Add(menu, "New folder", "Ctrl+Shift+N", () => _ = NewFolder());
            if (selected.Count > 0)
            {
                AddSeparator(menu);
                Add(menu, "Properties", "Alt+Enter", ShowProperties, selected.Count == 1);
            }
        }
        Items.ContextMenu = menu;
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

    private void AddSeparator(ContextMenu menu) =>
        menu.Items.Add(new Separator { Style = (Style)FindResource("ShelfMenuSeparator") });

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
