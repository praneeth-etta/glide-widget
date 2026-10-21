using System.Windows;
using System.Windows.Controls;

namespace GlideWidget;

/// <summary>Stand-in content for panels that don't have a widget yet.</summary>
internal sealed class PlaceholderView : StackPanel, IPanelContent
{
    private readonly TextBox _input;
    private readonly TextBlock _hint;

    public PlaceholderView()
    {
        _input = new TextBox { FontSize = 14, Padding = new Thickness(6, 4, 6, 4) };
        _input.SetResourceReference(Control.BackgroundProperty, "InputBackground");
        _input.SetResourceReference(Control.BorderBrushProperty, "InputBorder");
        _input.SetResourceReference(Control.ForegroundProperty, "PanelForeground");
        _input.SetResourceReference(TextBox.CaretBrushProperty, "PanelForeground");
        _hint = new TextBlock { Margin = new Thickness(0, 12, 0, 0), Opacity = 0.6, TextWrapping = TextWrapping.Wrap };
        Children.Add(_input);
        Children.Add(_hint);
    }

    public void Configure(PanelSettings panel, Settings settings) =>
        _hint.Text = $"Press {panel.Hotkey.Text} or Esc to close.";

    public void Opened() => _input.Focus();

    public void Closed()
    {
    }

    public bool HandleEscape() => false;
}
