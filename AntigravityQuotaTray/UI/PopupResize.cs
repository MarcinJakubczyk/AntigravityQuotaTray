using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AntigravityQuotaTray.Tray;
using Screen = System.Windows.Forms.Screen;

namespace AntigravityQuotaTray.UI;

internal sealed class PopupResize
{
    private const int EdgeGrip = 7;
    private readonly Window _window;
    private readonly Action _beginResize;
    private readonly Action<bool> _resize;
    private readonly Action _endResize;
    private readonly Func<double> _minimumWidth;
    private ResizeEdge _edges;
    private NativeMethods.RECT _start;
    private NativeMethods.POINT _pointer;
    private System.Drawing.Rectangle _area;
    private double _scale;
    private IntPtr _handle;

    public PopupResize(Window window, Func<double> minimumWidth, Action beginResize, Action<bool> resize, Action endResize)
    {
        _window = window;
        _minimumWidth = minimumWidth;
        _beginResize = beginResize;
        _resize = resize;
        _endResize = endResize;
        window.QueryCursor += OnQueryCursor;
        window.PreviewMouseLeftButtonDown += OnMouseDown;
        window.PreviewMouseMove += OnMouseMove;
        window.PreviewMouseLeftButtonUp += OnMouseUp;
        window.LostMouseCapture += (_, _) =>
        {
            if (_edges != ResizeEdge.None)
            {
                _edges = ResizeEdge.None;
                _endResize();
            }
        };
    }

    internal static bool IsResizeTarget(Window window, Point point) => HitTest(window, point) != ResizeEdge.None;

    private static ResizeEdge HitTest(Window window, Point point) =>
        PopupPresentation.IsActive(window) ? ResizeEdge.None :
        (point.X < EdgeGrip ? ResizeEdge.Left : point.X >= window.ActualWidth - EdgeGrip ? ResizeEdge.Right : ResizeEdge.None) |
        (point.Y < EdgeGrip ? ResizeEdge.Top : point.Y >= window.ActualHeight - EdgeGrip ? ResizeEdge.Bottom : ResizeEdge.None);

    private void OnQueryCursor(object sender, QueryCursorEventArgs e)
    {
        var edge = _edges == ResizeEdge.None ? HitTest(_window, Mouse.GetPosition(_window)) : _edges;
        if (edge == ResizeEdge.None)
        {
            return;
        }

        e.Cursor = edge switch
        {
            ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
            ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
            (ResizeEdge.Left | ResizeEdge.Top) or (ResizeEdge.Right | ResizeEdge.Bottom) => Cursors.SizeNWSE,
            _ => Cursors.SizeNESW
        };
        e.Handled = true;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var edges = HitTest(_window, e.GetPosition(_window));
        _handle = new WindowInteropHelper(_window).Handle;
        if (edges == ResizeEdge.None || !NativeMethods.GetCursorPos(out _pointer) ||
            !NativeMethods.GetWindowRect(_handle, out _start) || !_window.CaptureMouse())
        {
            return;
        }

        _edges = edges;
        _scale = Math.Max(96u, NativeMethods.GetDpiForWindow(_handle)) / 96.0;
        _area = Screen.FromHandle(_handle).WorkingArea;
        var margin = (int)Math.Round(PopupPlacementHelper.MarginDip * _scale);
        _area.Inflate(-margin, -margin);
        if (ResizesHeight)
        {
            _window.Height = (_start.Bottom - _start.Top) / _scale;
            _window.SizeToContent = SizeToContent.Manual;
        }

        _beginResize();
        e.Handled = true;
    }

    private bool ResizesHeight => (_edges & (ResizeEdge.Top | ResizeEdge.Bottom)) != 0;

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_edges == ResizeEdge.None || !NativeMethods.GetCursorPos(out var point))
        {
            return;
        }

        var dx = point.X - _pointer.X;
        var dy = point.Y - _pointer.Y;
        var resizesWidth = (_edges & (ResizeEdge.Left | ResizeEdge.Right)) != 0;
        var (left, right) = ResizeAxis(_start.Left, _start.Right, dx, _area.Left, _area.Right,
            (int)Math.Ceiling(_minimumWidth() * _scale), _edges.HasFlag(ResizeEdge.Left), _edges.HasFlag(ResizeEdge.Right));
        var (top, bottom) = ResizeAxis(_start.Top, _start.Bottom, dy, _area.Top, _area.Bottom,
            (int)Math.Ceiling(_window.MinHeight * _scale), _edges.HasFlag(ResizeEdge.Top), _edges.HasFlag(ResizeEdge.Bottom));
        if (resizesWidth)
        {
            _window.Width = (right - left) / _scale;
        }
        if (ResizesHeight)
        {
            _window.Height = (bottom - top) / _scale;
        }

        NativeMethods.MoveWindowWithoutActivation(_handle, left, top);
        _resize(resizesWidth);
        e.Handled = true;
    }

    private static (int Start, int End) ResizeAxis(int start, int end, int delta, int min, int max,
        int minimumSize, bool leading, bool trailing)
    {
        if (leading)
        {
            start = Math.Clamp(start + delta, min, Math.Max(min, end - minimumSize));
        }
        else if (trailing)
        {
            end = Math.Clamp(end + delta, Math.Min(max, start + minimumSize), max);
        }

        return (start, end);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_edges != ResizeEdge.None)
        {
            _window.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    [Flags]
    private enum ResizeEdge { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }
}
