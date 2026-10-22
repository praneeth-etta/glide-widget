using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
    private readonly Stopwatch _openTimer = new();
    private readonly GlideAnimator _animator;
    private readonly IntPtr _hwnd;
    private readonly IPanelContent _content;
    private PanelSettings? _panel;
    private Settings? _settings;
    private bool _isOpen;
    private bool _destroying;
    private bool _holding;
    private DateTime _dropGraceUntil;

    // Drop targets often bring themselves to the front just after a drop lands.
    private static readonly TimeSpan DropGrace = TimeSpan.FromMilliseconds(750);

    // Glide-axis positions and the fixed cross-axis coordinate, in physical pixels.
    private double _shownPosition;
    private double _hiddenPosition;
    private int _fixedCoordinate;
    private int _pixelWidth;
    private int _pixelHeight;

    public PanelEdge Edge { get; }

    /// <summary>Stretches glide durations, to judge smoothness by eye (--slowmo N).</summary>
    public static double SlowMotion { get; set; } = 1;

    internal PanelWindow(PanelEdge edge, string title, IPanelContent content)
    {
        InitializeComponent();
        Edge = edge;
        Title = title;
        TitleText.Text = title;
        _content = content;
        Body.Content = content;
        if (content.HasOwnHeader)
        {
            TitleText.Visibility = Visibility.Collapsed;
            Frame.Margin = new Thickness(0);
        }
        SourceInitialized += (_, _) => SetUpWindow();
        Deactivated += (_, _) => OnDeactivated();
        PreviewKeyDown += OnPreviewKeyDown;

        // Create the native window now so the first open isn't slowed by it.
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        _animator = new GlideAnimator(_hwnd, vertical: edge == PanelEdge.Top, edge.ToString());
    }

    /// <summary>Applies new settings. Size and gap take effect on the next open.</summary>
    internal void Configure(PanelSettings panel, Settings settings)
    {
        _panel = panel;
        _settings = settings;
        Theme.Apply(this, _hwnd);
        _content.Configure(panel, settings);
    }

    /// <summary>The panel's window handle, for owning shell dialogs.</summary>
    internal IntPtr Handle => _hwnd;

    /// <summary>
    /// Keeps the panel open while content does something that can take focus away:
    /// dragging a file out, or a shell file operation showing its dialogs.
    /// </summary>
    internal void HoldOpen() => _holding = true;

    /// <summary>
    /// Ends <see cref="HoldOpen"/>. With <paramref name="reclaimFocus"/> (e.g. after a drop
    /// landed) the panel takes focus back so the user can carry on; otherwise it closes
    /// if focus has moved elsewhere.
    /// </summary>
    internal void ReleaseHold(bool reclaimFocus)
    {
        _holding = false;
        if (!_isOpen)
            return;
        if (reclaimFocus)
        {
            _dropGraceUntil = DateTime.UtcNow + DropGrace;
            if (!IsActive)
                Reclaim("hold released");
        }
        else if (!IsActive)
        {
            ClosePanel("focus lost after drag");
        }
    }

    private void OnDeactivated()
    {
        // A drop target or shell dialog is taking focus; that isn't the user clicking away.
        if (_holding)
            return;
        if (DateTime.UtcNow < _dropGraceUntil)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Reclaim("drop target activated"));
            return;
        }
        ClosePanel("focus lost");
    }

    private void Reclaim(string reason)
    {
        if (!_isOpen)
            return;
        Activate();
        if (GetForegroundWindow() != _hwnd)
        {
            // Windows only lets the app with the latest input take the foreground. Sharing
            // the focused window's input queue for a moment lets the panel take it back.
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var ownThread = GetCurrentThreadId();
            if (AttachThreadInput(ownThread, foregroundThread, true))
            {
                SetForegroundWindow(_hwnd);
                Activate();
                AttachThreadInput(ownThread, foregroundThread, false);
            }
        }
        var focused = GetForegroundWindow() == _hwnd;
        Log.Info($"panel {Edge} took focus back after {reason}, foreground={focused}");
    }

    /// <summary>Closes the panel for good (it was disabled in the config).</summary>
    public void Destroy()
    {
        _destroying = true;
        Close();
    }

    /// <summary>
    /// Draws the panel once far off-screen and hides it again, so the first real
    /// open doesn't pay for WPF's first layout and render.
    /// </summary>
    public void Prewarm()
    {
        var stopwatch = Stopwatch.StartNew();
        ShowActivated = false;
        _animator.Jump(-32000, -32000, 1, 1);
        ContentRendered += OnPrewarmed;
        Show();

        void OnPrewarmed(object? sender, EventArgs e)
        {
            ContentRendered -= OnPrewarmed;
            Hide();
            ShowActivated = true;
            Log.Info($"panel {Edge} prewarmed in {stopwatch.ElapsedMilliseconds} ms");
            Log.Memory($"after {Edge} prewarm");
        }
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

        if (!IsVisible)
        {
            // Only re-place when hidden; reopening mid-close continues from where it is.
            PlaceOnEdge();
            _animator.Jump(_hiddenPosition, _fixedCoordinate, _pixelWidth, _pixelHeight);
            CompositionTarget.Rendering += OnFirstFrame;
            Show();
        }
        Activate();
        _content.Opened();
        Log.Info($"panel {Edge} opening from {_animator.Position:0} px to {_shownPosition:0} px, size {_pixelWidth}x{_pixelHeight} px");

        _animator.Glide(_shownPosition, _fixedCoordinate, _settings!.OpenMilliseconds * SlowMotion, easeOut: true, () =>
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
        _content.Closed();
        Log.Info($"panel {Edge} closing ({reason})");

        _animator.Glide(_hiddenPosition, _fixedCoordinate, _settings!.CloseMilliseconds * SlowMotion, easeOut: false, () =>
            Dispatcher.BeginInvoke(() =>
            {
                // A reopen may have started after this glide finished.
                if (_isOpen)
                    return;
                Hide();
                Log.Info($"panel {Edge} hidden");
                Log.Memory($"after {Edge} closed");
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
            if (!_content.HandleEscape())
                ClosePanel("Esc");
        }
    }

    /// <summary>
    /// Sizes the panel for the monitor under the cursor and works out its on-screen
    /// and off-screen positions, all in that monitor's physical pixels.
    /// </summary>
    private void PlaceOnEdge()
    {
        var (area, scale) = Monitors.AtCursor();
        var gap = (int)Math.Round(_settings!.EdgeGap * scale);
        var width = Math.Min((int)Math.Round(_panel!.Width * scale), area.Width - 2 * gap);
        switch (Edge)
        {
            case PanelEdge.Top:
                _pixelWidth = width;
                _pixelHeight = Math.Min((int)Math.Round(_panel.Height * scale), area.Height - 2 * gap);
                _fixedCoordinate = area.Left + (area.Width - _pixelWidth) / 2;
                _shownPosition = area.Top + gap;
                _hiddenPosition = area.Top - _pixelHeight;
                break;
            case PanelEdge.Left:
                _pixelWidth = width;
                _pixelHeight = area.Height - 2 * gap;
                _fixedCoordinate = area.Top + gap;
                _shownPosition = area.Left + gap;
                _hiddenPosition = area.Left - _pixelWidth;
                break;
            case PanelEdge.Right:
                _pixelWidth = width;
                _pixelHeight = area.Height - 2 * gap;
                _fixedCoordinate = area.Top + gap;
                _shownPosition = area.Right - gap - _pixelWidth;
                _hiddenPosition = area.Right;
                break;
        }
        Log.Info($"panel {Edge} placed on monitor work area {area.Left},{area.Top} {area.Width}x{area.Height} px at {scale * 100:0}% scale");
    }

    private void SetUpWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HideFromAltTab(hwnd);
        HideCaptionButtons(hwnd);

        // Acrylic backdrop: WPF paints transparent, DWM fills the whole window with the blur.
        var source = HwndSource.FromHwnd(hwnd);
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        var backdrop = DWMSBT_TRANSIENTWINDOW;
        var backdropResult = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
        var corners = DWMWCP_ROUND;
        var cornerResult = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
        Log.Info($"panel {Edge} backdrop hr=0x{backdropResult:X8}, corners hr=0x{cornerResult:X8}");

        source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Sent when the user switches light/dark mode.
        if (msg == WM_SETTINGCHANGE && System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
            Theme.Apply(this, hwnd);
        return IntPtr.Zero;
    }

    // A tool window doesn't appear in Alt-Tab or the taskbar.
    private static void HideFromAltTab(IntPtr hwnd)
    {
        var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle = (exStyle | WS_EX_TOOLWINDOW) & ~(long)WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    // With the glass frame, DWM would otherwise draw a close button in the corner.
    private static void HideCaptionButtons(IntPtr hwnd)
    {
        var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        style &= ~(long)(WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
    }

    // Alt+F4 glides the panel away instead of destroying it; only app exit really closes it.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.IsExiting && !_destroying)
        {
            e.Cancel = true;
            ClosePanel("Alt+F4");
        }
        base.OnClosing(e);
    }
}
