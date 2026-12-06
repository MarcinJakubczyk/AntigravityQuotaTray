using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using AntigravityQuotaTray.UI;
using System.Windows.Forms;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;
using Key = System.Windows.Input.Key;
using Keyboard = System.Windows.Input.Keyboard;
using ModifierKeys = System.Windows.Input.ModifierKeys;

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
    private const int WheelDeltaPerNotch = 120;
    private int _compactWheelRemainder;
    private int _presentationWheelRemainder;
    private NativeMethods.POINT _trayAnchorPx;
    private object? _hoveredTrayIcon;
    private NativeMethods.POINT? _placementAnchor;
    private System.Drawing.Rectangle? _popupBounds;
    private long _lastInsideHoverArea;
    private long _resizeGraceUntil;
    private DispatcherOperation? _reposition;
    private DispatcherOperation? _syncPresentationDisplay;
    private bool _openOnHover;
    private bool _resizing;
    private readonly bool _rememberSize;
    private readonly Func<double>? _savedWidth;
    private readonly Action<double>? _setSavedWidth;
    private PopupGeometry? _geometry;
    private readonly PopupPresentation _presentation;
    private readonly PopupZoom _zoom;
    private HwndSource? _source;
    private bool _restoringCompact;

    internal string? FullScreenDisplay => _geometry?.FullScreenDisplay;

    internal Window Window => _window;
    internal bool IsPinned => _isPinned();
    internal bool IsResizing => _resizing;
    internal double CompactWidth => _savedWidth?.Invoke() ?? _window.Width;
    internal PopupZoomSettings ZoomSettings => _zoom.Settings;

    public event Action? PopupOpening;
    public event Action<object?>? TrayIconHovered;
    public event Action<PopupGeometry>? GeometryChanged;
    public event Action? ZoomChanged;
    public bool IsHoverWatchActive => _hoverWatchTimer.IsEnabled;

    public TrayPopupController(Window window, Func<bool> isPinned, Action<bool> setPinned,
        Func<bool> keepOpen, TrayPopupCoordinator coordinator, bool openOnHover,
        PopupGeometry? geometry = null, bool rememberSize = false, Func<double>? savedWidth = null,
        Action<double>? setSavedWidth = null, PopupZoomSettings? zoomSettings = null)
    {
        _window = window;
        _presentation = new(window);
        _zoom = PopupZoom.For(window);
        window.SourceInitialized += OnSourceInitialized;
        window.PreviewKeyDown += OnPreviewKeyDown;
        window.PreviewMouseDown += OnPreviewMouseDown;
        window.PreviewMouseMove += OnPresentationInput;
        window.PreviewMouseWheel += OnPresentationInput;
        switch (window)
        {
            case PopupWindow quota:
                quota.DragCancelled += CancelPresentationDrop;
                break;
            case SessionPopupWindow session:
                session.DragCancelled += CancelPresentationDrop;
                break;
        }
        _isPinned = isPinned;
        _setPinned = setPinned;
        _keepOpen = keepOpen;
        _coordinator = coordinator;
        _openOnHover = openOnHover;
        _geometry = geometry;
        _rememberSize = rememberSize;
        _savedWidth = savedWidth;
        _setSavedWidth = setSavedWidth;
        if (zoomSettings is not null)
        {
            _zoom.Restore(zoomSettings);
        }

        var baseWidth = (rememberSize || savedWidth is not null) && geometry?.Width is > 0 and < double.PositiveInfinity
            ? geometry.Width.Value : CompactWidth;
        if (double.IsFinite(baseWidth))
        {
            SetCompactWidth(Math.Max(window.MinWidth, baseWidth) * _zoom.CompactWidthFactor);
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
        _window.LocationChanged += OnLocationChanged;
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
            _hoveredTrayIcon = null;
            _presentation.Restore();
            _coordinator.EndPresentationDrop(this);
            _coordinator.Detach(this);
            _coordinator.UpdatePresentation();
            _hoverWatchTimer.Stop();
            _reposition?.Abort();
            _reposition = null;
            _popupBounds = null;
            _resizeGraceUntil = 0;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_window.IsVisible || _restoringCompact || PopupPresentation.IsActive(_window) || _resizing || _coordinator.IsResizingStack(this) || _reposition is not null)
        {
            return;
        }

        // The native bounds may still describe the old window during WPF layout.
        _reposition = _window.Dispatcher.InvokeAsync(() =>
        {
            _reposition = null;
            if (PopupPresentation.IsActive(_window))
                return;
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

    private void OnLocationChanged(object? sender, EventArgs e)
    {
        if (_syncPresentationDisplay is not null || !PopupPresentation.IsActive(_window))
            return;

        // Let Windows finish relocating the HWND before applying the destination's full-screen layout.
        _syncPresentationDisplay = _window.Dispatcher.InvokeAsync(() =>
        {
            _syncPresentationDisplay = null;
            if (!_window.IsVisible || !PopupPresentation.IsActive(_window) || FullScreenDisplay is not { } previous ||
                PopupPlacementHelper.GetBounds(_window) is not { } bounds || _presentation.IsAtBounds(bounds))
                return;

            // Read the Shell's destination before reflowing. Ignore the bounds applied by our own reflow.
            var handle = new WindowInteropHelper(_window).Handle;
            var display = NativeMethods.DisplayId(Screen.FromHandle(handle).DeviceName);
            if (string.Equals(display, previous, StringComparison.OrdinalIgnoreCase) ||
                !Screen.AllScreens.Any(screen => string.Equals(NativeMethods.DisplayId(screen.DeviceName),
                    previous, StringComparison.OrdinalIgnoreCase)))
                return;

            SetPresentationDisplay(display);
            _coordinator.NotePresentationActivity();
            _coordinator.UpdatePresentation();
        }, DispatcherPriority.Normal);
    }

    public void OnPopupDragged()
    {
        var wasResizing = _resizing;
        _resizing = false;
        _placementAnchor = null;
        _reposition?.Abort();
        _reposition = null;
        var target = _coordinator.EndPresentationDrop(this);
        if (!wasResizing && target is not null)
        {
            EnterPresentation(target);
            return;
        }

        if (FullScreenDisplay is not null)
            SetPresentationDisplay(null);
        _coordinator.UpdatePresentation();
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

    private PopupGeometry? GetPopupGeometry() => FullScreenDisplay is not null
        ? _geometry
        : CaptureCompactGeometry();

    private PopupGeometry? CaptureCompactGeometry() => PopupPlacementHelper.GetBounds(_window) is { } bounds
        ? new PopupGeometry(bounds.Left, bounds.Top, _rememberSize || _savedWidth is not null
            ? CompactWidth / _zoom.CompactWidthFactor : null,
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

        var changedIcon = !ReferenceEquals(sender, _hoveredTrayIcon);
        _hoveredTrayIcon = sender;
        if (!_window.IsVisible)
        {
            _trayAnchorPx = pt;
            if (changedIcon)
            {
                _hoverOpenTimer.Stop();
            }
            if (!_hoverOpenTimer.IsEnabled)
            {
                _hoverOpenTimer.Start();
            }
        }
        else if (changedIcon)
        {
            _trayAnchorPx = pt;
            TrayIconHovered?.Invoke(sender);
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
        TrayIconHovered?.Invoke(_hoveredTrayIcon);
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
        if (!insideTrayIcon)
        {
            _hoveredTrayIcon = null;
        }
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
        var presentationRequested = restorePosition && pinned && FullScreenDisplay is not null;
        var missingDisplay = presentationRequested && !Screen.AllScreens.Any(screen =>
            string.Equals(NativeMethods.DisplayId(screen.DeviceName), FullScreenDisplay, StringComparison.OrdinalIgnoreCase));
        if (missingDisplay)
            anchorPx = DefaultAnchor;
        var location = restorePosition && pinned && !missingDisplay && _geometry is { } geometry
            ? new System.Drawing.Point(geometry.X, geometry.Y) : (System.Drawing.Point?)null;
        _placementAnchor = location.HasValue ? null : anchorPx;
        _resizeGraceUntil = 0;
        PopupPlacementHelper.Show(_window, anchorPx, activate, location);
        if (presentationRequested)
        {
            _coordinator.NotePresentationActivity();
            _coordinator.UpdatePresentation();
        }
        else if (pinned)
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

        if (FullScreenDisplay is not null)
            ExitPresentation();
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

    internal void TogglePresentation()
    {
        if (PopupPresentation.IsActive(_window))
        {
            ExitPresentation();
            return;
        }

        EnterPresentation(NativeMethods.DisplayId(Screen.FromHandle(new WindowInteropHelper(_window).Handle).DeviceName));
    }

    private void EnterPresentation(string display)
    {
        _setPinned(true);
        _geometry = CaptureCompactGeometry() ?? _geometry;
        SetPresentationDisplay(display);
        _coordinator.NotePresentationActivity();
        _coordinator.UpdatePresentation();
    }

    private void ExitPresentation()
    {
        SetPresentationDisplay(null);
        RestoreCompact(restorePosition: true);
        _coordinator.UpdatePresentation();
    }

    private void SetPresentationDisplay(string? display)
    {
        if (_geometry is { } geometry)
        {
            _geometry = geometry with { FullScreenDisplay = display };
            GeometryChanged?.Invoke(_geometry);
        }
    }

    internal void ApplyPresentation(System.Drawing.Rectangle bounds) => _presentation.Show(bounds);

    internal void SetPresentationProtection(bool dim, long now) => _presentation.SetProtection(dim, now);

    internal void RestoreCompact(bool restorePosition)
    {
        _restoringCompact = true;
        try
        {
            _presentation.Restore();
            var location = restorePosition && _geometry is { } geometry
                ? new System.Drawing.Point(geometry.X, geometry.Y) : (System.Drawing.Point?)null;
            PopupPlacementHelper.Show(_window, DefaultAnchor, false, location);
        }
        finally
        {
            _restoringCompact = false;
        }
    }

    private static NativeMethods.POINT DefaultAnchor => Screen.PrimaryScreen is { } primary
        ? new NativeMethods.POINT { X = primary.WorkingArea.Right - 1, Y = primary.WorkingArea.Bottom - 1 }
        : default;

    private void CancelPresentationDrop()
    {
        if (_coordinator.EndPresentationDrop(this) is not null)
            _coordinator.UpdatePresentation();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(_window).Handle);
        _source?.AddHook(WindowMessage);
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int moving = 0x0216;
        const int mouseWheel = 0x020A;
        if (message == moving && !PopupPresentation.IsActive(_window))
            _coordinator.PreviewPresentationDrop(this);
        if (message == mouseWheel)
            handled = TryZoomWheel(wParam);
        return IntPtr.Zero;
    }

    private void OnPreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        OnPresentationInput(sender, e);
        var source = e.OriginalSource as DependencyObject;
        if (e.ChangedButton == System.Windows.Input.MouseButton.Right && IsPresentationBackground(source))
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (e.ChangedButton != System.Windows.Input.MouseButton.Left || e.ClickCount != 2 ||
            PopupResize.IsResizeTarget(_window, e.GetPosition(_window)) || !IsPresentationBackground(source))
        {
            return;
        }

        e.Handled = true;
        TogglePresentation();
    }

    internal static bool IsPresentationBackground(DependencyObject? source)
    {
        for (var element = source; element is not null; element = PresentationParent(element))
        {
            if (element is System.Windows.Controls.Primitives.ButtonBase or Selector or RangeBase or Thumb or
                System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or System.Windows.Controls.MenuItem or
                Hyperlink or HistoryChartControl or CreditsChartControl or SessionTimelineChartControl or WasteBreakdownChartControl ||
                System.Windows.Controls.ContextMenuService.GetContextMenu(element) is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static DependencyObject? PresentationParent(DependencyObject element) =>
        element switch
        {
            FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
            System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D =>
                System.Windows.Media.VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element),
            _ => LogicalTreeHelper.GetParent(element)
        };

    private void OnPresentationInput(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _hoveredTrayIcon = null;
        if (PopupPresentation.IsActive(_window))
            _coordinator.NotePresentationActivity();
    }

    private bool TryZoomWheel(IntPtr wParam)
    {
        const int shift = 0x0004;
        const int control = 0x0008;
        var wheelData = wParam.ToInt64();
        ref var remainder = ref (PopupPresentation.IsActive(_window) ? ref _presentationWheelRemainder : ref _compactWheelRemainder);
        // The wheel message includes the modifier state even for a hover preview without keyboard focus.
        if ((wheelData & (control | shift)) != control)
        {
            remainder = 0;
            return false;
        }

        var delta = unchecked((short)(wheelData >> 16));
        var steps = Math.DivRem(remainder + delta, WheelDeltaPerNotch, out remainder);
        _hoveredTrayIcon = null;
        if (steps != 0)
            TryZoom(steps > 0 ? Key.Add : Key.Subtract, ModifierKeys.Control, Math.Abs(steps));
        return true;
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (TryZoom(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == System.Windows.Input.Key.F11)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                TogglePresentation();
            return;
        }

        if (!PopupPresentation.IsActive(_window))
            return;

        if (e.Key == System.Windows.Input.Key.Escape)
        {
            ExitPresentation();
            e.Handled = true;
        }
        else
        {
            _coordinator.NotePresentationActivity();
        }
    }

    internal bool TryZoom(Key key, ModifierKeys modifiers, int steps = 1)
    {
        var previous = ZoomSettings;
        var previousWidthFactor = _zoom.CompactWidthFactor;
        var compactWidth = CompactWidth;
        if (!_zoom.TryApply(key, modifiers, steps))
            return false;

        if (PopupPresentation.IsActive(_window))
        {
            _coordinator.NotePresentationActivity();
        }
        else if (previous.CompactPercent != ZoomSettings.CompactPercent && double.IsFinite(compactWidth))
        {
            var widthRatio = _zoom.CompactWidthFactor / previousWidthFactor;
            SetCompactWidth(compactWidth * widthRatio);
            _coordinator.ResizeStack(this, widthChanged: widthRatio != 1);
        }
        if (previous != ZoomSettings)
        {
            ZoomChanged?.Invoke();
        }
        return true;
    }

    public void Dispose()
    {
        _window.SourceInitialized -= OnSourceInitialized;
        _source?.RemoveHook(WindowMessage);
        _window.PreviewKeyDown -= OnPreviewKeyDown;
        _window.PreviewMouseDown -= OnPreviewMouseDown;
        _window.PreviewMouseMove -= OnPresentationInput;
        _window.PreviewMouseWheel -= OnPresentationInput;
        switch (_window)
        {
            case PopupWindow quota:
                quota.DragCancelled -= CancelPresentationDrop;
                break;
            case SessionPopupWindow session:
                session.DragCancelled -= CancelPresentationDrop;
                break;
        }
        _coordinator.Unregister(this);
        _window.IsVisibleChanged -= OnVisibilityChanged;
        _window.SizeChanged -= OnSizeChanged;
        _window.LocationChanged -= OnLocationChanged;
        _reposition?.Abort();
        _syncPresentationDisplay?.Abort();
        _hoverOpenTimer.Stop();
        _hoverWatchTimer.Stop();
    }
}

internal sealed partial class TrayPopupCoordinator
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
        if (PopupPresentation.IsActive(upper.Window) || PopupPresentation.IsActive(lower.Window))
            return;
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

        foreach (var other in _controllers.Where(controller => controller != opening && controller.IsPinned && !PopupPresentation.IsActive(controller.Window)))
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
        EndPresentationDrop(controller);
        UpdatePresentation();
    }

    public bool TrySnap(TrayPopupController moving)
    {
        var neighbor = _controllers.FirstOrDefault(other => other != moving && other.IsPinned && !PopupPresentation.IsActive(other.Window) &&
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
