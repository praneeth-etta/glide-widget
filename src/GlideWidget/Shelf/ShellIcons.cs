using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlideWidget.Shelf;

/// <summary>
/// Loads Windows Explorer icons through IShellItemImageFactory on one background
/// STA thread. Files share an icon per extension unless the type has per-file
/// icons (programs, shortcuts, ...); folders are looked up per path.
/// </summary>
internal static class ShellIcons
{
    private static readonly HashSet<string> PerFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".exe", ".lnk", ".ico", ".url", ".cpl", ".msc", ".appref-ms", ".scr",
    };

    private static readonly ConcurrentDictionary<string, BitmapSource?> Cache = new();
    private static readonly BlockingCollection<Request> Queue = new();

    private sealed record Request(string Key, string Path, int Size, Action<BitmapSource?> Done);

    static ShellIcons()
    {
        var worker = new Thread(Work) { IsBackground = true, Name = "shell icons" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public static BitmapSource? TryGetCached(string path, bool isFolder, int size) =>
        Cache.TryGetValue(Key(path, isFolder, size), out var icon) ? icon : null;

    /// <summary>Loads an icon in the background; <paramref name="done"/> runs on the worker thread.</summary>
    public static void Load(string path, bool isFolder, int size, Action<BitmapSource?> done) =>
        Queue.Add(new Request(Key(path, isFolder, size), path, size, done));

    private static string Key(string path, bool isFolder, int size)
    {
        var extension = Path.GetExtension(path);
        var perPath = isFolder || PerFileExtensions.Contains(extension);
        return $"{size}|{(perPath ? path : extension)}";
    }

    private static void Work()
    {
        foreach (var request in Queue.GetConsumingEnumerable())
        {
            if (!Cache.TryGetValue(request.Key, out var icon))
            {
                icon = Extract(request.Path, request.Size);
                Cache[request.Key] = icon;
            }
            request.Done(icon);
        }
    }

    private static BitmapSource? Extract(string path, int size)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) != 0)
            return null;
        try
        {
            if (factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_ICONONLY, out var bitmap) != 0)
                return null;
            try
            {
                return ToBitmapSource(bitmap);
            }
            finally
            {
                DeleteObject(bitmap);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            Log.Warn($"icon for {path} failed: {ex.Message}");
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    // Copies the shell's 32-bit premultiplied-alpha bitmap. Imaging.CreateBitmapSourceFromHBitmap
    // would drop the alpha channel and give icons black backgrounds.
    private static BitmapSource? ToBitmapSource(IntPtr bitmap)
    {
        var info = new BITMAP();
        if (GetObject(bitmap, Marshal.SizeOf<BITMAP>(), ref info) == 0)
            return null;
        int width = info.bmWidth, height = info.bmHeight;

        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down rows
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[width * height * 4];
        var screen = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(screen, bitmap, 0, (uint)height, pixels, ref header, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }

        // Old 24-bit icons come back with no alpha at all; treat them as opaque.
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length && !hasAlpha; i += 4)
            hasAlpha = pixels[i] != 0;
        if (!hasAlpha)
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    private const int SIIGBF_ICONONLY = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr h, int size, ref BITMAP bitmap);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr h);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
}
