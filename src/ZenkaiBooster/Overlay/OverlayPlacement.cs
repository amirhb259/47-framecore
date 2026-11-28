namespace ZenkaiBooster.Overlay;

/// <summary>Rectangle in physical screen pixels (virtual-screen coordinates, right/bottom exclusive).</summary>
public readonly record struct PxRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    public static PxRect FromSize(int left, int top, int width, int height) => new(left, top, left + width, top + height);
}

/// <summary>
/// Pure placement math for the overlay (unit-tested). The stored position is an <see cref="OverlayAnchor"/> plus an offset in
/// device-independent pixels; converting with the monitor's own DPI scale keeps the overlay at the same visual distance
/// from its screen corner across resolutions and scaling factors.
/// </summary>
public static class OverlayPlacement
{
    /// <summary>Default snap distance in DIP.</summary>
    public const double SnapDistanceDip = 14;

    private static int Column(OverlayAnchor a) => (int)a % 3;   // 0 left, 1 centre, 2 right
    private static int Row(OverlayAnchor a) => (int)a / 3;      // 0 top, 1 middle, 2 bottom

    /// <summary>Top-left corner (physical px) of an overlay of <paramref name="width"/>×<paramref name="height"/> px.</summary>
    public static (int X, int Y) Compute(PxRect monitor, int width, int height, OverlayAnchor anchor, double offsetXDip,
        double offsetYDip, double dpiScale)
    {
        if (!(dpiScale > 0) || !double.IsFinite(dpiScale)) dpiScale = 1;
        double ox = offsetXDip * dpiScale, oy = offsetYDip * dpiScale;
        double x = Column(anchor) switch
        {
            0 => monitor.Left + ox,
            1 => monitor.Left + (monitor.Width - width) / 2.0 + ox,
            _ => monitor.Right - width - ox
        };
        double y = Row(anchor) switch
        {
            0 => monitor.Top + oy,
            1 => monitor.Top + (monitor.Height - height) / 2.0 + oy,
            _ => monitor.Bottom - height - oy
        };
        return Clamp(monitor, (int)Math.Round(x), (int)Math.Round(y), width, height);
    }

    /// <summary>Keeps the overlay completely on the monitor (an overlay larger than the monitor is pinned top-left).</summary>
    public static (int X, int Y) Clamp(PxRect monitor, int x, int y, int width, int height)
    {
        int maxX = Math.Max(monitor.Left, monitor.Right - width);
        int maxY = Math.Max(monitor.Top, monitor.Bottom - height);
        return (Math.Clamp(x, monitor.Left, maxX), Math.Clamp(y, monitor.Top, maxY));
    }

    /// <summary>
    /// Converts an absolute position (after dragging) back into anchor + DIP offset. The anchor is the third of the screen
    /// the overlay's centre lies in, so later resolution changes move it with the nearest corner/edge.
    /// </summary>
    public static (OverlayAnchor Anchor, double OffsetXDip, double OffsetYDip) FromPosition(PxRect monitor, int x, int y,
        int width, int height, double dpiScale)
    {
        if (!(dpiScale > 0) || !double.IsFinite(dpiScale)) dpiScale = 1;
        double cx = x + width / 2.0 - monitor.Left, cy = y + height / 2.0 - monitor.Top;
        int col = cx < monitor.Width / 3.0 ? 0 : cx > monitor.Width * 2 / 3.0 ? 2 : 1;
        int row = cy < monitor.Height / 3.0 ? 0 : cy > monitor.Height * 2 / 3.0 ? 2 : 1;
        double ox = col switch
        {
            0 => x - monitor.Left,
            1 => x - (monitor.Left + (monitor.Width - width) / 2.0),
            _ => monitor.Right - width - x
        };
        double oy = row switch
        {
            0 => y - monitor.Top,
            1 => y - (monitor.Top + (monitor.Height - height) / 2.0),
            _ => monitor.Bottom - height - y
        };
        return ((OverlayAnchor)(row * 3 + col), Math.Round(ox / dpiScale, 2), Math.Round(oy / dpiScale, 2));
    }

    /// <summary>
    /// Magnetic snapping: within <paramref name="distancePx"/> of a monitor edge or of the horizontal/vertical centre line
    /// the overlay jumps onto it.
    /// </summary>
    public static (int X, int Y) Snap(PxRect monitor, int x, int y, int width, int height, int distancePx)
    {
        if (distancePx <= 0) return (x, y);
        int SnapAxis(int pos, int size, int start, int end)
        {
            int center = start + (end - start - size) / 2;
            int[] targets = { start, end - size, center };
            int best = pos, bestDist = distancePx + 1;
            foreach (int t in targets)
            {
                int d = Math.Abs(pos - t);
                if (d <= distancePx && d < bestDist) { best = t; bestDist = d; }
            }
            return best;
        }
        return (SnapAxis(x, width, monitor.Left, monitor.Right), SnapAxis(y, height, monitor.Top, monitor.Bottom));
    }

    /// <summary>Picks the monitor that contains most of the given rectangle (null if none intersects).</summary>
    public static int IndexOfBestMonitor(IReadOnlyList<PxRect> monitors, PxRect rect)
    {
        int best = -1;
        long bestArea = 0;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            long w = Math.Min(m.Right, rect.Right) - Math.Max(m.Left, rect.Left);
            long h = Math.Min(m.Bottom, rect.Bottom) - Math.Max(m.Top, rect.Top);
            if (w <= 0 || h <= 0) continue;
            if (w * h > bestArea) { bestArea = w * h; best = i; }
        }
        return best;
    }
}
