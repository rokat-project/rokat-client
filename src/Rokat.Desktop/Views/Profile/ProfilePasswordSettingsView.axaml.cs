using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.ViewModels.Profile;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Hosts the local profile password settings on the devices and synchronization page.</summary>
public sealed partial class ProfilePasswordSettingsView : UserControl
{
    private ProfilePasswordSettingsViewModel? _model;
    private bool _pointerActivationPending;

    public ProfilePasswordSettingsView()
    {
        InitializeComponent();
        PasswordEditorButton.AddHandler(PointerReleasedEvent, OnPasswordEditorPointerReleased,
            RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => ObserveModel();
        AttachedToVisualTree += (_, _) => ObserveModel();
        DetachedFromVisualTree += (_, _) => StopObservingModel();
    }

    private void ObserveModel()
    {
        StopObservingModel();
        if (!this.IsAttachedToVisualTree() || DataContext is not ProfilePasswordSettingsViewModel model) return;
        _model = model;
        model.PropertyChanged += OnModelChanged;
    }

    private void StopObservingModel()
    {
        if (_model is not { } model) return;
        model.PropertyChanged -= OnModelChanged;
        _model = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ProfilePasswordSettingsViewModel.IsConfirmingPasswordRemoval) ||
            _model is not { IsConfirmingPasswordRemoval: true } model) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_model, model) && model.IsConfirmingPasswordRemoval && IsDevicesSettingsActive() &&
                RemovalCurrentPasswordInput.IsEffectivelyVisible)
                RemovalCurrentPasswordInput.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnPasswordEditorButtonClick(object? sender, RoutedEventArgs args)
    {
        var openedWithPointer = _pointerActivationPending;
        _pointerActivationPending = false;
        if (_model is not { } model) return;

        // Button.Click precedes the command that reveals the form and hides the opener.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_model, model) || !model.IsExpanded || model.IsConfirmingPasswordRemoval ||
                !IsDevicesSettingsActive()) return;

            if (openedWithPointer)
                PasswordEditorHeading.Focus(NavigationMethod.Pointer);
            else
            {
                var input = model.HasPassword ? CurrentPasswordInput : NewPasswordInput;
                if (input.IsEffectivelyVisible) input.Focus(NavigationMethod.Tab);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnPasswordEditorPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (args.InitialPressMouseButton != MouseButton.Left) return;

        _pointerActivationPending = true;
        Dispatcher.UIThread.Post(() => _pointerActivationPending = false, DispatcherPriority.Input);
    }

    private void OnCancelPasswordEditorClick(object? sender, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsDevicesSettingsActive() && PasswordEditorButton.IsEffectivelyVisible)
                PasswordEditorButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private bool IsDevicesSettingsActive() =>
        this.IsAttachedToVisualTree() && IsEffectivelyVisible &&
        this.FindAncestorOfType<Shell.SettingsView>()?.DataContext is MainWindowViewModel
        {
            IsSettingsOpen: true,
            IsDevicesSettingsTab: true
        };
}
