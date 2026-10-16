using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

public enum PanelEdge
{
    Top,
    Left,
    Right,
}

/// <summary>A borderless, topmost panel that glides in from one screen edge.</summary>
public partial class PanelWindow : Window
{
    private const double TopWidth = 640;
    private const double TopHeight = 320;
    private const double SideWidth = 380;

    private const double OpenMilliseconds = 200;
    private const double CloseMilliseconds = 150;

    private readonly Stopwatch _openTimer = new();
    private readonly GlideAnimator _animator;
    private bool _isOpen;

    // Glide-axis positions and the fixed cross-axis coordinate, in physical pixels.
    private double _shownPosition;
    private double _hiddenPosition;
    private int _fixedCoordinate;

    public PanelEdge Edge { get; }

    /// <summary>Stretches glide durations, to judge smoothness by eye (--slowmo N).</summary>
    public static double SlowMotion { get; set; } = 1;

    public PanelWindow(PanelEdge edge, string title, string hotkey)
    {
        InitializeComponent();
        Edge = edge;
        Title = title;
        TitleText.Text = title;
        HintText.Text = $"Press {hotkey} or Esc to close.";
        SourceInitialized += (_, _) => HideFromAltTab();
        Deactivated += (_, _) => ClosePanel("focus lost");
        PreviewKeyDown += OnPreviewKeyDown;

        // Create the native window now so the first open isn't slowed by it.
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _animator = new GlideAnimator(hwnd, vertical: edge == PanelEdge.Top, edge.ToString());
    }

    public void Toggle()
    {
        if (_isOpen)
            ClosePanel("hotkey");
        else
            OpenPanel();
    }

    private void OpenPanel()
    {
        _isOpen = true;
        _openTimer.Restart();
        PlaceOnEdge();

        if (!IsVisible)
        {
            _animator.Jump(_hiddenPosition, _fixedCoordinate);
            CompositionTarget.Rendering += OnFirstFrame;
            Show();
        }
        Activate();
        SearchBox.Focus();
        Log.Info($"panel {Edge} opening from {_animator.Position:0} px, size {Width}x{Height}");

        _animator.Glide(_shownPosition, _fixedCoordinate, OpenMilliseconds * SlowMotion, easeOut: true, () =>
            Dispatcher.BeginInvoke(() =>
            {
                var focused = GetForegroundWindow() == new WindowInteropHelper(this).Handle;
                Log.Info($"panel {Edge} open after {_openTimer.ElapsedMilliseconds} ms, foreground={focused}");
            }));
    }

    private void ClosePanel(string reason)
    {
        if (!_isOpen)
            return;
        _isOpen = false;
        Log.Info($"panel {Edge} closing ({reason})");

        _animator.Glide(_hiddenPosition, _fixedCoordinate, CloseMilliseconds * SlowMotion, easeOut: false, () =>
            Dispatcher.BeginInvoke(() =>
            {
                // A reopen may have started after this glide finished.
                if (_isOpen)
                    return;
                Hide();
                Log.Info($"panel {Edge} hidden");
            }));
    }

    private void OnFirstFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnFirstFrame;
        Log.Info($"panel {Edge} first frame after {_openTimer.ElapsedMilliseconds} ms");
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ClosePanel("Esc");
        }
    }

    // Sets the panel size and works out its on-screen and off-screen positions in pixels.
    private void PlaceOnEdge()
    {
        var area = SystemParameters.WorkArea;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        switch (Edge)
        {
            case PanelEdge.Top:
                Width = TopWidth;
                Height = TopHeight;
                _fixedCoordinate = (int)Math.Round((area.Left + (area.Width - TopWidth) / 2) * scale);
                _shownPosition = area.Top * scale;
                _hiddenPosition = (area.Top - TopHeight) * scale;
                break;
            case PanelEdge.Left:
                Width = SideWidth;
                Height = area.Height;
                _fixedCoordinate = (int)Math.Round(area.Top * scale);
                _shownPosition = area.Left * scale;
                _hiddenPosition = (area.Left - SideWidth) * scale;
                break;
            case PanelEdge.Right:
                Width = SideWidth;
                Height = area.Height;
                _fixedCoordinate = (int)Math.Round(area.Top * scale);
                _shownPosition = (area.Right - SideWidth) * scale;
                _hiddenPosition = area.Right * scale;
                break;
        }
    }

    // A tool window doesn't appear in Alt-Tab or the taskbar.
    private void HideFromAltTab()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle = (exStyle | WS_EX_TOOLWINDOW) & ~(long)WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    // Alt+F4 glides the panel away instead of destroying it; only app exit really closes it.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.IsExiting)
        {
            e.Cancel = true;
            ClosePanel("Alt+F4");
        }
        base.OnClosing(e);
    }
}
