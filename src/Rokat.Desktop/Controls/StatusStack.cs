using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Metadata;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.Controls;

/// <summary>Declares notifications in their original binding scope without occupying a layout slot.</summary>
public sealed class StatusStack : Control
{
    public static readonly StyledProperty<bool> AboveComposerProperty =
        AvaloniaProperty.Register<StatusStack, bool>(nameof(AboveComposer));

    private Visual[]? _ancestors;
    private NotificationHost? _host;
    private bool _queued;

    // Keep data context, localization and commands here. The desktop service presents only
    // the visuals; the local host is a fallback for isolated views without that service.
    [Content]
    public IAvaloniaList<ILogical> Children => LogicalChildren;
    public bool AboveComposer { get => GetValue(AboveComposerProperty); set => SetValue(AboveComposerProperty, value); }

    internal NotificationHost? Target
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            RemoveCards();
            QueueUpdate();
        }
    }

    public StatusStack() => IsVisible = false;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != AboveComposerProperty && change.Property != NotificationHost.ComposerHostProperty) return;
        RemoveCards();
        if (this.IsAttachedToVisualTree()) QueueUpdate();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        foreach (var card in Children.Cast<StatusCard>()) card.PropertyChanged += OnCardChanged;
        QueueUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopNotificationService.OperationHost?.DetachOperations(Children.Cast<StatusCard>());
        foreach (var card in Children.Cast<StatusCard>()) card.PropertyChanged -= OnCardChanged;
        Disconnect();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCardChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == StatusCard.TextProperty || e.Property == StatusCard.IsActiveProperty ||
            e.Property == StatusCard.EventKeyProperty || e.Property == StatusCard.IsErrorProperty ||
            e.Property == StatusCard.CategoryProperty || e.Property == StatusCard.IsPendingProperty ||
            e.Property == IsVisibleProperty)
            QueueUpdate();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) QueueUpdate();
    }

    private bool HasContent() => Children.Cast<StatusCard>()
        .Any(card => card.IsVisible || (card.IsActive && !string.IsNullOrWhiteSpace(card.Text)));

    private void QueueUpdate()
    {
        // Most message templates never have feedback to display.
        if (_queued || (_ancestors is null && !HasContent())) return;
        _queued = true;
        Dispatcher.UIThread.Post(Update);
    }

    private void Update()
    {
        _queued = false;
        if (!this.IsAttachedToVisualTree()) return;
        if (DesktopNotificationService.OperationHost is { } desktop)
        {
            RemoveCards();
            desktop.SynchronizeOperations(Children.Cast<StatusCard>());
            return;
        }
        if (!HasContent())
        {
            Disconnect();
            return;
        }

        if (_ancestors is null)
        {
            _ancestors = this.GetVisualAncestors().ToArray();
            foreach (var ancestor in _ancestors) ancestor.PropertyChanged += OnAncestorChanged;
        }

        // A hidden tab or a recycled template must not leave interactive cards in the window.
        if (this.GetVisualParent()?.IsEffectivelyVisible != true)
        {
            RemoveCards();
            return;
        }

        if (_host is not null) return;
        _host = Target ?? NotificationHost.Find(this);
        foreach (var card in Children.Cast<StatusCard>()) _host.Add(card);
    }

    private void RemoveCards()
    {
        if (_host is null) return;
        foreach (var card in Children.Cast<StatusCard>()) _host.Remove(card);
        _host = null;
    }

    private void Disconnect()
    {
        RemoveCards();
        if (_ancestors is null) return;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors = null;
    }

    internal void RefreshOrder()
    {
        if (DesktopNotificationService.OperationHost is { } desktop)
            desktop.SynchronizeOperations(Children.Cast<StatusCard>());
        else _host?.RefreshOrder();
    }
}
