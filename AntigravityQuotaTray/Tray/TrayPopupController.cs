using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;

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
    private NativeMethods.POINT _trayAnchorPx;
    private DateTime _lastInsideHoverAreaUtc;
    private bool _openOnHover;

    public event Action? PopupOpening;
    public bool IsHoverWatchActive => _hoverWatchTimer.IsEnabled;

    public TrayPopupController(Window window, Func<bool> isPinned, Action<bool> setPinned,
        Func<bool> keepOpen, TrayPopupCoordinator coordinator, bool openOnHover)
    {
        _window = window;
        _isPinned = isPinned;
        _setPinned = setPinned;
        _keepOpen = keepOpen;
        _coordinator = coordinator;
        _openOnHover = openOnHover;
        _hoverOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hoverOpenTimer.Tick += OnHoverOpenTick;
        _hoverWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverWatchTimer.Tick += OnHoverWatchTick;
        _window.IsVisibleChanged += OnVisibilityChanged;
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
            _hoverWatchTimer.Stop();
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

        _lastInsideHoverAreaUtc = DateTime.UtcNow;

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

        _lastInsideHoverAreaUtc = DateTime.UtcNow;
        ShowPopupAtAnchor(_trayAnchorPx, pinned: false, activate: false);
    }

    private void OnHoverWatchTick(object? sender, EventArgs e)
    {
        if (!_window.IsVisible)
        {
            _hoverWatchTimer.Stop();
            return;
        }

        if (_isPinned() || _keepOpen())
        {
            _lastInsideHoverAreaUtc = DateTime.UtcNow;
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        var insideTrayIcon = Math.Abs(pt.X - _trayAnchorPx.X) <= 28 && Math.Abs(pt.Y - _trayAnchorPx.Y) <= 28;
        var insidePopup = PopupPlacementHelper.IsPointInside(_window, pt);

        if (insideTrayIcon || insidePopup)
        {
            _lastInsideHoverAreaUtc = DateTime.UtcNow;
            return;
        }

        if ((DateTime.UtcNow - _lastInsideHoverAreaUtc).TotalMilliseconds >= 350)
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

        ShowPopupAtAnchor(_trayAnchorPx, pinned: true, activate: true);
    }

    private void ShowPopupAtAnchor(NativeMethods.POINT anchorPx, bool pinned, bool activate)
    {
        var wasHidden = !_window.IsVisible;
        _setPinned(pinned);

        _coordinator.Opening(this);
        PopupPlacementHelper.Show(_window, anchorPx, activate);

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

        EnsureHoverWatchStarted();
    }

    private void EnsureHoverWatchStarted()
    {
        _lastInsideHoverAreaUtc = DateTime.UtcNow;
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
        _hoverOpenTimer.Stop();
        _hoverWatchTimer.Stop();
    }
}

internal sealed class TrayPopupCoordinator
{
    private readonly List<TrayPopupController> _controllers = [];

    public void Register(TrayPopupController controller) => _controllers.Add(controller);
    public void Unregister(TrayPopupController controller) => _controllers.Remove(controller);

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
