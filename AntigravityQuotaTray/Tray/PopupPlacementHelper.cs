using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;

namespace AntigravityQuotaTray.Tray;

internal static class PopupPlacementHelper
{
    private const int MarginDip = 10;
    private const int AnchorGapDip = 16;

    public static void Show(Window window, NativeMethods.POINT anchor, bool activate)
    {
        var point = new System.Drawing.Point(anchor.X, anchor.Y);
        var screen = Screen.FromPoint(point);
        var handle = new WindowInteropHelper(window).EnsureHandle();

        if (!window.IsVisible)
        {
            Move(handle, screen.WorkingArea.Location);
            LimitHeight(window, screen.WorkingArea, Scale(handle));
            window.ShowActivated = activate;
            window.Show();
        }

        // Moving across monitors can change the measured size through WM_DPICHANGED.
        PositionAtAnchor(window, handle, screen, point);
        PositionAtAnchor(window, handle, screen, point);
        if (activate)
        {
            window.Activate();
        }
    }

    private static void PositionAtAnchor(Window window, IntPtr handle, Screen screen, System.Drawing.Point anchor)
    {
        var scale = Scale(handle);
        LimitHeight(window, screen.WorkingArea, scale);
        window.UpdateLayout();
        if (TryGetBounds(handle, out var bounds))
        {
            Move(handle, CalculatePosition(screen.Bounds, screen.WorkingArea, anchor, bounds.Size, scale));
        }
    }

    public static void EnsureWithinWorkingArea(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!window.IsVisible || !TryGetBounds(handle, out var bounds))
        {
            return;
        }

        var workArea = Screen.FromHandle(handle).WorkingArea;
        var scale = Scale(handle);
        LimitHeight(window, workArea, scale);
        Move(handle, Clamp(bounds.Location, workArea, bounds.Size, Pixels(MarginDip, scale)));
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

    private static void LimitHeight(Window window, Rectangle workArea, double scale) =>
        window.MaxHeight = Math.Max(1, workArea.Height / scale - 2 * MarginDip);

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
