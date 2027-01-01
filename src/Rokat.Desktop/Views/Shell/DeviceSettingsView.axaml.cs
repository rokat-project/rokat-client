using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Displays registered profile devices and history synchronization.</summary>
public sealed partial class DeviceSettingsView : UserControl
{
    private DeviceSettingsViewModel? _viewModel;

    public DeviceSettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnKeyDown;
    }

    private void OnDataContextChanged(object? sender, EventArgs args)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as DeviceSettingsViewModel;
        if (_viewModel is not null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(DeviceSettingsViewModel.IsRenameEditing) or
            nameof(DeviceSettingsViewModel.HasPendingConfirmation))) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.HasPendingConfirmation == true) DeviceActionCancelButton.Focus();
            else if (_viewModel?.IsRenameEditing == true)
            {
                var field = DeviceList.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(input => input is { Name: "DeviceNameField", IsEffectivelyVisible: true });
                field?.Focus();
                field?.SelectAll();
                field?.BringIntoView();
            }
            else DeviceList.Focus();
        });
    }

    private void OnCopyDeviceIdClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(CopyDeviceIdAsync(sender));

    private async Task CopyDeviceIdAsync(object? sender)
    {
        if (sender is not MenuItem { CommandParameter: DeviceDto device } ||
            _viewModel is null) return;
        var succeeded = false;
        try { succeeded = await this.TryWriteClipboardTextAsync(device.DeviceId.ToString()); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
        _viewModel.ReportDeviceIdCopy(succeeded);
    }

    private void OnBeginRenameClick(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { CommandParameter: DeviceDto device } && _viewModel is not null)
            _viewModel.BeginRenameCommand.Execute(device);
    }

    private void OnDisconnectDeviceClick(object? sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { CommandParameter: DeviceDto device } && _viewModel is not null)
            _viewModel.DisconnectCommand.Execute(device);
    }

    private void OnKeyDown(object? sender, KeyEventArgs args) =>
        UiEvent.Observe(HandleDeviceKeyAsync(args));

    private async Task HandleDeviceKeyAsync(KeyEventArgs args)
    {
        if (_viewModel is null) return;
        switch (args)
        {
            case { Key: Key.Escape } when _viewModel.HasPendingConfirmation && !_viewModel.IsBusy:
                _viewModel.CancelDeviceActionCommand.Execute(null);
                args.Handled = true;
                break;
            case { Key: Key.Escape } when _viewModel.IsRenameEditing && !_viewModel.IsBusy:
                _viewModel.CancelRenameCommand.Execute(null);
                args.Handled = true;
                break;
            case { Key: Key.Enter, Source: TextBox { Name: "DeviceNameField" } }
                when _viewModel.RenameCommand.CanExecute(null):
                args.Handled = true;
                await _viewModel.RenameCommand.ExecuteAsync(null);
                break;
        }
    }
}
