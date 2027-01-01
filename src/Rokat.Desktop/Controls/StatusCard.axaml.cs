using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.Controls;

/// <summary>Presents the state or result of one operation without taking focus from the user.</summary>
public sealed partial class StatusCard : UserControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<StatusCard, string?>(nameof(Text));
    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<StatusCard, string?>(nameof(Description));
    public static readonly StyledProperty<bool> IsErrorProperty =
        AvaloniaProperty.Register<StatusCard, bool>(nameof(IsError));
    public static readonly StyledProperty<StatusCategory> CategoryProperty =
        AvaloniaProperty.Register<StatusCard, StatusCategory>(nameof(Category), StatusCategory.Technical);
    public static readonly StyledProperty<bool> IsInformationalProperty =
        AvaloniaProperty.Register<StatusCard, bool>(nameof(IsInformational));
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<StatusCard, bool>(nameof(IsActive), true);
    public static readonly StyledProperty<bool> IsPendingProperty =
        AvaloniaProperty.Register<StatusCard, bool>(nameof(IsPending));
    public static readonly StyledProperty<object?> EventKeyProperty =
        AvaloniaProperty.Register<StatusCard, object?>(nameof(EventKey));
    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<StatusCard, ICommand?>(nameof(DismissCommand));
    public static readonly StyledProperty<Control?> ActionsProperty =
        AvaloniaProperty.Register<StatusCard, Control?>(nameof(Actions));

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? Description { get => GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public bool IsError { get => GetValue(IsErrorProperty); set => SetValue(IsErrorProperty, value); }
    public StatusCategory Category { get => GetValue(CategoryProperty); set => SetValue(CategoryProperty, value); }
    public bool IsInformational { get => GetValue(IsInformationalProperty); set => SetValue(IsInformationalProperty, value); }
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public bool IsPending { get => GetValue(IsPendingProperty); set => SetValue(IsPendingProperty, value); }
    public object? EventKey { get => GetValue(EventKeyProperty); set => SetValue(EventKeyProperty, value); }
    public ICommand? DismissCommand { get => GetValue(DismissCommandProperty); set => SetValue(DismissCommandProperty, value); }
    public Control? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

    private StatusCountdown? _countdown;
    private StatusLifetime? _local;
    private bool _desktopClockShared;
    private WeakReference<Control>? _returnFocus;
    internal StatusLifetime? CurrentLifetime { get; private set; }
    internal long DisplayOrder { get; private set; }
    private bool _attached, _queued;

    public StatusCard()
    {
        InitializeComponent();
        GettingFocus += (_, args) =>
        {
            // Clicking the cross must not blur a draft or trigger validation on the field being edited.
            if (args.NavigationMethod == NavigationMethod.Pointer && args.NewFocusedElement == CloseButton)
            {
                args.TryCancel();
                return;
            }
            if (args.OldFocusedElement is Control previous && !this.IsVisualAncestorOf(previous))
                _returnFocus = new WeakReference<Control>(previous);
        };
        UiMotion.SetEffect(this, MotionEffect.Fade);
        UiMotion.SetIsShown(this, false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        QueueRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _returnFocus = null;
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        var property = change.Property;
        if (property == TextProperty || property == EventKeyProperty || property == IsActiveProperty ||
            property == IsErrorProperty || property == CategoryProperty || property == IsPendingProperty)
        {
            Unsubscribe();
            // The desktop window may still own a snapshot with this clock after
            // the source is detached or recycled. Do not cancel that deadline.
            if (!_desktopClockShared) _local?.Dispose();
            _desktopClockShared = false;
            _local = null;
            QueueRefresh();
        }
        else if (property == DescriptionProperty || property == ActionsProperty ||
                 property == IsInformationalProperty || property == DismissCommandProperty)
            QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (!_attached || _queued) return;
        _queued = true;
        // Let all bindings for the operation settle before choosing duration and identity.
        Dispatcher.UIThread.Post(Refresh);
    }

    private StatusLifetime DesktopClock => EventKey is { } key ?
        StatusLifetime.For(key, IsError, Category) :
        _local ??= new StatusLifetime(StatusLifetime.DurationFor(Category, IsError));

    internal object DesktopIdentity => EventKey ?? (IsPending ? (object)this : DesktopClock);
    internal bool CanPresentDesktop => IsActive && !string.IsNullOrWhiteSpace(Text) &&
        (IsPending || !DesktopClock.IsDismissed);

    // Capture data only: detached buttons and generic dismissal commands may act on
    // a newer source event. The snapshot retains only the original deadline.
    internal DesktopSnapshot SnapshotDesktop()
    {
        var clock = IsPending ? null : DesktopClock;
        _desktopClockShared = clock is not null && EventKey is null;
        return new(Text, Description, IsError, IsInformational, Category, EventKey,
            clock, DesktopPrivacySensitive);
    }

    internal DesktopNotificationService? DesktopOwner { get; set; }
    internal bool DesktopPrivacySensitive { get; set; }
    private bool _desktopPreviewAllowed = true;

    internal void SetDesktopPreviewVisibility(bool allowed)
    {
        _desktopPreviewAllowed = allowed;
        Render();
    }

    internal sealed record DesktopSnapshot(string? Text, string? Description, bool IsError,
        bool IsInformational, StatusCategory Category, object? EventKey,
        StatusLifetime? Clock, bool PrivacySensitive)
    {
        internal StatusCard Restore()
        {
            var card = new StatusCard
            {
                Text = Text, Description = Description, IsError = IsError, IsInformational = IsInformational,
                Category = Category, EventKey = EventKey,
                DesktopPrivacySensitive = PrivacySensitive
            };
            card._local = Clock;
            return card;
        }
    }

    internal void PrepareForDesktop()
    {
        Render();
        UiMotion.SetIsShown(this, true);
    }

    internal void DismissDesktop()
    {
        if (IsPending) return;
        var clock = EventKey is { } key ? StatusLifetime.For(key, IsError, Category) :
            _local ??= new StatusLifetime(StatusLifetime.DurationFor(Category, IsError));
        if (!clock.IsDismissed)
        {
            // When hidden by preferences before attachment, the command still owns the event.
            var attached = CurrentLifetime is not null;
            clock.Dismiss();
            if (!attached) Dismiss();
        }
    }

    private void Refresh()
    {
        _queued = false;
        if (!_attached) return;
        Unsubscribe();
        var stack = Parent as StatusStack;
        if (!IsActive || string.IsNullOrWhiteSpace(Text))
        {
            UiMotion.SetIsShown(this, false);
            stack?.RefreshOrder();
            DesktopOwner?.RefreshOperation(this);
            return;
        }

        if (!IsPending)
        {
            CurrentLifetime = EventKey is { } key ? StatusLifetime.For(key, IsError, Category) :
                _local ??= new StatusLifetime(StatusLifetime.DurationFor(Category, IsError));
            if (CurrentLifetime.IsDismissed)
            {
                CurrentLifetime = null;
                UiMotion.SetIsShown(this, false);
                stack?.RefreshOrder();
                DesktopOwner?.RefreshOperation(this);
                return;
            }

            CurrentLifetime.Changed += OnLifetimeChanged;
        }

        Render();
        DisplayOrder = CurrentLifetime?.StartedAt ?? 0;
        if (stack is null || IsPending || DesktopNotificationService.OperationHost is not null)
            UiMotion.SetIsShown(this, true);
        stack?.RefreshOrder();
        DesktopOwner?.RefreshOperation(this);
        if (CurrentLifetime is { } clock) _countdown = new StatusCountdown(this, Countdown, clock);
        else Countdown.IsVisible = false;
    }

    private void Render()
    {
        Message.Text = Text;
        Details.Text = Description;
        Details.IsVisible = !string.IsNullOrWhiteSpace(Description) && (!DesktopPrivacySensitive || _desktopPreviewAllowed);
        ActionHost.Content = Actions;
        ActionHost.IsVisible = Actions is not null;
        Body.IsVisible = Details.IsVisible || ActionHost.IsVisible;
        PendingIcon.IsVisible = IsPending;
        PendingProgress.IsVisible = IsPending && Actions is null;
        ResultIcon.IsVisible = !IsPending && !IsError && !IsInformational;
        InfoIcon.IsVisible = !IsPending && !IsError && IsInformational;
        ErrorIcon.IsVisible = !IsPending && IsError;
        CloseButton.IsVisible = !IsPending;
        Countdown.Classes.Set("error", IsError);
        Countdown.Classes.Set("success", ResultIcon.IsVisible);

    }

    private void Unsubscribe()
    {
        if (CurrentLifetime is not { } clock) return;
        clock.Changed -= OnLifetimeChanged;
        CurrentLifetime = null;
        _countdown?.Dispose();
        _countdown = null;
    }

    private void OnClose(object? sender, RoutedEventArgs args)
    {
        if (IsKeyboardFocusWithin && _returnFocus?.TryGetTarget(out var previous) == true &&
            previous.IsEffectivelyVisible && previous.IsEffectivelyEnabled && TopLevel.GetTopLevel(previous) == TopLevel.GetTopLevel(this))
            previous.Focus();
        CurrentLifetime?.Dismiss();
    }

    private void Dismiss()
    {
        if (DismissCommand is { } command && command.CanExecute(null)) command.Execute(null);
    }

    private void OnLifetimeChanged()
    {
        if (CurrentLifetime is not { IsDismissed: true } clock) return;
        var wasShown = UiMotion.GetIsShown(this) == true;
        Unsubscribe();
        UiMotion.SetIsShown(this, false);
        if (wasShown && !clock.IsCancelled) Dismiss();
        DesktopOwner?.RefreshOperation(this);
    }
}
