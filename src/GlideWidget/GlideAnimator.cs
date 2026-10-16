using System.Diagnostics;
using static GlideWidget.NativeMethods;

namespace GlideWidget;

/// <summary>
/// Moves a window along one axis on a background thread, one step per desktop
/// composition (vsync), so the glide keeps pace with the display and isn't
/// held up by WPF's animation clock. Positions are in physical pixels.
/// </summary>
internal sealed class GlideAnimator
{
    private readonly IntPtr _hwnd;
    private readonly bool _vertical;
    private readonly string _name;
    private int _glideId;
    private double _position;

    public GlideAnimator(IntPtr hwnd, bool vertical, string name)
    {
        _hwnd = hwnd;
        _vertical = vertical;
        _name = name;
    }

    /// <summary>Current position along the glide axis, in pixels.</summary>
    public double Position => Volatile.Read(ref _position);

    /// <summary>Places and sizes the window without animating.</summary>
    public void Jump(double position, int fixedCoordinate, int width, int height)
    {
        Interlocked.Increment(ref _glideId);
        Volatile.Write(ref _position, position);
        var p = (int)Math.Round(position);
        var (x, y) = _vertical ? (fixedCoordinate, p) : (p, fixedCoordinate);
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Glides from the current position to <paramref name="to"/>. Starting a new
    /// glide cancels the running one, which then never calls its callback.
    /// </summary>
    public void Glide(double to, int fixedCoordinate, double milliseconds, bool easeOut, Action completed)
    {
        var id = Interlocked.Increment(ref _glideId);
        var from = Position;
        var thread = new Thread(() => Run(id, from, to, fixedCoordinate, milliseconds, easeOut, completed))
        {
            IsBackground = true,
            Name = $"glide {_name}",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
    }

    private void Run(int id, double from, double to, int fixedCoordinate, double milliseconds, bool easeOut, Action completed)
    {
        var clock = Stopwatch.StartNew();
        var frames = 0;
        var longestGap = 0.0;
        var lastFrame = 0.0;

        while (true)
        {
            DwmFlush();
            if (Volatile.Read(ref _glideId) != id)
                return;

            var now = clock.Elapsed.TotalMilliseconds;
            longestGap = Math.Max(longestGap, now - lastFrame);
            lastFrame = now;
            frames++;

            var t = Math.Min(1, now / milliseconds);
            var eased = easeOut ? 1 - Math.Pow(1 - t, 3) : t * t * t;
            var position = from + (to - from) * eased;
            Volatile.Write(ref _position, position);
            Move(position, fixedCoordinate);

            if (t >= 1)
                break;
        }

        Log.Info($"panel {_name} glide {milliseconds:0} ms: {frames} frames (~{frames * 1000 / milliseconds:0} fps), longest gap {longestGap:0.0} ms");
        completed();
    }

    private void Move(double position, int fixedCoordinate)
    {
        var p = (int)Math.Round(position);
        var (x, y) = _vertical ? (fixedCoordinate, p) : (p, fixedCoordinate);
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
    }
}
