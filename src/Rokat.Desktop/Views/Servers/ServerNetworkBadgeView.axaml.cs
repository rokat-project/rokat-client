using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Shows what a community accepts before login, and reflects changes in the local user's choices.</summary>
public sealed partial class ServerNetworkBadgeView : UserControl
{
    private readonly DispatcherTimer _hoverTimer = new();
    private TopLevel? _popupHost;

    public ServerNetworkBadgeView()
    {
        InitializeComponent();
        _hoverTimer.Tick += OnHoverTimerTick;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        DataContextChanged += (_, _) => ClosePopup();
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        DesktopNetwork.Changed += OnNetworkChanged;
        OnNetworkChanged();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        DesktopNetwork.Changed -= OnNetworkChanged;
        ClosePopup();
    }

    private void OnNetworkChanged() =>
        Dispatcher.UIThread.Post(() => (DataContext as ServerDetailsViewModel)?.RefreshNetworkParticipation());

    private void OnPointerEnteredCard(object? sender, PointerEventArgs args)
    {
        _hoverTimer.Stop();
        if (NetworkPopup.IsOpen || args.Pointer.Type == PointerType.Touch) return;
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(180);
        _hoverTimer.Start();
    }

    private void OnPointerExitedCard(object? sender, PointerEventArgs args) => ScheduleClose();

    private void OnCardLostFocus(object? sender, RoutedEventArgs args) => ScheduleClose();

    private void ScheduleClose()
    {
        _hoverTimer.Stop();
        if (!NetworkPopup.IsOpen) return;
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(250);
        _hoverTimer.Start();
    }

    private void OnHoverTimerTick(object? sender, EventArgs args)
    {
        _hoverTimer.Stop();
        if (!NetworkPopup.IsOpen)
        {
            if (IsEffectivelyVisible && NetworkParticipationBadge.IsPointerOver) NetworkPopup.IsOpen = true;
        }
        else if (!NetworkParticipationBadge.IsPointerOver && !NetworkCard.IsPointerOver && !NetworkCard.IsKeyboardFocusWithin)
            ClosePopup();
    }

    private void OnBadgeClick(object? sender, RoutedEventArgs args)
    {
        _hoverTimer.Stop();
        NetworkPopup.IsOpen = true;
        NetworkScroll.Focus();
    }

    private void OnPopupOpened(object? sender, EventArgs args)
    {
        _popupHost = TopLevel.GetTopLevel(this);
        if (_popupHost is not { } host) return;
        host.AddHandler(KeyDownEvent, OnPopupKeyDown, RoutingStrategies.Tunnel);
        host.AddHandler(PointerPressedEvent, OnOutsidePress, RoutingStrategies.Tunnel);
        host.LayoutUpdated += OnHostLayoutUpdated;
        if (host is Window window) window.Deactivated += OnWindowDeactivated;
    }

    private void OnPopupClosed(object? sender, EventArgs args)
    {
        _hoverTimer.Stop();
        if (_popupHost is not { } host) return;
        _popupHost = null;
        host.RemoveHandler(KeyDownEvent, OnPopupKeyDown);
        host.RemoveHandler(PointerPressedEvent, OnOutsidePress);
        host.LayoutUpdated -= OnHostLayoutUpdated;
        if (host is Window window) window.Deactivated -= OnWindowDeactivated;
    }

    private void OnHostLayoutUpdated(object? sender, EventArgs args)
    {
        if (!IsEffectivelyVisible) ClosePopup();
    }

    private void OnWindowDeactivated(object? sender, EventArgs args) => ClosePopup();

    private void OnOutsidePress(object? sender, PointerPressedEventArgs args)
    {
        if (args.Source is Visual source && !source.GetSelfAndVisualAncestors().Any(visual =>
                ReferenceEquals(visual, NetworkParticipationBadge) || ReferenceEquals(visual, NetworkCard)))
            ClosePopup();
    }

    private void OnPopupKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        var restoreFocus = NetworkCard.IsKeyboardFocusWithin;
        ClosePopup();
        if (restoreFocus) NetworkParticipationBadge.Focus(NavigationMethod.Tab);
        args.Handled = true;
    }

    private void ClosePopup()
    {
        _hoverTimer.Stop();
        NetworkPopup.IsOpen = false;
        NetworkScroll.Offset = default;
    }
}
