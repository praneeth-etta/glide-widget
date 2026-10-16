using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

public enum PanelEdge
{
    Top,
    Left,
    Right,
}

/// <summary>A borderless, topmost panel docked to one screen edge.</summary>
public partial class PanelWindow : Window
{
    private const double TopWidth = 640;
    private const double TopHeight = 320;
    private const double SideWidth = 380;

    public PanelEdge Edge { get; }

    public PanelWindow(PanelEdge edge, string title, string hotkey)
    {
        InitializeComponent();
        Edge = edge;
        Title = title;
        TitleText.Text = title;
        HintText.Text = $"Press {hotkey} again to close.";
        SourceInitialized += (_, _) => HideFromAltTab();
    }

    public void Toggle()
    {
        if (IsVisible)
            HidePanel();
        else
            ShowPanel();
    }

    private void ShowPanel()
    {
        PlaceOnEdge();
        Show();
        Activate();
        SearchBox.Focus();
        Log.Info($"panel {Edge} shown at {Left},{Top} size {Width}x{Height}");

        // Report whether Windows actually let us take focus.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var focused = GetForegroundWindow() == new WindowInteropHelper(this).Handle;
            Log.Info($"panel {Edge} foreground={focused}");
        });
    }

    private void HidePanel()
    {
        Hide();
        Log.Info($"panel {Edge} hidden");
    }

    private void PlaceOnEdge()
    {
        var area = SystemParameters.WorkArea;
        switch (Edge)
        {
            case PanelEdge.Top:
                Width = TopWidth;
                Height = TopHeight;
                Left = area.Left + (area.Width - TopWidth) / 2;
                Top = area.Top;
                break;
            case PanelEdge.Left:
                Width = SideWidth;
                Height = area.Height;
                Left = area.Left;
                Top = area.Top;
                break;
            case PanelEdge.Right:
                Width = SideWidth;
                Height = area.Height;
                Left = area.Right - SideWidth;
                Top = area.Top;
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

    // Alt+F4 hides the panel instead of destroying it; only app exit really closes it.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.IsExiting)
        {
            e.Cancel = true;
            HidePanel();
        }
        base.OnClosing(e);
    }
}
