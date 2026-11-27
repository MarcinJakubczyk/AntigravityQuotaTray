using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;
using AntigravityQuotaTray.Tray;

namespace AntigravityQuotaTray.UI;

public partial class SessionPopupWindow : Window
{
    private bool _closing;
    public bool IsPinned { get; private set; }
    public event Action<bool>? PinChanged;

    public SessionPopupWindow(AppLanguage language)
    {
        InitializeComponent();
        UpdateView(null, AppStrings.For(language));
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && IsVisible)
            {
                PopupPlacementHelper.EnsureWithinWorkingArea(this);
            }
        };
    }

    internal void UpdateView(ConversationSession? session, StringBundle strings)
    {
        Title = TitleText.Text = strings.SessionTitle;
        PinButton.ToolTip = strings.PinTooltip;
        CloseButton.ToolTip = strings.SessionClose;
        StatusText.Text = session is null ? strings.SessionNoData : SessionTrayState.Status(session, strings);
        ModelText.Visibility = DetailsText.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        if (session is not null)
        {
            ModelText.Text = SessionTrayState.ModelName(session);
            DetailsText.Text = $"{SessionTrayState.ContextAndCache(session)} · {SessionTrayState.EstimatedCost(session, strings)}";
        }
    }

    internal void SetPinned(bool pinned)
    {
        if (IsPinned == pinned)
        {
            return;
        }

        IsPinned = pinned;
        PinButton.Background = new SolidColorBrush(pinned ? Color.FromRgb(37, 99, 235) : Color.FromRgb(39, 39, 42));
        PinChanged?.Invoke(pinned);
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        SetPinned(true);
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            PopupPlacementHelper.EnsureWithinWorkingArea(this);
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e) => SetPinned(!IsPinned);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void Dismiss()
    {
        Hide();
        SetPinned(false);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closing)
        {
            e.Cancel = true;
            Dismiss();
        }
    }

    internal void CloseForShutdown()
    {
        _closing = true;
        Close();
    }
}
