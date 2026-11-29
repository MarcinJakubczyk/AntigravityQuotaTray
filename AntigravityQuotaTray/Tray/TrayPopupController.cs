using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Tray;

internal sealed class TrayPopupController : IDisposable
{
    private readonly Window _window;
    private readonly Func<bool> _isPinned;
    private readonly Action<bool> _setPinned;
    private readonly Func<bool> _keepOpen;
    private readonly TrayPopupCoordinator _coordinator;
    private readonly DispatcherTimer _hoverOpenTimer;
    private readonly DispatcherTimer _hoverWatchTimer;
    private const int HoverDismissDelayMs = 350;
    private const int ResizeGraceMs = 1200;
    private NativeMethods.POINT _trayAnchorPx;
    private NativeMethods.POINT? _placementAnchor;
    private System.Drawing.Rectangle? _popupBounds;
    private long _lastInsideHoverArea;
    private long _resizeGraceUntil;
    private DispatcherOperation? _reposition;
    private bool _openOnHover;
    private bool _resizing;
    private readonly bool _rememberSize;
    private readonly Func<double>? _savedWidth;
    private readonly Action<double>? _setSavedWidth;
    private PopupGeometry? _geometry;

    internal Window Window => _window;
    internal bool IsPinned => _isPinned();
    internal bool IsResizing => _resizing;
    internal double CompactWidth => _savedWidth?.Invoke() ?? _window.Width;

    public event Action? PopupOpening;
    public event Action<PopupGeometry>? GeometryChanged;
    public bool IsHoverWatchActive => _hoverWatchTimer.IsEnabled;

    public TrayPopupController(Window window, Func<bool> isPinned, Action<bool> setPinned,
        Func<bool> keepOpen, TrayPopupCoordinator coordinator, bool openOnHover,
        PopupGeometry? geometry = null, bool rememberSize = false, Func<double>? savedWidth = null,
        Action<double>? setSavedWidth = null)
    {
        _window = window;
        _isPinned = isPinned;
        _setPinned = setPinned;
        _keepOpen = keepOpen;
        _coordinator = coordinator;
        _openOnHover = openOnHover;
        _geometry = geometry;
        _rememberSize = rememberSize;
        _savedWidth = savedWidth;
        _setSavedWidth = setSavedWidth;
        if ((rememberSize || savedWidth is not null) && geometry?.Width is > 0 and < double.PositiveInfinity)
        {
            window.Width = Math.Max(window.MinWidth, geometry.Width.Value);
        }

        if (rememberSize && geometry is not null)
        {
            if (geometry.Height is > 0 and < double.PositiveInfinity)
            {
                window.Height = Math.Max(window.MinHeight, geometry.Height.Value);
                window.SizeToContent = SizeToContent.Manual;
            }
        }
        _hoverOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hoverOpenTimer.Tick += OnHoverOpenTick;
        _hoverWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverWatchTimer.Tick += OnHoverWatchTick;
        _window.IsVisibleChanged += OnVisibilityChanged;
        _window.SizeChanged += OnSizeChanged;
        _coordinator.Register(this);
    }

    public void SetOpenOnHover(bool enabled)
    {
        _openOnHover = enabled;
        if (!enabled)
        {
            HideUnpinned();
        }
    }

    public void HideUnpinned()
    {
        _hoverOpenTimer.Stop();
        if (_window.IsVisible && !_isPinned())
        {
            _window.Hide();
        }
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_window.IsVisible)
        {
            _coordinator.Detach(this);
            _hoverWatchTimer.Stop();
            _reposition?.Abort();
            _reposition = null;
            _popupBounds = null;
            _resizeGraceUntil = 0;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_window.IsVisible || _resizing || _coordinator.IsResizingStack(this) || _reposition is not null)
        {
            return;
        }

        // The native bounds may still describe the old window during WPF layout.
        _reposition = _window.Dispatcher.InvokeAsync(() =>
        {
            _reposition = null;
            var previous = _popupBounds;
            if (!_coordinator.RepositionStack(this))
            {
                PopupPlacementHelper.EnsureWithinWorkingArea(_window, _placementAnchor);
            }
            _popupBounds = PopupPlacementHelper.GetBounds(_window);
            _coordinator.OnPositionChanged(this);
            if (_hoverWatchTimer.IsEnabled && previous is { } before && _popupBounds is { } after &&
                NativeMethods.GetCursorPos(out var cursor) &&
                before.Contains(cursor.X, cursor.Y) && !after.Contains(cursor.X, cursor.Y))
            {
                _resizeGraceUntil = Environment.TickCount64 + ResizeGraceMs;
            }
        }, DispatcherPriority.Loaded);
    }

    public void OnPopupDragged()
    {
        var wasResizing = _resizing;
        _resizing = false;
        _placementAnchor = null;
        _reposition?.Abort();
        _reposition = null;
        if (wasResizing ? !_coordinator.FinishResize(this) : !SnapAfterDrag())
        {
            PopupPlacementHelper.EnsureWithinWorkingArea(_window);
        }
        _popupBounds = PopupPlacementHelper.GetBounds(_window);
        SavePopupGeometry();
    }

    private bool SnapAfterDrag()
    {
        _coordinator.Detach(this);
        return _coordinator.TrySnap(this);
    }

    public void OnPopupResizeStarted()
    {
        _resizing = true;
        _placementAnchor = null;
        _reposition?.Abort();
        _reposition = null;
        PopupPlacementHelper.ResetSizeLimits(_window);
    }

    public void OnPopupResizing(bool widthChanged) => _coordinator.ResizeStack(this, widthChanged);

    internal void SetCompactWidth(double width)
    {
        if (_setSavedWidth is { } setWidth)
        {
            setWidth(width);
        }
        else
        {
            _window.Width = width;
        }
    }

    public void SavePopupGeometry()
    {
        if (GetPopupGeometry() is { } geometry && geometry != _geometry)
        {
            _geometry = geometry;
            GeometryChanged?.Invoke(geometry);
        }
    }

    public PopupGeometry? CapturePinnedPopup() => _isPinned() ? GetPopupGeometry() : null;

    private PopupGeometry? GetPopupGeometry() => PopupPlacementHelper.GetBounds(_window) is { } bounds
        ? new PopupGeometry(bounds.Left, bounds.Top, _savedWidth?.Invoke() ?? (_rememberSize ? _window.Width : null),
            _rememberSize && _window.SizeToContent == SizeToContent.Manual ? _window.Height : null)
        : null;

    public void RestorePinnedPopup()
    {
        if (_geometry is { } geometry)
        {
            ShowPopupAtAnchor(new NativeMethods.POINT { X = geometry.X, Y = geometry.Y },
                pinned: true, activate: false, restorePosition: true);
        }
    }

    public void OnMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_openOnHover)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        _lastInsideHoverArea = Environment.TickCount64;

        if (!_window.IsVisible)
        {
            _trayAnchorPx = pt;
            if (!_hoverOpenTimer.IsEnabled)
            {
                _hoverOpenTimer.Start();
            }
        }
        else if (DistanceSq(pt, _trayAnchorPx) <= 32 * 32)
        {
            _trayAnchorPx = pt;
        }
    }

    private void OnHoverOpenTick(object? sender, EventArgs e)
    {
        _hoverOpenTimer.Stop();

        if (!_openOnHover || _window.IsVisible)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        if (DistanceSq(pt, _trayAnchorPx) > 40 * 40)
        {
            return;
        }

        ShowPopupAtAnchor(_trayAnchorPx, pinned: false, activate: false);
    }

    private void OnHoverWatchTick(object? sender, EventArgs e)
    {
        if (!_window.IsVisible)
        {
            _hoverWatchTimer.Stop();
            return;
        }

        var now = Environment.TickCount64;
        if (_isPinned() || _keepOpen())
        {
            _lastInsideHoverArea = now;
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        var insideTrayIcon = Math.Abs(pt.X - _trayAnchorPx.X) <= 28 && Math.Abs(pt.Y - _trayAnchorPx.Y) <= 28;
        if (_resizeGraceUntil != 0 && _popupBounds is { } bounds && bounds.Contains(pt.X, pt.Y))
        {
            _resizeGraceUntil = 0;
        }

        if (insideTrayIcon || PopupPlacementHelper.IsPointInside(_window, pt))
        {
            _lastInsideHoverArea = now;
            return;
        }

        if (now >= _resizeGraceUntil && now - _lastInsideHoverArea >= HoverDismissDelayMs)
        {
            _hoverWatchTimer.Stop();
            _window.Hide();
        }
    }

    public void OnMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        ToggleFromClick();
    }

    public void ToggleFromClick()
    {
        if (_window.IsVisible && _isPinned())
        {
            // Hiding either member detaches the stack, so capture its neighbor first.
            var neighbor = _coordinator.GetStackedNeighbor(this);
            neighbor?.Hide();
            Hide();
        }
        else
        {
            ShowFromClick();
        }
    }

    public void ToggleVisibility()
    {
        if (_window.IsVisible)
        {
            Hide();
        }
        else
        {
            ShowFromClick();
        }
    }

    private void Hide()
    {
        _hoverOpenTimer.Stop();
        _window.Hide();
        _setPinned(false);
    }

    public void ShowFromClick()
    {
        _hoverOpenTimer.Stop();
        if (_window.IsVisible && _isPinned())
        {
            _window.Activate();
            return;
        }

        if (NativeMethods.GetCursorPos(out var pt))
        {
            _trayAnchorPx = pt;
        }

        ShowPopupAtAnchor(_trayAnchorPx, pinned: true, activate: true, restorePosition: true);
    }

    internal void ShowPopupAtAnchor(NativeMethods.POINT anchorPx, bool pinned, bool activate, bool restorePosition = false)
    {
        var wasHidden = !_window.IsVisible;
        _setPinned(pinned);

        _coordinator.Opening(this);
        var location = restorePosition && pinned && _geometry is { } geometry
            ? new System.Drawing.Point(geometry.X, geometry.Y) : (System.Drawing.Point?)null;
        _placementAnchor = location.HasValue ? null : anchorPx;
        _resizeGraceUntil = 0;
        PopupPlacementHelper.Show(_window, anchorPx, activate, location);
        if (pinned)
        {
            _coordinator.ReconnectStack(this);
        }
        _popupBounds = PopupPlacementHelper.GetBounds(_window);

        if (!pinned)
        {
            EnsureHoverWatchStarted();
        }

        if (wasHidden)
        {
            PopupOpening?.Invoke();
        }
    }

    public void OnPinChanged(bool isPinned)
    {
        if (isPinned)
        {
            _hoverWatchTimer.Stop();
        }

        if (isPinned || !_window.IsVisible)
        {
            return;
        }

        _coordinator.Detach(this);
        PopupPlacementHelper.EnsureWithinWorkingArea(_window, _placementAnchor);
        EnsureHoverWatchStarted();
    }

    private void EnsureHoverWatchStarted()
    {
        _lastInsideHoverArea = Environment.TickCount64;
        if (!_hoverWatchTimer.IsEnabled)
        {
            _hoverWatchTimer.Start();
        }
    }

    private static long DistanceSq(NativeMethods.POINT a, NativeMethods.POINT b)
    {
        long dx = a.X - b.X;
        long dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    public void Dispose()
    {
        _coordinator.Unregister(this);
        _window.IsVisibleChanged -= OnVisibilityChanged;
        _window.SizeChanged -= OnSizeChanged;
        _reposition?.Abort();
        _hoverOpenTimer.Stop();
        _hoverWatchTimer.Stop();
    }
}

internal sealed class TrayPopupCoordinator
{
    private readonly List<TrayPopupController> _controllers = [];
    private TrayPopupController? _upper;
    private TrayPopupController? _lower;

    public void Register(TrayPopupController controller) => _controllers.Add(controller);

    public bool? IsStackedAbove(TrayPopupController first, TrayPopupController second) =>
        _upper == first && _lower == second ? true : _upper == second && _lower == first ? false : null;

    public TrayPopupController? GetStackedNeighbor(TrayPopupController controller) =>
        controller == _upper ? _lower : controller == _lower ? _upper : null;

    public void RestoreStack(TrayPopupController upper, TrayPopupController lower)
    {
        if (PopupPlacementHelper.TryStackAbove(upper.Window, lower.Window))
        {
            _upper = upper;
            _lower = lower;
        }
        else
        {
            PopupPlacementHelper.MoveBeside(upper.Window, lower.Window);
        }
    }

    public void ReconnectStack(TrayPopupController opening)
    {
        if (_upper is not null)
        {
            return;
        }

        foreach (var other in _controllers.Where(controller => controller != opening && controller.IsPinned))
        {
            if (PopupPlacementHelper.IsStackedAbove(opening.Window, other.Window))
            {
                RestoreStack(opening, other);
                return;
            }

            if (PopupPlacementHelper.IsStackedAbove(other.Window, opening.Window))
            {
                RestoreStack(other, opening);
                return;
            }
        }
    }

    public bool IsResizingStack(TrayPopupController controller) =>
        controller == _upper && _lower?.IsResizing == true ||
        controller == _lower && _upper?.IsResizing == true;
    public void Unregister(TrayPopupController controller)
    {
        Detach(controller);
        _controllers.Remove(controller);
    }

    public bool TrySnap(TrayPopupController moving)
    {
        var neighbor = _controllers.FirstOrDefault(other => other != moving && other.IsPinned &&
            PopupPlacementHelper.SharesDropEdge(moving.Window, other.Window));
        if (neighbor is null)
        {
            return false;
        }

        if (PopupPlacementHelper.TryStackAbove(moving.Window, neighbor.Window))
        {
            _upper = moving;
            _lower = neighbor;
            moving.SetCompactWidth(neighbor.CompactWidth);
            RepositionStack(moving);
            neighbor.SavePopupGeometry();
        }
        else
        {
            PopupPlacementHelper.EnsureWithinWorkingArea(moving.Window);
            PopupPlacementHelper.MoveBeside(moving.Window, neighbor.Window);
        }
        return true;
    }

    public bool RepositionStack(TrayPopupController controller) => RepositionStack(controller, saveGeometry: true);

    private bool RepositionStack(TrayPopupController controller, bool saveGeometry)
    {
        if (_upper != controller || _lower is not { } lower)
        {
            return false;
        }

        if (!PopupPlacementHelper.TryStackAbove(controller.Window, lower.Window))
        {
            Detach(controller);
            PopupPlacementHelper.EnsureWithinWorkingArea(controller.Window);
            PopupPlacementHelper.MoveBeside(controller.Window, lower.Window);
        }
        if (saveGeometry)
        {
            controller.SavePopupGeometry();
        }
        return true;
    }

    public void ResizeStack(TrayPopupController moving, bool widthChanged)
    {
        if (_upper is not { } upper || _lower is not { } lower || (moving != upper && moving != lower))
        {
            return;
        }

        moving.Window.UpdateLayout();
        if (moving == lower && lower.Window.SizeToContent == SizeToContent.Manual)
        {
            PopupPlacementHelper.KeepRoomAbove(lower.Window, upper.Window);
        }
        if (widthChanged)
        {
            var neighbor = moving == upper ? lower : upper;
            neighbor.SetCompactWidth(moving.CompactWidth);
            if (moving == upper)
            {
                PopupPlacementHelper.AlignHorizontally(lower.Window, upper.Window);
            }
        }

        RepositionStack(upper, saveGeometry: false);
    }

    public bool FinishResize(TrayPopupController moving)
    {
        if (_upper is not { } upper || _lower is not { } lower || (moving != upper && moving != lower))
        {
            return false;
        }

        RepositionStack(upper, saveGeometry: true);
        lower.SavePopupGeometry();
        return true;
    }

    public void OnPositionChanged(TrayPopupController controller)
    {
        if (controller == _lower && _upper is { } upper)
        {
            RepositionStack(upper);
        }
    }

    public void Detach(TrayPopupController controller)
    {
        if (controller != _upper && controller != _lower)
        {
            return;
        }

        var upper = _upper;
        _upper = _lower = null;
        if (upper is not null && upper != controller)
        {
            PopupPlacementHelper.EnsureWithinWorkingArea(upper.Window);
        }
    }

    public void Opening(TrayPopupController opening)
    {
        foreach (var controller in _controllers)
        {
            if (controller != opening)
            {
                controller.HideUnpinned();
            }
        }
    }
}
