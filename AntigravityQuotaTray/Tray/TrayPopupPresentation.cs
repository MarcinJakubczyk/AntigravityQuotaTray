using System.Drawing;
using System.Windows.Forms;
using System.Windows.Threading;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tray;

internal sealed partial class TrayPopupCoordinator
{
    private readonly DispatcherTimer _presentationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TrayPopupController? _dragPreview;
    private string? _dropDisplay;
    private long _lastPresentationActivity;
    private DateTimeOffset _lastSessionActivity;

    public TrayPopupCoordinator() => _presentationTimer.Tick += (_, _) => UpdatePresentation();

    internal void NotePresentationActivity()
    {
        _lastPresentationActivity = Environment.TickCount64;
        foreach (var item in _controllers)
            item.SetPresentationProtection(false, _lastPresentationActivity);
    }

    internal void PreviewPresentationDrop(TrayPopupController moving)
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
            return;

        var display = NativeMethods.DisplayId(Screen.FromPoint(new Point(cursor.X, cursor.Y)).DeviceName);
        var target = _controllers.Any(other => other != moving && other.Window.IsVisible &&
            PopupPresentation.IsActive(other.Window) && other.FullScreenDisplay == display) ? display : null;
        if (_dropDisplay == target && (_dragPreview == moving || target is null))
            return;

        _dragPreview = target is null ? null : moving;
        _dropDisplay = target;
        UpdatePresentation();
    }

    internal string? EndPresentationDrop(TrayPopupController moving)
    {
        if (_dragPreview != moving)
            return null;

        var result = _dropDisplay;
        _dragPreview = null;
        _dropDisplay = null;
        return result;
    }

    internal void UpdatePresentation()
    {
        var visible = _controllers.Where(item => item.IsPinned && item.Window.IsVisible &&
            item.FullScreenDisplay is not null).ToArray();
        if (visible.Length == 0)
        {
            _presentationTimer.Stop();
            return;
        }

        if (!_presentationTimer.IsEnabled)
        {
            NotePresentationActivity();
            _presentationTimer.Start();
        }

        var screens = Screen.AllScreens.ToLookup(screen => NativeMethods.DisplayId(screen.DeviceName),
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in visible.GroupBy(item => item.FullScreenDisplay!))
        {
            var screen = screens[group.Key].FirstOrDefault();
            if (screen is null)
            {
                foreach (var item in group)
                {
                    if (PopupPresentation.IsActive(item.Window))
                        item.RestoreCompact(restorePosition: false);
                }
                continue;
            }

            var split = group.Count() > 1 || _dropDisplay == group.Key;
            foreach (var item in group)
            {
                var bounds = screen.Bounds;
                if (split)
                {
                    var half = bounds.Width / 2;
                    bounds = item.Window is PopupWindow
                        ? new Rectangle(bounds.X, bounds.Y, half, bounds.Height)
                        : new Rectangle(bounds.X + half, bounds.Y, bounds.Width - half, bounds.Height);
                }

                Detach(item);
                item.ApplyPresentation(bounds);
            }
        }

        var session = _controllers.Select(item => item.Window).OfType<SessionPopupWindow>().FirstOrDefault();
        var lastActivity = session?.LatestActivity ?? DateTimeOffset.MinValue;
        if (lastActivity > _lastSessionActivity || session?.HasRunningSessions == true)
        {
            _lastSessionActivity = lastActivity;
            NotePresentationActivity();
        }

        var now = Environment.TickCount64;
        var dim = now - _lastPresentationActivity >= TimeSpan.FromMinutes(5).TotalMilliseconds;
        foreach (var item in visible)
            item.SetPresentationProtection(dim, now);
    }
}
