using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Profile;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Displays profile sync, copies and recovery actions in settings and on the first code offer.</summary>
public sealed partial class NetworkSettingsView : UserControl
{
    private NetworkSettingsViewModel? _model;
    private InputElement? _previousFocus;

    public NetworkSettingsView()
    {
        InitializeComponent();
        KeyDown += OnKeyDown;
        this.ObserveAttachedDataContext<NetworkSettingsViewModel>(ObserveModel);
    }

    private void ObserveModel(NetworkSettingsViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        if (_model is not null)
        {
            _model.PropertyChanging -= OnModelPropertyChanging;
            _model.PropertyChanged -= OnModelPropertyChanged;
        }
        _previousFocus = null;
        _model = model;
        if (model is null) return;
        model.PropertyChanging += OnModelPropertyChanging;
        model.PropertyChanged += OnModelPropertyChanged;
        if (model.IsCodeVisible) FocusRecoveryCode();
    }

    private void FocusRecoveryCode() => Dispatcher.UIThread.Post(() =>
    {
        if (_model is not { IsCodeVisible: true, IsConfirmationVisible: false } || !RecoveryCodeField.IsEffectivelyVisible) return;
        RecoveryCodeField.Focus();
        RevealedCode.BringIntoView();
    }, DispatcherPriority.Loaded);

    private void OnModelPropertyChanging(object? sender, System.ComponentModel.PropertyChangingEventArgs args)
    {
        // Capture the source before the confirmation disables the form and clears keyboard focus.
        if (args.PropertyName == nameof(NetworkSettingsViewModel.PendingAction) && _model?.IsConfirmationVisible == false)
            _previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as InputElement;
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_model is not { } model) return;
        switch (args.PropertyName)
        {
            case nameof(NetworkSettingsViewModel.IsCodeVisible) when model.IsCodeVisible:
                FocusRecoveryCode();
                return;
            case nameof(NetworkSettingsViewModel.IsCodeVisible) when !model.IsConfirmationVisible:
                Dispatcher.UIThread.Post(() =>
                {
                    if (_model == model && ShowCodeButton.IsEffectivelyVisible)
                        ShowCodeButton.Focus();
                }, DispatcherPriority.Loaded);
                return;
            case nameof(NetworkSettingsViewModel.IsUnavailableCodeExpanded) when model.IsUnavailableCodeExpanded:
                Dispatcher.UIThread.Post(() =>
                {
                    if (_model != model || model.IsConfirmationVisible || !CreateCodeButton.IsEffectivelyVisible) return;
                    CreateCodeButton.Focus();
                    CreateCodeButton.BringIntoView();
                }, DispatcherPriority.Loaded);
                return;
            case nameof(NetworkSettingsViewModel.SelectedCopy) when model.NeedsCode:
                Dispatcher.UIThread.Post(() =>
                {
                    if (_model != model || !model.NeedsCode || model.IsConfirmationVisible) return;
                    var input = this.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(box => box is { Name: "UnlockCodeField", IsEffectivelyVisible: true });
                    input?.Focus();
                    input?.BringIntoView();
                });
                break;
        }
        if (args.PropertyName != nameof(NetworkSettingsViewModel.PendingAction)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_model != model) return;
            if (model.IsConfirmationVisible)
            {
                FocusConfirmationButton(confirm: false);
            }
            else
            {
                var previous = _previousFocus;
                _previousFocus = null;
                if (previous is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } || !previous.Focus())
                    RestoreRecoveryFocus();
            }
        });
    }

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (_model is not { IsConfirmationVisible: true } model) return;
        switch (args)
        {
            case { Key: Key.Escape } when !model.IsBusy:
                model.CancelConfirmationCommand.Execute(null);
                args.Handled = true;
                break;
            case { Key: Key.Tab }:
                var cancel = FindConfirmationButton(confirm: false);
                FocusConfirmationButton(confirm: cancel?.IsFocused == true || ReferenceEquals(args.Source, cancel));
                args.Handled = true;
                break;
        }
    }

    private Button? FindConfirmationButton(bool confirm)
    {
        var name = _model?.IsResetConfirmation == true
            ? (confirm ? "ConfirmActionButton" : "CancelConfirmationButton")
            : (confirm ? "ConfirmCopyActionButton" : "CancelCopyConfirmationButton");
        return this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.Name == name && button.IsEffectivelyVisible);
    }

    private void FocusConfirmationButton(bool confirm)
    {
        var button = FindConfirmationButton(confirm);
        button?.Focus();
        button?.BringIntoView();
    }

    private void RestoreRecoveryFocus()
    {
        foreach (var button in new[] { ResetCodeButton, CreateCodeButton, ShowCodeButton, UnavailableCodeButton })
            if (button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.Focus()) return;
        var details = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled &&
                                      ReferenceEquals(button.CommandParameter, _model?.SelectedCopy) &&
                                      ReferenceEquals(button.Command, _model?.SelectCopyCommand));
        details?.Focus();
    }

    private void OnOpenResetOptionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_model is { IsCodeVisible: true }) FocusRecoveryCode();
        else if (_model is { IsUnavailableCodeExpanded: true, IsConfirmationVisible: false })
        {
            CreateCodeButton.Focus();
            CreateCodeButton.BringIntoView();
        }
    }

    private void OnCopyCodeClick(object? sender, Avalonia.Interactivity.RoutedEventArgs _) =>
        UiEvent.Observe(CopyCodeAsync());

    private void OnCopyLinkClick(object? sender, Avalonia.Interactivity.RoutedEventArgs _)
    {
        if (sender is Button { CommandParameter: NetworkCopyViewModel { CanRecover: true } copy } && _model is { } model)
            UiEvent.Observe(CopyLinkAsync(model, copy));
    }

    private async Task CopyLinkAsync(NetworkSettingsViewModel model, NetworkCopyViewModel copy)
    {
        try
        {
            var link = await ConnectionLinkParser.BuildForSharingAsync(copy.Address);
            if (_model != model || !copy.CanRecover) return;
            model.ReportLinkCopy(await this.TryWriteClipboardTextAsync(link));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.ReportLinkCopy(false);
        }
    }

    private async Task CopyCodeAsync()
    {
        if (_model is not { CanCopyCode: true } model) return;
        try
        {
            if (!await this.TryWriteClipboardTextAsync(model.Code))
            {
                model.ReportCodeCopyFailed();
                return;
            }
            model.ReportCodeCopied();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.ReportCodeCopyFailed();
        }
    }

    private void OnSaveCodeClick(object? sender, Avalonia.Interactivity.RoutedEventArgs _) =>
        UiEvent.Observe(SaveCodeAsync());

    private async Task SaveCodeAsync()
    {
        if (_model is not { CanSaveCode: true } model || TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var file = await owner.SaveFilePickerFromLocalFolderAsync(new FilePickerSaveOptions
            {
                Title = Strings.Get("NetworkUserSaveCodeDialog"),
                SuggestedFileName = "Rokat-recovery.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType(Strings.Get("FileDialogTextType")) { Patterns = ["*.txt"] }]
            });
            if (file is null || _model != model || !model.CanSaveCode) return;
            var content = model.CreateRecoveryFileText();
            await using var stream = await file.OpenWriteAsync();
            await WriteRecoveryFileAsync(stream, content);
            model.ReportCodeSaved();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            model.ReportCodeSaveFailed();
        }
    }

    internal static async Task WriteRecoveryFileAsync(Stream stream, string content)
    {
        if (stream.CanSeek)
        {
            stream.SetLength(0);
            stream.Position = 0;
        }

        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 1024, leaveOpen: true);
        await writer.WriteAsync(content);
        await writer.FlushAsync();
    }
}
