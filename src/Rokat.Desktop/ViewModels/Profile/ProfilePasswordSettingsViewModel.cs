using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Manages password setup, changes and removal for the local profile.</summary>
public sealed partial class ProfilePasswordSettingsViewModel(PasswordCredentialStore store, CancellationToken lifetime)
    : ObservableObject
{
    private bool _removingPassword;

    public bool HasPassword => store.HasPassword;

    public TextValue PasswordStatusText => TextValue.Resource(HasPassword
        ? "ProfilePasswordStatusSet"
        : "ProfilePasswordStatusNotSet");

    public TextValue EditorButtonText => TextValue.Resource(HasPassword
        ? "UiChangePassword"
        : "UiSetPassword");

    public TextValue ButtonText => TextValue.Resource(IsBusy && !_removingPassword ? "ProfilePasswordSaving" :
        "UiChangePassword");

    public TextValue RemoveButtonText => TextValue.Resource(IsBusy && _removingPassword
        ? "ProfilePasswordRemoving"
        : "ProfilePasswordConfirmRemove");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleEditorCommand))]
    [NotifyCanExecuteChangedFor(nameof(BeginPasswordRemovalCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelPasswordEditorCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemovePasswordCommand))]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(BeginPasswordRemovalCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemovePasswordCommand))]
    public partial bool IsConfirmingPasswordRemoval { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemovePasswordCommand))]
    public partial string CurrentPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string NewPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string Confirmation { get; set; } = string.Empty;

    [ObservableProperty] public partial bool RevealPassword { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemovePasswordCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleEditorCommand))]
    [NotifyCanExecuteChangedFor(nameof(BeginPasswordRemovalCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelPasswordEditorCommand))]
    [NotifyPropertyChangedFor(nameof(ButtonText))]
    [NotifyPropertyChangedFor(nameof(RemoveButtonText))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorIsStorageFailure), nameof(ErrorIsValidation))]
    public partial TextValue? Error { get; set; }
    [ObservableProperty] public partial TextValue? Status { get; set; }
    public bool ErrorIsStorageFailure => Error?.ResourceKey == "ProfilePasswordStorageError";
    public bool ErrorIsValidation => Error is not null && !ErrorIsStorageFailure;

    [RelayCommand]
    private void DismissStatus() => Status = null;

    [RelayCommand]
    private void DismissError() => Error = null;

    private bool CanSave()
    {
        return IsExpanded && !IsConfirmingPasswordRemoval && !IsBusy && !store.IsPasswordRemovalPending &&
               NewPassword.Length > 0 && Confirmation.Length > 0 &&
               (!HasPassword || CurrentPassword.Length > 0);
    }

    private bool CanEnterPasswordRemoval => IsExpanded && !IsBusy && HasPassword &&
                                             (!store.IsLocalProtectionPending || store.IsPasswordRemovalPending);

    private bool CanRemovePassword() =>
        CanEnterPasswordRemoval && IsConfirmingPasswordRemoval && CurrentPassword.Length > 0;

    [RelayCommand(CanExecute = nameof(CanToggleEditor))]
    private void ToggleEditor()
    {
        ResetPasswordDraft();
        IsExpanded = true;
    }

    private bool CanToggleEditor() => !IsExpanded && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanBeginPasswordRemoval))]
    private void BeginPasswordRemoval()
    {
        ResetPasswordDraft();
        IsConfirmingPasswordRemoval = true;
    }

    private bool CanBeginPasswordRemoval() => CanEnterPasswordRemoval && !IsConfirmingPasswordRemoval;

    [RelayCommand(CanExecute = nameof(CanCancelPasswordEditor))]
    private void CancelPasswordEditor()
    {
        ClearSensitiveInput();
    }

    private bool CanCancelPasswordEditor() => IsExpanded && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task<bool> SaveAsync() => SavePasswordAsync(lifetime);

    private async Task<bool> SavePasswordAsync(CancellationToken token)
    {
        Error = null;
        Status = null;
        if (NewPassword.Length < PasswordCredentialStore.MinimumPasswordLength ||
            NewPassword.Length > PasswordCredentialStore.MaximumPasswordLength ||
            string.IsNullOrWhiteSpace(NewPassword))
        {
            Error = TextValue.Resource("ProfilePasswordTooShort");
            return false;
        }

        if (HasPassword && string.IsNullOrEmpty(CurrentPassword))
        {
            Error = TextValue.Resource("ProfilePasswordWrongCurrent");
            return false;
        }

        if (NewPassword != Confirmation)
        {
            Error = TextValue.Resource("ProfilePasswordMismatch");
            return false;
        }

        IsBusy = true;
        try
        {
            if (!await DesktopProfileFiles.SetPasswordAsync(store, HasPassword ? CurrentPassword : null, NewPassword,
                    token))
            {
                Error = TextValue.Resource("ProfilePasswordWrongCurrent");
                return false;
            }

            if (token.IsCancellationRequested) return false;
            NotifyPasswordStateChanged();
            ClearSensitiveInput();
            Status = TextValue.Resource("ProfilePasswordSaved");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          InvalidDataException or CryptographicException)
        {
            NotifyPasswordStateChanged();
            Error = TextValue.Resource(store.IsLocalProtectionPending
                ? "ProfilePasswordProtectionIncomplete"
                : "ProfilePasswordStorageError");
        }
        finally
        {
            IsBusy = false;
        }

        return false;
    }

    [RelayCommand(CanExecute = nameof(CanRemovePassword))]
    private async Task RemovePasswordAsync()
    {
        Error = null;
        Status = null;
        if (string.IsNullOrEmpty(CurrentPassword))
        {
            Error = TextValue.Resource("ProfilePasswordWrongCurrent");
            return;
        }

        _removingPassword = true;
        IsBusy = true;
        try
        {
            if (!await DesktopProfileFiles.RemovePasswordAsync(store, CurrentPassword, lifetime))
            {
                Error = TextValue.Resource("ProfilePasswordWrongCurrent");
                return;
            }

            if (lifetime.IsCancellationRequested) return;
            NotifyPasswordStateChanged();
            ClearSensitiveInput();
            Status = TextValue.Resource("ProfilePasswordRemoved");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          InvalidDataException or CryptographicException)
        {
            NotifyPasswordStateChanged();
            Error = TextValue.Resource(store.IsPasswordRemovalPending
                ? "ProfilePasswordRemovalIncomplete"
                : "ProfilePasswordStorageError");
        }
        finally
        {
            _removingPassword = false;
            IsBusy = false;
        }
    }

    public void ClearSensitiveInput()
    {
        IsConfirmingPasswordRemoval = false;
        IsExpanded = false;
        ResetPasswordDraft();
    }

    private void NotifyPasswordStateChanged()
    {
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(PasswordStatusText));
        OnPropertyChanged(nameof(EditorButtonText));
        OnPropertyChanged(nameof(ButtonText));
        BeginPasswordRemovalCommand.NotifyCanExecuteChanged();
        RemovePasswordCommand.NotifyCanExecuteChanged();
    }

    private void ResetPasswordDraft()
    {
        CurrentPassword = string.Empty;
        NewPassword = string.Empty;
        Confirmation = string.Empty;
        RevealPassword = false;
        Error = store.IsPasswordRemovalPending
            ? TextValue.Resource("ProfilePasswordRemovalIncomplete")
            : store.IsLocalProtectionPending
                ? TextValue.Resource("ProfilePasswordProtectionIncomplete")
                : null;
        Status = null;
    }
}
