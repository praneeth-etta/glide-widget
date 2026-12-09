using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlideWidget.Island;

/// <summary>The island's to-do list: the hub's Home and Today sections, due alerts, drag to reorder.</summary>
public partial class IslandWindow
{
    // Tasks shown on Home; the rest are on Today.
    private const int HomeTasks = 2;

    // "Clear done" asks again for this long before it goes back to normal.
    private static readonly TimeSpan ClearDoneConfirmTime = TimeSpan.FromSeconds(3);

    private Point _dragStart;
    private TodoItem? _dragItem;
    private DispatcherTimer? _clearDoneTimer;

    // A row's text is being edited. The lists aren't rebuilt meanwhile, or the box would vanish
    // under the cursor (media events refill the hub often).
    private bool _todoEditing;

    // What the Home list shows, so it's rebuilt only when that changes. Media events refill
    // Home often, and rebuilding throws away a hovered or focused row's state.
    private string? _homeTodoShape;

    private static string TodoKey(TodoItem item) => $"todo:{item.Id}";

    private void SetUpTodo()
    {
        _todo.Changed += () =>
        {
            if (_hubOpen)
                Update();
        };
        _todo.Due += OnTodoDue;
        HomeTodoAdd.KeyDown += OnAddTask;
        TodayTodoAdd.KeyDown += OnAddTask;
        ClearDoneButton.Click += (_, _) => OnClearDone();
        ClearDoneButton.MouseLeave += (_, _) => DisarmClearDone();
    }

    /// <summary>The first click asks "Confirm?", the second clears; the button relaxes after a wait or when the pointer leaves.</summary>
    private void OnClearDone()
    {
        if (_clearDoneTimer?.IsEnabled == true)
        {
            DisarmClearDone();
            _todo.ClearDone();
            return;
        }
        ClearDoneButton.Content = "Confirm?";
        ClearDoneButton.SetResourceReference(ForegroundProperty, "Danger");
        _clearDoneTimer ??= new DispatcherTimer(ClearDoneConfirmTime, DispatcherPriority.Normal, (_, _) => DisarmClearDone(), Dispatcher);
        _clearDoneTimer.Stop();
        _clearDoneTimer.Start();
    }

    private void DisarmClearDone()
    {
        _clearDoneTimer?.Stop();
        ClearDoneButton.Content = "Clear done";
        ClearDoneButton.ClearValue(ForegroundProperty);
    }

    private void OnAddTask(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box)
            return;
        _todo.Add(box.Text);
        box.Text = "";
        e.Handled = true;
    }

    private void OnTodoDue(TodoItem item)
    {
        ShowNotification(new IslandNotification(item.Text, "To-do", $"Due {item.Due:t}", DateTime.Now,
            () => OpenHub(HubTab.Today),
            Glyph: "",
            Actions:
            [
                new("Snooze", () => _todo.Snooze(item, TimeSpan.FromMinutes(10)), Glyph: "\uE823"),
                new("Done", () =>
                {
                    if (!item.Done)
                        _todo.Toggle(item);
                }, Primary: true, Glyph: "\uE73E"),
            ],
            Sticky: true,
            Key: TodoKey(item)));
    }

    private void FillHomeTodo()
    {
        if (_todoEditing)
            return;
        var open = _todo.OpenCount;
        HomeTodoCount.Text = open == 0 ? "" : $"{open} left";
        var items = _todo.Items.Where(i => !i.Done).Take(HomeTasks).ToList();
        // The date and overdue flags are in it because the due text and colour follow them.
        var now = DateTime.Now;
        var shape = $"{now.Date:d}|" + string.Join("\n", items.Select(i => $"{i.Id}|{i.Text}|{i.Done}|{i.Due:o}|{i.Due < now}"));
        if (shape == _homeTodoShape)
            return;
        _homeTodoShape = shape;
        HomeTodoList.ItemsSource = items.Select(ToRow).ToList();
    }

    private void FillTodayTodo()
    {
        if (_todoEditing)
            return;
        var items = _todo.Items;
        var open = _todo.OpenCount;
        TodayTodoCount.Text = items.Count == 0 ? "" : open == 0 ? "all done" : $"{open} left";
        TodayTodoList.ItemsSource = items.Select(ToRow).ToList();
        ClearDoneButton.Visibility = items.Count > open ? Visibility.Visible : Visibility.Collapsed;
    }

    private TodoRow ToRow(TodoItem item)
    {
        var now = DateTime.Now;
        var overdue = !item.Done && item.Due < now;
        return new TodoRow
        {
            Item = item,
            Text = item.Text,
            DueText = item.Due is not DateTime due ? ""
                : due.Date == now.Date ? due.ToString("t")
                : due.Date == now.Date.AddDays(1) ? $"Tomorrow {due:t}"
                : due.ToString("d MMM t"),
            DueBrush = (Brush)FindResource(overdue ? "Danger" : "TextTertiary"),
            CheckFill = item.Done ? (Brush)FindResource("Accent") : Brushes.Transparent,
            CheckStroke = (Brush)FindResource(item.Done ? "Accent" : "TextTertiary"),
            CheckGlyph = item.Done ? "" : "",
            CheckTip = item.Done ? "Mark as not done" : "Mark as done",
            Decorations = item.Done ? TextDecorations.Strikethrough : null,
            Opacity = item.Done ? 0.55 : 1,
            Toggle = new Command(() =>
            {
                Withdraw(TodoKey(item));
                _todo.Toggle(item);
            }),
            Delete = new Command(() =>
            {
                Withdraw(TodoKey(item));
                _todo.Remove(item);
            }),
        };
    }

    // ---- Editing a task's text ----

    /// <summary>A double-click on the text swaps it for a text box; a single click still starts a drag.</summary>
    private void TodoText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not TextBlock { DataContext: TodoRow row, Parent: Grid grid } label)
            return;
        var editor = grid.Children.OfType<TextBox>().First();
        editor.Text = row.Item.Text;
        label.Visibility = Visibility.Collapsed;
        editor.Visibility = Visibility.Visible;
        _todoEditing = true;
        _dragItem = null;
        // The box can only take focus once it is laid out.
        Dispatcher.BeginInvoke(() =>
        {
            editor.Focus();
            editor.SelectAll();
        }, DispatcherPriority.Input);
        e.Handled = true;
    }

    private void TodoEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox editor)
            return;
        if (e.Key == Key.Enter)
            EndTodoEdit(editor, save: true);
        else if (e.Key == Key.Escape)
            EndTodoEdit(editor, save: false);
        else
            return;
        e.Handled = true;
    }

    private void TodoEditor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Clicking away saves. Enter and Esc have already closed the box, so it is collapsed by now.
        if (sender is TextBox { Visibility: Visibility.Visible } editor)
            EndTodoEdit(editor, save: true);
    }

    private void EndTodoEdit(TextBox editor, bool save)
    {
        var text = editor.Text;
        editor.Visibility = Visibility.Collapsed;
        if (editor.Parent is Grid grid)
            grid.Children.OfType<TextBlock>().First().Visibility = Visibility.Visible;
        _todoEditing = false;
        // A change rebuilds the lists through Changed, with the new text.
        if (save && editor.DataContext is TodoRow row)
            _todo.Edit(row.Item, text);
    }

    // ---- Drag to reorder ----

    private void TodoRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragItem = ((FrameworkElement)sender).DataContext is TodoRow row ? row.Item : null;
    }

    private void TodoRow_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem is null || e.LeftButton != MouseButtonState.Pressed)
            return;
        if (Math.Abs(e.GetPosition(this).Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance * 2)
            return;
        var item = _dragItem;
        _dragItem = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(TodoItem), item), DragDropEffects.Move);
    }

    private void TodoRow_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(TodoItem)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TodoRow_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(TodoItem)) is TodoItem item && ((FrameworkElement)sender).DataContext is TodoRow target)
        {
            Log.Info("todo reordered");
            _todo.Move(item, target.Item);
        }
        e.Handled = true;
    }

    /// <summary>One row of a to-do list.</summary>
    private sealed class TodoRow
    {
        public required TodoItem Item { get; init; }
        public required string Text { get; init; }
        public required string DueText { get; init; }
        public required Brush DueBrush { get; init; }
        public required Brush CheckFill { get; init; }
        public required Brush CheckStroke { get; init; }
        public required string CheckGlyph { get; init; }
        public required string CheckTip { get; init; }
        public required TextDecorationCollection? Decorations { get; init; }
        public required double Opacity { get; init; }
        public required ICommand Toggle { get; init; }
        public required ICommand Delete { get; init; }
    }
}
