using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;
using Drawing = System.Drawing;

namespace AntigravityQuotaTray.UI;

public partial class LiveHudToastWindow : Window
{
    private const double RingRadius = 38.0;
    private const double RingCenter = 41.0;
    private const int MarginDip = 14;
    private const int PopupGapDip = 12;
    private const double DefaultWidth = 396;

    private static readonly Dictionary<string, BitmapImage> AssetCache = new(StringComparer.OrdinalIgnoreCase);

    private LiveHudNotification? _current;
    private bool _closingForShutdown;
    private bool _hiding;

    public event Action<AiProvider, string>? NotificationClicked;
    public event Action? DismissedByUser;
    internal event Action<LiveHudKind>? KindDisabledByUser;

    public LiveHudToastWindow()
    {
        InitializeComponent();
        ApplyLanguage(AppStrings.English);
        Width = DefaultWidth;
        RingTrackPath.Data = BuildArcGeometry(1.0);
    }

    internal void ApplyLanguage(StringBundle strings)
    {
        CloseButton.ToolTip = strings.HudClose;
        AutomationProperties.SetName(CloseButton, strings.HudClose);
        DisableKindButton.Content = strings.HudDisableKind;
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
            PlaceNotification(avoidWindows);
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
        SessionTitleText.Text = notification.SessionTitle.ReplaceLineEndings(" ");
        TitleText.Text = notification.Title;
        HeadlineMetricText.Text = notification.HeadlineMetric;
        HeadlineMetricText.Foreground = accentBrush;
        ExplanationText.Text = notification.Explanation;
        AdviceText.Text = notification.Advice;
        HeadlineMetricText.Visibility = string.IsNullOrEmpty(notification.HeadlineMetric) ? Visibility.Collapsed : Visibility.Visible;
        ExplanationText.Visibility = string.IsNullOrEmpty(notification.Explanation) ? Visibility.Collapsed : Visibility.Visible;
        AdviceBorder.Visibility = string.IsNullOrEmpty(notification.Advice) ? Visibility.Collapsed : Visibility.Visible;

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

        if (!PlaceNotification(avoidWindows))
        {
            return;
        }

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

    private bool PlaceNotification(Window?[] avoidWindows)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var popups = avoidWindows.OfType<Window>().Select(PopupPlacementHelper.GetBounds)
            .OfType<Drawing.Rectangle>().ToArray();
        Drawing.Rectangle? reference = popups.Length > 0 ? popups[0] : null;
        var currentScreen = Screen.FromHandle(handle);
        var screen = reference is { } popup ? Screen.FromRectangle(popup) : Screen.PrimaryScreen ?? currentScreen;
        var workArea = screen.WorkingArea;
        if (screen.DeviceName != currentScreen.DeviceName)
        {
            NativeMethods.MoveWindowWithoutActivation(handle, workArea.Left, workArea.Top);
        }

        var dpi = NativeMethods.GetDpiForWindow(handle);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var nearby = popups.Where(bounds => bounds.IntersectsWith(workArea)).ToArray();
        Width = reference is { } target
            ? Math.Min(target.Width, workArea.Width) / scale
            : Math.Clamp(workArea.Width / scale - 2 * MarginDip, 1, DefaultWidth);
        RootCard.Margin = reference.HasValue ? new Thickness(0, 8, 0, 8) : new Thickness(8);
        SetCompactLayout(false);
        if (TryPlace(allowSide: false))
        {
            return true;
        }

        SetCompactLayout(true);
        if (TryPlace(allowSide: true))
        {
            return true;
        }

        Hide();
        return false;

        bool TryPlace(bool allowSide)
        {
            UpdateLayout();
            if (!NativeMethods.GetWindowRect(handle, out var bounds))
            {
                return false;
            }

            var size = new Drawing.Size(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            if (FindPosition(workArea, size, nearby, scale, allowSide) is not { } position)
            {
                return false;
            }

            if (position.X != bounds.Left || position.Y != bounds.Top)
            {
                NativeMethods.MoveWindowWithoutActivation(handle, position.X, position.Y);
            }
            return true;
        }
    }

    private void SetCompactLayout(bool compact)
    {
        var narrow = Width < 360;
        Artwork.Width = Artwork.Height = compact ? 52 : narrow ? 64 : 82;
        Artwork.Margin = new Thickness(0, 0, compact || narrow ? 8 : 12, 0);
        CardContent.Margin = compact ? new Thickness(9, 6, 9, 6) : new Thickness(12, 11, 12, 11);
        SessionHeader.Margin = new Thickness(0, 0, 0, compact ? 4 : 8);
        SessionTitleText.FontSize = compact ? 12 : 14;
        HeadlineMetricText.FontSize = compact ? 15 : 18;
        HeadlineMetricText.Margin = new Thickness(0, 0, 0, compact ? 5 : 8);
        ExplanationText.FontSize = compact ? 10.5 : 11.5;
        ExplanationText.Margin = new Thickness(0, 0, 0, compact ? 6 : 10);
        AdviceText.FontSize = compact ? 10.5 : 11;
        AdviceBorder.Padding = compact ? new Thickness(6, 4, 6, 4) : new Thickness(8, 6, 8, 6);
    }

    internal static Drawing.Point? FindPosition(Drawing.Rectangle workArea, Drawing.Size size,
        IReadOnlyList<Drawing.Rectangle> popups, double scale, bool allowSide)
    {
        var margin = (int)Math.Round(MarginDip * scale);
        var hasPopups = popups.Count > 0;
        var area = Drawing.Rectangle.Inflate(workArea, hasPopups ? 0 : -margin, -margin);
        if (size.Width <= 0 || size.Height <= 0 || size.Width > area.Width || size.Height > area.Height)
        {
            return null;
        }

        var bottom = area.Bottom - size.Height;
        if (!hasPopups)
        {
            return new Drawing.Point(area.Right - size.Width, bottom);
        }

        var gap = (int)Math.Round(PopupGapDip * scale);
        var stack = popups.Aggregate(Drawing.Rectangle.Union);
        var left = Math.Clamp(popups[0].Left, area.Left, area.Right - size.Width);
        var below = stack.Bottom + gap;
        if (below <= bottom)
        {
            return new Drawing.Point(left, below);
        }

        var above = stack.Top - gap - size.Height;
        if (above >= area.Top)
        {
            return new Drawing.Point(left, above);
        }

        if (allowSide)
        {
            var top = Math.Clamp(stack.Bottom - size.Height, area.Top, bottom);
            var leftOfStack = stack.Left - gap - size.Width;
            if (leftOfStack >= area.Left)
            {
                return new Drawing.Point(leftOfStack, top);
            }

            var rightOfStack = stack.Right + gap;
            if (rightOfStack <= area.Right - size.Width)
            {
                return new Drawing.Point(rightOfStack, top);
            }
        }

        return null;
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, HeaderActions))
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

    private void OnDisableKindClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_current is { } current)
        {
            KindDisabledByUser?.Invoke(current.Kind);
        }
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
