using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using Point = System.Drawing.Point;

namespace AntigravityQuotaTray.Tray;

internal static class PopupPlacementHelper
{
    internal const int MarginDip = 10;
    private const int AnchorGapDip = 16;

    public static void Show(Window window, NativeMethods.POINT anchor, bool activate, Point? pinnedLocation = null)
    {
        var point = new System.Drawing.Point(anchor.X, anchor.Y);
        var screen = Screen.FromPoint(pinnedLocation ?? point);
        var handle = new WindowInteropHelper(window).EnsureHandle();

        if (!window.IsVisible)
        {
            Move(handle, screen.WorkingArea.Location);
            LimitSize(window, screen.WorkingArea, Scale(handle));
            window.ShowActivated = activate;
            window.Show();
        }
        else if (Screen.FromHandle(handle).DeviceName != screen.DeviceName)
        {
            Move(handle, screen.WorkingArea.Location);
        }

        // Moving across monitors can change the measured size through WM_DPICHANGED.
        Position(window, handle, screen, point, pinnedLocation);
        Position(window, handle, screen, point, pinnedLocation);
        if (activate)
        {
            window.Activate();
        }
    }

    private static void Position(Window window, IntPtr handle, Screen screen, Point anchor, Point? pinnedLocation)
    {
        var scale = Scale(handle);
        LimitSize(window, screen.WorkingArea, scale);
        window.UpdateLayout();
        if (TryGetBounds(handle, out var bounds))
        {
            Move(handle, pinnedLocation is { } location
                ? Clamp(location, screen.WorkingArea, bounds.Size, Pixels(MarginDip, scale))
                : CalculatePosition(screen.Bounds, screen.WorkingArea, anchor, bounds.Size, scale));
        }
    }

    public static void EnsureWithinWorkingArea(Window window, NativeMethods.POINT? trayAnchor = null)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!window.IsVisible || !TryGetBounds(handle, out var bounds))
        {
            return;
        }

        var screen = trayAnchor is { } anchor
            ? Screen.FromPoint(new System.Drawing.Point(anchor.X, anchor.Y))
            : Screen.FromHandle(handle);
        var workArea = screen.WorkingArea;
        var scale = Scale(handle);
        LimitSize(window, workArea, scale);
        window.UpdateLayout();
        if (!TryGetBounds(handle, out bounds))
        {
            return;
        }
        var location = bounds.Location;
        if (trayAnchor is { } position)
        {
            location.Y = CalculatePosition(screen.Bounds, workArea,
                new System.Drawing.Point(position.X, position.Y), bounds.Size, scale).Y;
        }

        Move(handle, Clamp(location, workArea, bounds.Size, Pixels(MarginDip, scale)));
    }

    public static bool SharesDropEdge(Window window, Window neighbor)
    {
        if (!TryGetPlacement(window, neighbor, out var handle, out var dropped, out var existing, out var area))
        {
            return false;
        }

        var margin = Pixels(MarginDip, Scale(handle));
        var clampedLeft = Clamp(dropped.Location, area, dropped.Size, margin).X;
        // Allow a physical pixel of rounding when reading WPF's edge position.
        return (dropped.Right >= area.Right - margin && existing.Right >= area.Right - margin - 1) ||
            (dropped.Left <= area.Left + margin && existing.Left <= area.Left + margin + 1) ||
            (dropped.Bottom >= area.Bottom - margin && existing.Bottom >= area.Bottom - margin - 1 &&
                clampedLeft < existing.Right && clampedLeft + dropped.Width > existing.Left);
    }

    public static bool IsStackedAbove(Window upper, Window lower)
    {
        if (!TryGetPlacement(upper, lower, out var handle, out var above, out var below, out var area))
        {
            return false;
        }

        var margin = Pixels(MarginDip, Scale(handle));
        // Allow one physical pixel for WPF rounding at the stack seam and aligned edge.
        return Math.Abs(below.Top - above.Bottom - margin) <= 1 &&
            (Math.Abs(above.Left - below.Left) <= 1 ||
             (below.Right >= area.Right - margin - 1 && Math.Abs(above.Right - below.Right) <= 1));
    }

    public static bool TryStackAbove(Window window, Window neighbor)
    {
        if (!TryGetPlacement(window, neighbor, out var handle, out var dropped, out var existing, out var area))
        {
            return false;
        }

        var scale = Scale(handle);
        var margin = Pixels(MarginDip, scale);
        var availableHeight = existing.Top - area.Top - 2 * margin;
        if (availableHeight < MinimumStackHeight(window, scale))
        {
            return false;
        }

        LimitSize(window, area, scale);
        window.MaxHeight = availableHeight / scale;
        window.UpdateLayout();
        if (!TryGetBounds(handle, out dropped))
        {
            return false;
        }

        var left = existing.Right >= area.Right - margin - 1
            ? existing.Right - dropped.Width : existing.Left;
        var location = new Point(left, existing.Top - margin - dropped.Height);
        Move(handle, Clamp(location, area, dropped.Size, margin));
        return true;
    }

    public static void AlignHorizontally(Window window, Window neighbor)
    {
        window.UpdateLayout();
        if (TryGetPlacement(window, neighbor, out var handle, out var bounds, out var reference, out var area))
        {
            var margin = Pixels(MarginDip, Scale(handle));
            var left = reference.Right >= area.Right - margin - 1 ? reference.Right - bounds.Width : reference.Left;
            var position = Clamp(new Point(left, bounds.Top), area, bounds.Size, margin);
            Move(handle, position);
        }
    }

    public static void KeepRoomAbove(Window lower, Window upper)
    {
        if (!TryGetPlacement(lower, upper, out var handle, out var bounds, out _, out var area))
        {
            return;
        }

        var scale = Scale(handle);
        var minimumTop = area.Top + 2 * Pixels(MarginDip, scale) + MinimumStackHeight(upper, scale);
        if (bounds.Top < minimumTop && bounds.Bottom - minimumTop >= Pixels(lower.MinHeight, scale))
        {
            lower.Height = (bounds.Bottom - minimumTop) / scale;
            lower.UpdateLayout();
            Move(handle, new Point(bounds.Left, minimumTop));
        }
    }

    private static int MinimumStackHeight(Window window, double scale) => Pixels(Math.Max(120, window.MinHeight), scale);

    public static void MoveBeside(Window window, Window neighbor)
    {
        if (!TryGetPlacement(window, neighbor, out var handle, out var dropped, out var existing, out var area) ||
            !dropped.IntersectsWith(existing))
        {
            return;
        }

        var margin = Pixels(MarginDip, Scale(handle));
        var left = existing.Left - margin - dropped.Width;
        var right = existing.Right + margin;
        if (left >= area.Left + margin)
        {
            Move(handle, new Point(left, dropped.Top));
        }
        else if (right + dropped.Width <= area.Right - margin)
        {
            Move(handle, new Point(right, dropped.Top));
        }
        else if (existing.Bottom + margin + dropped.Height <= area.Bottom - margin)
        {
            Move(handle, new Point(dropped.Left, existing.Bottom + margin));
        }
    }

    private static bool TryGetPlacement(Window window, Window neighbor, out IntPtr handle, out Rectangle dropped,
        out Rectangle existing, out Rectangle area)
    {
        handle = new WindowInteropHelper(window).Handle;
        var screen = Screen.FromHandle(handle);
        area = screen.WorkingArea;
        var peerHandle = new WindowInteropHelper(neighbor).Handle;
        existing = default;
        dropped = default;
        return window.IsVisible && neighbor.IsVisible && Screen.FromHandle(peerHandle).DeviceName == screen.DeviceName &&
            TryGetBounds(handle, out dropped) && TryGetBounds(peerHandle, out existing);
    }

    public static Point ResizeWithinWorkingArea(Window window, Action resize, Point offset)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!window.IsVisible || !TryGetBounds(handle, out var bounds))
        {
            resize();
            return default;
        }

        // Use the monitor and position from before the window changes size.
        var workArea = Screen.FromHandle(handle).WorkingArea;
        var scale = Scale(handle);
        var preferredLocation = new Point(bounds.Left + offset.X, bounds.Top + offset.Y);
        LimitSize(window, workArea, scale);
        resize();
        window.UpdateLayout();

        if (!TryGetBounds(handle, out var resizedBounds))
        {
            return default;
        }

        var location = Clamp(preferredLocation, workArea, resizedBounds.Size, Pixels(MarginDip, scale));
        Move(handle, location);
        return new Point(preferredLocation.X - location.X, preferredLocation.Y - location.Y);
    }

    internal static System.Drawing.Point CalculatePosition(Rectangle screen, Rectangle workArea,
        System.Drawing.Point anchor, System.Drawing.Size popup, double scale)
    {
        var margin = Pixels(MarginDip, scale);
        var gap = Pixels(AnchorGapDip, scale);
        var left = anchor.X - popup.Width / 2;
        var top = anchor.Y - popup.Height - gap;

        if (workArea.Left > screen.Left && anchor.X < workArea.Left)
        {
            left = workArea.Left + margin;
            top = anchor.Y - popup.Height / 2;
        }
        else if (workArea.Right < screen.Right && anchor.X >= workArea.Right)
        {
            left = workArea.Right - popup.Width - margin;
            top = anchor.Y - popup.Height / 2;
        }
        else if (anchor.Y <= workArea.Top + gap)
        {
            top = workArea.Top + margin;
        }
        else if (anchor.Y >= workArea.Bottom - gap)
        {
            top = workArea.Bottom - popup.Height - margin;
        }

        return Clamp(new System.Drawing.Point(left, top), workArea, popup, margin);
    }

    private static System.Drawing.Point Clamp(System.Drawing.Point point, Rectangle workArea,
        System.Drawing.Size popup, int margin) =>
        new(Math.Clamp(point.X, workArea.Left + margin, Math.Max(workArea.Left + margin, workArea.Right - popup.Width - margin)),
            Math.Clamp(point.Y, workArea.Top + margin, Math.Max(workArea.Top + margin, workArea.Bottom - popup.Height - margin)));

    public static Rectangle? GetBounds(Window window) =>
        window.IsVisible && TryGetBounds(new WindowInteropHelper(window).Handle, out var bounds) ? bounds : null;

    public static bool IsPointInside(Window window, NativeMethods.POINT point)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!window.IsVisible || !TryGetBounds(handle, out var bounds))
        {
            return false;
        }

        var scale = Scale(handle);
        bounds.Inflate(Pixels(8, scale), Pixels(24, scale));
        return bounds.Contains(point.X, point.Y);
    }

    private static void LimitSize(Window window, Rectangle workArea, double scale)
    {
        var margins = 2 * Pixels(MarginDip, scale);
        window.MaxWidth = Math.Max(1, (workArea.Width - margins) / scale);
        window.MaxHeight = Math.Max(1, (workArea.Height - margins) / scale);
    }

    public static void ResetSizeLimits(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        LimitSize(window, Screen.FromHandle(handle).WorkingArea, Scale(handle));
    }

    private static int Pixels(double dip, double scale) => (int)Math.Round(dip * scale);

    private static double Scale(IntPtr handle)
    {
        var dpi = NativeMethods.GetDpiForWindow(handle);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private static bool TryGetBounds(IntPtr handle, out Rectangle bounds)
    {
        var success = NativeMethods.GetWindowRect(handle, out var rect);
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return success;
    }

    private static void Move(IntPtr handle, System.Drawing.Point point)
    {
        if (!NativeMethods.GetWindowRect(handle, out var rect) || rect.Left != point.X || rect.Top != point.Y)
        {
            NativeMethods.MoveWindowWithoutActivation(handle, point.X, point.Y);
        }
    }
}
