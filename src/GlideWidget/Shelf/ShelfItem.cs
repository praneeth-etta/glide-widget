using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlideWidget.Shelf;

/// <summary>A file or folder inside a pinned folder. The icon loads when first shown.</summary>
internal sealed class ShelfItem : INotifyPropertyChanged
{
    private ImageSource? _icon;
    private bool _iconRequested;
    private bool _isRenaming;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsFolder { get; init; }
    public DateTime Modified { get; init; }

    /// <summary>File size in bytes; 0 for folders.</summary>
    public long Size { get; init; }

    /// <summary>Shown muted at the end of the row: a time, a size, or a folder's item count.</summary>
    public string? Detail { get; set; }

    /// <summary>The date heading this item sits under ("Today", "Yesterday", ...) when sorted newest first.</summary>
    public string Group { get; set; } = "";

    /// <summary>Icon size in physical pixels, set by the view from the monitor's DPI.</summary>
    public static int IconPixels { get; set; } = 20;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>True while the name is being edited in place.</summary>
    public bool IsRenaming
    {
        get => _isRenaming;
        set
        {
            _isRenaming = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRenaming)));
        }
    }

    // Read by the item template, so only items scrolled into view load an icon.
    public ImageSource? Icon
    {
        get
        {
            if (_iconRequested)
                return _icon;
            _iconRequested = true;
            _icon = ShellIcons.TryGetCached(FullPath, IsFolder, IconPixels);
            if (_icon is null)
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                ShellIcons.Load(FullPath, IsFolder, IconPixels, icon => dispatcher.BeginInvoke(() =>
                {
                    _icon = icon;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
                }));
            }
            return _icon;
        }
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{Math.Ceiling(bytes / 1024.0):0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB",
    };
}
