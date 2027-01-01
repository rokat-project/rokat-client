using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Serilog;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Creates or unlocks a portable profile before any server credentials can be used.</summary>
public sealed partial class ProfileUnlockViewModel : ObservableObject, IDisposable
{
    private readonly PasswordCredentialStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private Func<Uri, Task>? _launchUri;
    private bool _disposed;
    private bool _initialized;
    private bool _vaultUnlocked;

    public ProfileUnlockViewModel(PasswordCredentialStore store, Func<Uri, Task> launchUri)
    {
        _store = store;
        _launchUri = launchUri;
        IsCreating = !store.Exists;
        IsPasswordRequired = IsCreating;
        IsBusy = !IsCreating;
    }

    public event EventHandler? Unlocked;
    public bool IsCreating { get; }
    internal bool IsWaitingForPassword => _initialized && !_disposed && !IsCreating && !IsBusy &&
        IsPasswordRequired && Error is null;

    public TextValue Heading => TextValue.Resource(!IsPasswordRequired ? "ProfilePasswordCheckingTitle" :
        IsCreating ? "ProfilePasswordCreateTitle" : "ProfilePasswordUnlockTitle");

    public TextValue Explanation => TextValue.Resource(IsCreating ? "ProfilePasswordCreateHelp" : "ProfilePasswordUnlockHelp");

    public TextValue ActionText => TextValue.Resource(IsCreating ? "UiCreateProfile" : "ProfilePasswordUnlock");

    [ObservableProperty] public partial string Password { get; set; } = string.Empty;
    [ObservableProperty] public partial string Confirmation { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsPasswordRequired { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPasswordValidation))]
    public partial TextValue? Error { get; private set; }

    public bool HasPasswordValidation => Error?.ResourceKey is
        "ProfilePasswordIncorrect" or "ProfilePasswordMismatch" or "ProfilePasswordTooShort";

    partial void OnPasswordChanged(string value) => ClearPasswordValidation();
    partial void OnConfirmationChanged(string value)
    {
        if (!IsBusy && Error?.ResourceKey == "ProfilePasswordMismatch") Error = null;
    }

    private void ClearPasswordValidation()
    {
        if (!IsBusy && HasPasswordValidation)
            Error = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenProfileDirectoryAsync() =>
        _launchUri?.Invoke(new Uri(Path.GetFullPath(DesktopDataDirectory.Root) + Path.DirectorySeparatorChar)) ??
        Task.CompletedTask;

    public async Task InitializeAsync()
    {
        if (_initialized || _disposed) return;
        _initialized = true;
        if (IsCreating) return;
        var unlocked = false;
        try
        {
            _vaultUnlocked =
                await _store.TryUnlockOnDeviceAsync(_lifetime.Token).ConfigureAwait(true);
            if (_vaultUnlocked)
            {
                await DesktopProfileFiles.OpenAsync(_store, _lifetime.Token).ConfigureAwait(true);
                unlocked = true;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (InvalidDataException error)
        {
            LogUnlockFailure(error, "ProfileUnlockDevice", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordInvalidStore");
        }
        catch (CryptographicException error)
        {
            LogUnlockFailure(error, "ProfileUnlockDevice", LogEventLevel.Warning);
            Error = TextValue.Resource("ProfilePasswordIncorrect");
        }
        catch (IOException error)
        {
            LogUnlockFailure(error, "ProfileUnlockDevice", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        catch (UnauthorizedAccessException error)
        {
            LogUnlockFailure(error, "ProfileUnlockDevice", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            LogUnlockFailure(error, "ProfileUnlockDevice", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        finally
        {
            IsBusy = false;
        }

        if (_disposed) return;
        if (unlocked) Unlocked?.Invoke(this, EventArgs.Empty);
        else IsPasswordRequired = true;
    }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        if (_disposed || IsBusy || !IsPasswordRequired) return;
        Error = null;
        if (!_vaultUnlocked && IsCreating && (Password.Length < PasswordCredentialStore.MinimumPasswordLength ||
                                              string.IsNullOrWhiteSpace(Password)))
        {
            Error = TextValue.Resource("ProfilePasswordTooShort");
            return;
        }

        if (!_vaultUnlocked && IsCreating && Password != Confirmation)
        {
            Error = TextValue.Resource("ProfilePasswordMismatch");
            return;
        }

        IsBusy = true;
        var unlocked = false;
        try
        {
            if (!_vaultUnlocked)
            {
                if (IsCreating) await _store.CreateAsync(Password, _lifetime.Token).ConfigureAwait(true);
                else await _store.UnlockAsync(Password, _lifetime.Token).ConfigureAwait(true);
                _vaultUnlocked = true;
            }

            await DesktopProfileFiles.OpenAsync(_store, _lifetime.Token).ConfigureAwait(true);
            unlocked = !_lifetime.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (CryptographicException error)
        {
            if (IsCreating) LogUnlockFailure(error, "CreateProfileVault", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordIncorrect");
        }
        catch (InvalidDataException error)
        {
            LogUnlockFailure(error, IsCreating ? "CreateProfileVault" : "UnlockProfileVault", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordInvalidStore");
        }
        catch (IOException error)
        {
            LogUnlockFailure(error, IsCreating ? "CreateProfileVault" : "UnlockProfileVault", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        catch (UnauthorizedAccessException error)
        {
            LogUnlockFailure(error, IsCreating ? "CreateProfileVault" : "UnlockProfileVault", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            LogUnlockFailure(error, IsCreating ? "CreateProfileVault" : "UnlockProfileVault", LogEventLevel.Error);
            Error = TextValue.Resource("ProfilePasswordStorageError");
        }
        finally
        {
            Password = string.Empty;
            Confirmation = string.Empty;
            IsBusy = false;
        }

        if (unlocked) Unlocked?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _launchUri = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        Password = string.Empty;
        Confirmation = string.Empty;
    }

    private static void LogUnlockFailure(Exception error, string operation, LogEventLevel level)
    {
        Log.Logger.WriteSafeFailure(error, operation, level);
    }
}
