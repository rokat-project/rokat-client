using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Renders server file limits, stored data and uploads.</summary>
public sealed partial class AdministrationStorageView : UserControl
{
    private AdministrationViewModel? _model;
    private Button? _cleanupInvoker;
    private int _focusRevision;

    public AdministrationStorageView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<AdministrationViewModel>(ObserveModel);
    }

    private void ObserveModel(AdministrationViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        if (_model is not null) _model.PropertyChanged -= OnModelPropertyChanged;
        _focusRevision++;
        _model = model;
        if (model is not null) model.PropertyChanged += OnModelPropertyChanged;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not AdministrationViewModel model || !ReferenceEquals(model, _model) ||
            args.PropertyName != nameof(AdministrationViewModel.IsStorageCleanupConfirmationVisible) ||
            !model.IsStorageCleanupConfirmationVisible) return;

        var revision = ++_focusRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _focusRevision || !ReferenceEquals(model, _model) ||
                !model.IsStorageCleanupConfirmationVisible || !model.CanEdit) return;
            StorageCleanupConfirmation.BringIntoView();
            StorageCleanupCancelButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnStorageCleanupRequested(object? sender, RoutedEventArgs args)
    {
        _cleanupInvoker = sender as Button;
    }

    private void OnStorageCleanupCancelClicked(object? sender, RoutedEventArgs args)
        => RestoreCleanupFocus();

    internal bool CancelCleanupFromKeyboard()
    {
        if (_model is not { IsStorageCleanupConfirmationVisible: true } model) return false;
        model.CancelStorageCleanupCommand.Execute(null);
        RestoreCleanupFocus();
        return true;
    }

    private void RestoreCleanupFocus()
    {
        var invoker = _cleanupInvoker;
        _cleanupInvoker = null;
        if (invoker is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (invoker is { IsEffectivelyVisible: true, IsEnabled: true }) invoker.Focus();
        }, DispatcherPriority.Loaded);
    }
}
