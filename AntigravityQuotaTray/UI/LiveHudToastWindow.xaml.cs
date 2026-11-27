using System.ComponentModel;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;

namespace AntigravityQuotaTray.UI;

public partial class LiveHudToastWindow : Window
{
    private const double RingRadius = 38.0;
    private const double RingCenter = 41.0;
    private const int MarginDip = 14;
    private const int PopupGapDip = 12;

    private static readonly Dictionary<string, BitmapImage> AssetCache = new(StringComparer.OrdinalIgnoreCase);

    private LiveHudNotification? _current;
    private bool _closingForShutdown;
    private bool _hiding;

    public event Action<AiProvider, string>? NotificationClicked;
    public event Action? DismissedByUser;

    public LiveHudToastWindow()
    {
        InitializeComponent();
        RingTrackPath.Data = BuildArcGeometry(1.0);
    }

    public static BitmapImage LoadHudAsset(string assetFileName)
    {
        if (AssetCache.TryGetValue(assetFileName, out var cached))
        {
            return cached;
        }

        var uri = new Uri($"pack://application:,,,/AntigravityQuotaTray;component/Assets/Hud/{assetFileName}", UriKind.Absolute);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = uri;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();
        AssetCache[assetFileName] = bitmap;
        return bitmap;
    }

    public void ShowNotification(LiveHudNotification notification, params Window?[] avoidWindows)
    {
        var wasVisible = IsVisible;
        if (wasVisible && !_hiding && _current is { } current &&
            current == (notification with { CreatedAtUtc = current.CreatedAtUtc }))
        {
            PositionAboveTray(avoidWindows);
            return;
        }

        var shouldFadeIn = !wasVisible || _hiding;
        var initialOpacity = wasVisible ? Opacity : 0;
        _hiding = false;
        _current = notification;

        var accent = ParseColor(notification.AccentHex);
        var accentBrush = CreateFrozenBrush(accent);
        var bgTint = Color.FromArgb(238,
            (byte)Math.Min(255, 17 + accent.R / 10),
            (byte)Math.Min(255, 21 + accent.G / 10),
            (byte)Math.Min(255, 30 + accent.B / 10));

        AccentBgStop.Color = bgTint;
        RootCard.BorderBrush = CreateFrozenBrush(Color.FromArgb(145, accent.R, accent.G, accent.B));
        AdviceBorder.BorderBrush = CreateFrozenBrush(Color.FromArgb(110, accent.R, accent.G, accent.B));

        ProviderText.Text = notification.Provider == AiProvider.Codex ? "OpenAI Codex" : "Antigravity";
        TitleText.Text = notification.Title;
        HeadlineMetricText.Text = notification.HeadlineMetric;
        HeadlineMetricText.Foreground = accentBrush;
        ExplanationText.Text = notification.Explanation;
        AdviceText.Text = notification.Advice;

        try
        {
            HudAssetImage.Source = LoadHudAsset(notification.AssetFileName);
        }
        catch
        {
            HudAssetImage.Source = null;
        }

        if (notification.IsCacheCountdown && notification.CacheTtlFraction is { } fraction)
        {
            RingTrackPath.Visibility = Visibility.Visible;
            RingProgressPath.Visibility = Visibility.Visible;
            RingProgressPath.Stroke = CreateFrozenBrush(InterpolateFireIce(fraction));
            RingProgressPath.Data = BuildArcGeometry(fraction);
            TtlBadge.Visibility = Visibility.Visible;
            var ttl = notification.CacheTtl ?? TimeSpan.Zero;
            TtlText.Text = ttl <= TimeSpan.Zero ? "❄ 0:00" : LiveHudStateController.FormatTtl(ttl);
            TtlText.Foreground = ttl <= TimeSpan.Zero
                ? CreateFrozenBrush(Color.FromRgb(56, 189, 248))
                : CreateFrozenBrush(Color.FromRgb(248, 250, 252));
        }
        else
        {
            RingTrackPath.Visibility = Visibility.Visible;
            RingProgressPath.Visibility = Visibility.Visible;
            RingProgressPath.Stroke = accentBrush;
            RingProgressPath.Data = BuildArcGeometry(1.0);
            TtlBadge.Visibility = Visibility.Collapsed;
        }

        if (!wasVisible)
        {
            Opacity = 0;
            ShowActivated = false;
            Show();
        }

        UpdateLayout();
        PositionAboveTray(avoidWindows);

        if (shouldFadeIn)
        {
            var fadeIn = new DoubleAnimation(initialOpacity, 1.0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            BeginAnimation(OpacityProperty, fadeIn);
            Opacity = 1;
        }
    }

    public void HideAnimated()
    {
        if (!IsVisible || _hiding)
        {
            return;
        }

        _hiding = true;
        _current = null;
        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_hiding)
            {
                Hide();
                BeginAnimation(OpacityProperty, null);
                _hiding = false;
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    public void CloseForShutdown()
    {
        _closingForShutdown = true;
        Close();
    }

    internal void PositionAboveTray(params Window?[] avoidWindows)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var screen = Screen.PrimaryScreen ?? Screen.FromHandle(handle);
        var workArea = screen.WorkingArea;
        var dpi = NativeMethods.GetDpiForWindow(handle);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;

        if (!NativeMethods.GetWindowRect(handle, out var selfRect))
        {
            return;
        }

        var width = selfRect.Right - selfRect.Left;
        var height = selfRect.Bottom - selfRect.Top;
        var margin = (int)Math.Round(MarginDip * scale);
        var gap = (int)Math.Round(PopupGapDip * scale);

        var left = workArea.Right - width - margin;
        var top = workArea.Bottom - height - margin;

        // Avoid overlapping visible popup windows by shifting left of the leftmost visible popup near the bottom-right corner.
        foreach (var other in avoidWindows)
        {
            if (other is null || !other.IsVisible)
            {
                continue;
            }

            var otherHandle = new WindowInteropHelper(other).Handle;
            if (otherHandle == IntPtr.Zero || !NativeMethods.GetWindowRect(otherHandle, out var otherRect))
            {
                continue;
            }

            var hudBounds = new System.Drawing.Rectangle(left, top, width, height);
            var otherBounds = System.Drawing.Rectangle.FromLTRB(otherRect.Left, otherRect.Top, otherRect.Right, otherRect.Bottom);
            if (hudBounds.IntersectsWith(otherBounds))
            {
                var candidateLeft = otherBounds.Left - width - gap;
                if (candidateLeft >= workArea.Left + margin)
                {
                    left = candidateLeft;
                }
                else
                {
                    var candidateTop = otherBounds.Top - height - gap;
                    if (candidateTop >= workArea.Top + margin)
                    {
                        top = candidateTop;
                    }
                }
            }
        }

        left = Math.Clamp(left, workArea.Left + margin, Math.Max(workArea.Left + margin, workArea.Right - width - margin));
        top = Math.Clamp(top, workArea.Top + margin, Math.Max(workArea.Top + margin, workArea.Bottom - height - margin));
        if (left != selfRect.Left || top != selfRect.Top)
        {
            NativeMethods.MoveWindowWithoutActivation(handle, left, top);
        }
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, CloseButton))
        {
            return;
        }

        if (_current is { } current)
        {
            NotificationClicked?.Invoke(current.Provider, current.SessionId);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DismissedByUser?.Invoke();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closingForShutdown)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private static bool IsDescendantOf(DependencyObject source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static Geometry BuildArcGeometry(double fraction)
    {
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        if (clamped <= 0.001)
        {
            return Geometry.Empty;
        }

        if (clamped >= 0.999)
        {
            var ellipse = new EllipseGeometry(new Point(RingCenter, RingCenter), RingRadius, RingRadius);
            ellipse.Freeze();
            return ellipse;
        }

        var angleRad = clamped * 2.0 * Math.PI - Math.PI / 2.0;
        var start = new Point(RingCenter, RingCenter - RingRadius);
        var end = new Point(
            RingCenter + RingRadius * Math.Cos(angleRad),
            RingCenter + RingRadius * Math.Sin(angleRad));

        var segment = new ArcSegment(
            end,
            new Size(RingRadius, RingRadius),
            0,
            isLargeArc: clamped > 0.5,
            SweepDirection.Clockwise,
            isStroked: true);
        var figure = new PathFigure(start, [segment], closed: false);
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    private static Color InterpolateFireIce(double fraction)
    {
        // #38BDF8 (Ice) at 0.0 -> #F97316 (Fire) at 1.0
        var t = Math.Clamp(fraction, 0.0, 1.0);
        var r = (byte)Math.Round(56 + (249 - 56) * t);
        var g = (byte)Math.Round(189 + (115 - 189) * t);
        var b = (byte)Math.Round(248 + (22 - 248) * t);
        return Color.FromRgb(r, g, b);
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return Color.FromRgb(249, 115, 22);
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
