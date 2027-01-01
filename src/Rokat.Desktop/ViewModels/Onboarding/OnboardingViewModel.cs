using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Connections;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Controls.Brand;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.Services.Statistics;
using Rokat.Desktop.SingleInstance;
using Rokat.Desktop.ViewModels.Profile;
using Rokat.Desktop.ViewModels.Shell;
using Serilog;
using static Rokat.Desktop.Services.Preferences.OnboardingState;

namespace Rokat.Desktop.ViewModels.Onboarding;

/// <summary>Guides first launch, persists resumable progress and owns cancellable local setup operations.</summary>
public sealed partial class OnboardingViewModel : ObservableObject, IAsyncDisposable
{
    private enum WelcomePanel { Start, Network }

    private readonly PasswordCredentialStore _store;
    private readonly OnboardingState _state;
    private readonly DesktopLocalProfile _profile = DesktopLocalProfile.Load();
    private ProfileEditorSnapshot? _pendingProfile;
    private readonly Func<ConnectionLink, string?, string, CancellationToken, Task<ServerContext>> _connect;
    private readonly Func<ServerContext, CancellationToken, Task> _disconnect;
    private readonly ProfileDeviceUnlock? _deviceUnlock;
    private readonly Func<CancellationToken, Task<string?>>? _pickProfileArchive;
    private readonly Func<Task<string?>>? _readClipboardText;
    private readonly LinkedProfileConnections _linkedConnections;
    private readonly Func<(int Pixels, double Scale)?>? _readDisplay;
    private readonly Stopwatch? _setupTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly OnboardingWorkflow _workflow;
    private CancellationTokenSource? _connectionRequest;
    private string? _connectionActivation;
    private string? _deferredActivation;
    private bool _profileVaultUnlocked;
    private bool _connectionStepFinished;
    private readonly bool _trackConnectionEdits;
    private bool _connectionEdited;
    private bool _completed;
    private bool _disposed;
    private Task? _disposeTask;

    internal OnboardingViewModel(PasswordCredentialStore store,
        OnboardingState state, bool credentialsReady,
        Func<ConnectionLink, string?, string, CancellationToken, Task<ServerContext>> connect,
        Func<ServerContext, CancellationToken, Task> disconnect,
        ProfileDeviceUnlock? deviceUnlock = null,
        Func<CancellationToken, Task<string?>>? pickProfileArchive = null,
        Func<Task<string?>>? readClipboardText = null,
        bool restoringProfile = false,
        Func<StoredServerContext, string?, CancellationToken, Task<ServerContext>>? connectExisting = null,
        Func<(int Pixels, double Scale)?>? readDisplay = null,
        NetworkRecoveryService? networkRecovery = null,
        Func<Uri, CancellationToken, Task<ServerInfoResponse>>? readServer = null,
        Func<ConnectionLink, string?, string, ServerInfoResponse?, CancellationToken, Task<ServerContext>>? connectVerified = null)
    {
        _workflow = new OnboardingWorkflow(() => _disposed, busy => IsBusy = busy,
            error => Error = error, _lifetime.Token);
        _store = store;
        _state = state;
        _connect = connect;
        _disconnect = disconnect;
        _deviceUnlock = deviceUnlock;
        _pickProfileArchive = pickProfileArchive;
        _readClipboardText = readClipboardText;
        IsRecovery = restoringProfile;
        _linkedConnections = new LinkedProfileConnections(connectExisting, ExistingProfiles, _lifetime.Token);
        _linkedConnections.Changed += () => OnPropertyChanged(nameof(HasExistingProfilesCompleted));
        _linkedConnections.Connected += context => ConnectedContext ??= context;
        _readDisplay = readDisplay;
        _networkRecovery = networkRecovery;
        _readServer = readServer;
        _connectVerified = connectVerified;
        _setupTimer = state.Resumed || restoringProfile ? null : Stopwatch.StartNew();
        CredentialsReady = credentialsReady;
        _profileVaultUnlocked = credentialsReady;
        ProfileEditor = new ProfileEditorViewModel((_, draft, _) =>
        {
            _pendingProfile = _profile.Snapshot with
            {
                DisplayName = draft.DisplayName,
                Avatar = draft.Avatar,
                Banner = draft.Banner,
                AvatarCrop = draft.AvatarCrop,
                BannerCrop = draft.BannerCrop
            };
            return Task.FromResult(draft);
        });
        ProfileEditor.Load(_profile.Snapshot with
        {
            DisplayName = credentialsReady ? _profile.DisplayName : string.Empty,
            AboutMe = string.Empty,
            CustomStatus = string.Empty,
            Links = []
        });
        Step = restoringProfile ? WelcomeStep : NormalizeStep(state.Step);
        if (restoringProfile) IsImport = true;
        ConnectionLink = state.ConnectionLink ?? string.Empty;
        _trackConnectionEdits = true;
    }

    internal event EventHandler? ProfileRestored;
    public event EventHandler? Completed;
    public event EventHandler? ReturnToUnlockRequested;
    public ServerContext? ConnectedContext { get; private set; }
    public bool WasImported { get; private set; }
    public string? ConsumedActivationLink { get; private set; }
    public bool IsRecovery { get; }
    public ProfileEditorViewModel ProfileEditor { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcome), nameof(IsProfileSetup), nameof(IsProtection), nameof(IsConnection), nameof(Heading),
        nameof(Description), nameof(CanGoBack), nameof(CanSkip),
        nameof(NextLabel), nameof(SkipLabel), nameof(OrbitScene), nameof(CanChooseProtection),
        nameof(IsProfileFlow), nameof(ShowSteps))]
    public partial int Step { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(SkipCommand),
        nameof(ImportProfileCommand), nameof(PasteLinkCommand), nameof(ChooseProtectionCommand),
        nameof(RestoreExistingProfileCommand), nameof(ToggleNetworkRecoveryCommand),
        nameof(FindNetworkProfileCommand), nameof(ImportNetworkProfileCommand),
        nameof(OpenProfileRecoveryCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcome), nameof(CanGoBack), nameof(CanSkip), nameof(NextLabel),
        nameof(Heading), nameof(Description), nameof(OrbitScene), nameof(ShowWizardNext),
        nameof(IsProfileFlow), nameof(ShowNetworkRecovery), nameof(ShowSteps))]
    public partial bool IsImport { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecoveryArchiveSelected), nameof(ArchiveFileName), nameof(ShowWizardNext))]
    [NotifyCanExecuteChangedFor(nameof(RestoreExistingProfileCommand))]
    public partial string ArchivePath { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextLabel), nameof(CanSkip), nameof(CanChooseProtection))]
    public partial bool ShowProtectionFields { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    public partial bool IsArchivePasswordRequired { get; private set; }
    [ObservableProperty] public partial string Password { get; set; } = string.Empty;
    [ObservableProperty] public partial string Confirmation { get; set; } = string.Empty;
    [ObservableProperty] public partial bool RevealPassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFormError))]
    public partial TextValue? Error { get; set; }

    public bool HasFormError => Error?.ResourceKey is { } key &&
        (key.StartsWith("ConnectionError_", StringComparison.Ordinal) ||
         key is "UiInvalidServerAddress" or "OnboardingLinkRequired" or "ServerState_PasswordRequired" or
             "NetworkRestoreInvalid" or "NetworkRestoreUnavailable" or "ProfilePasswordIncorrect" or
             "ProfilePasswordMismatch" or "ProfilePasswordTooShort" or "OnboardingImportPassword");

    [RelayCommand]
    private void DismissError() => Error = null;

    [ObservableProperty] public partial string ConnectionLink { get; set; }
    [ObservableProperty] public partial string ServerPassword { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ShowServerPassword { get; set; }
    [ObservableProperty] public partial bool IsWaitingForServerSetup { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWelcomeActions), nameof(OrbitScene), nameof(IsProfileFlow),
        nameof(ShowNetworkRecovery), nameof(ShowSteps))]
    private partial WelcomePanel Panel { get; set; }

    public bool ShowWelcomeActions => Panel == WelcomePanel.Start;
    public bool IsProfileFlow => IsProfileSetup || IsImport || (IsWelcome && !ShowWelcomeActions);
    public bool ShowSteps => !IsImport && (!IsWelcome || ShowWelcomeActions);
    public ObservableCollection<ImportedProfileConnection> ExistingProfiles { get; } = [];
    public bool HasExistingProfilesCompleted => _linkedConnections.IsFinished;
    internal Task ConnectLinkedProfilesAsync(IReadOnlyList<StoredServerContext> profiles) =>
        _linkedConnections.ConnectLinkedProfilesAsync(profiles);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelServerConnectionCommand))]
    public partial bool IsConnecting { get; set; }

    private bool CanCancelServerConnection()
    {
        return IsConnecting && _connectionRequest is { IsCancellationRequested: false };
    }

    [RelayCommand(CanExecute = nameof(CanCancelServerConnection))]
    private void CancelServerConnection()
    {
        _connectionRequest?.Cancel();
        CancelServerConnectionCommand.NotifyCanExecuteChanged();
    }

    public bool IsWelcome => Step == WelcomeStep && !IsImport;
    public bool IsProfileSetup => Step == ProfileStep;
    public bool IsProtection => Step == ProtectionStep;
    public bool IsConnection => Step == ConnectionStep;

    public bool CanGoBack => IsImport ? !_profileVaultUnlocked : Step != WelcomeStep;
    public bool CanSkip => IsConnection || (IsProtection && ShowProtectionFields && !HasProfilePassword);
    public bool CredentialsReady { get; private set; }
    public bool HasProfilePassword => _profileVaultUnlocked && _store.HasPassword;
    public bool RecoveryArchiveSelected => !string.IsNullOrWhiteSpace(ArchivePath);
    public string ArchiveFileName => Path.GetFileName(ArchivePath);
    public bool ShowWizardNext => !IsRecovery && (!IsImport || RecoveryArchiveSelected);
    public bool CanChooseProtection => IsProtection && !ShowProtectionFields && !HasProfilePassword;
    public bool CanImportNewProfile => !_store.Exists;
    public StartupOrbitScene OrbitScene => Step switch
    {
        _ when IsImport => StartupOrbitScene.Archive,
        ProfileStep => StartupOrbitScene.Profile,
        ConnectionStep => StartupOrbitScene.Connection,
        ProtectionStep => StartupOrbitScene.Protection,
        _ => Panel == WelcomePanel.Network ? StartupOrbitScene.NetworkRecovery : StartupOrbitScene.Welcome
    };
    public TextValue Heading => TextValue.Resource(IsImport ? "UiProfileRecoveryTitle" : Step switch
    {
        WelcomeStep => "UiWelcome",
        ProtectionStep => "ProfilePasswordCreateTitle",
        _ => $"OnboardingTitle{Step}"
    });
    public TextValue Description => IsWelcome ? string.Empty : TextValue.Resource(IsImport
        ? IsArchivePasswordRequired ? "OnboardingImportHelp" : "OnboardingImportArchiveHelp"
        : $"OnboardingHelp{Step}");

    public TextValue NextLabel => TextValue.Resource(IsImport ? "UiRestoreProfile" :
        IsWelcome ? "UiCreateProfile" :
        IsProfileSetup ? "UiNext" :
        IsConnection ? _readServer is not null && ConnectionPreview is null ? "AddServerCheck" : "Connect" :
        ShowProtectionFields ? "OnboardingSaveAndOpen" :
        IsProtection && !HasProfilePassword ? "OnboardingWithoutPassword" : "UiOpenRokat");

    public TextValue SkipLabel =>
        TextValue.Resource(IsConnection ? "OnboardingWithoutServer" : "OnboardingWithoutPassword");

    private bool CanOperate()
    {
        return !_disposed && !_completed && !IsBusy;
    }

    public Task InitializeAsync()
    {
        return IsRecovery ? Task.CompletedTask : RunAsync(() =>
        {
            _state.Step = Step;
            _state.Save();
            return Task.CompletedTask;
        });
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void ChooseProtection()
    {
        if (CanChooseProtection) ShowProtectionFields = true;
    }

    private bool CanRestoreExistingProfile() => IsRecovery && RecoveryArchiveSelected && CanOperate();

    [RelayCommand(CanExecute = nameof(CanRestoreExistingProfile))]
    private Task RestoreExistingProfileAsync() =>
        CanRestoreExistingProfile() ? RunAsync(RestoreProfileAsync) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void OpenProfileRecovery()
    {
        if (!IsWelcome || !ShowWelcomeActions || !CanImportNewProfile) return;
        Error = null;
        if (string.IsNullOrWhiteSpace(NetworkAddress)) NetworkAddress = ConnectionLink;
        ConsumedActivationLink = _connectionActivation;
        Panel = WelcomePanel.Network;
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void ContinueAfterNetworkRestore()
    {
        if (!_linkedConnections.IsFinished) return;
        _connectionStepFinished = true;
        Move(ProtectionStep);
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task RetryExistingProfileAsync(ImportedProfileConnection? item) => _linkedConnections.RetryExistingProfileAsync(item);

    private string ConnectionInputKind(string? input)
    {
        if (_connectionActivation is not null && string.Equals(_connectionActivation, input?.Trim(), StringComparison.Ordinal))
            return "link";
        return _connectionEdited ? "manual" : "unknown";
    }

    public void AcceptActivation(string? value)
    {
        if (_disposed || _completed || IsRecovery ||
            !new ConnectionLinkActivation(new ConnectionLinkParser()).TryParse(value, out var parsed) || parsed is null) return;
        var link = value!.Trim();
        if (IsProtection || _connectionStepFinished || NetworkImported)
        {
            _deferredActivation = link;
            return;
        }
        _connectionActivation = link;
        if (ShowNetworkRecovery)
        {
            // A recovery link is a source for the preview, never a second join request.
            ConsumedActivationLink = link;
            if (!HasNetworkPreview && !IsBusy)
            {
                NetworkCode = string.Empty;
                ShowNetworkCode = false;
                NetworkAddress = parsed.ServerAddress.ToString();
                Error = null;
            }
            return;
        }
        if (IsWelcome) NetworkAddress = parsed.ServerAddress.ToString();
        ConnectionLink = link;
    }

    partial void OnPasswordChanged(string value) => ClearPasswordValidation();
    partial void OnConfirmationChanged(string value)
    {
        if (!IsBusy && Error?.ResourceKey == "ProfilePasswordMismatch") Error = null;
    }

    private void ClearPasswordValidation()
    {
        if (!IsBusy && Error?.ResourceKey is ("ProfilePasswordIncorrect" or "ProfilePasswordMismatch" or
                "ProfilePasswordTooShort" or "OnboardingImportPassword"))
            Error = null;
    }

    partial void OnServerPasswordChanged(string value)
    {
        if (!IsBusy && Error?.ResourceKey is ("ConnectionError_InvalidServerPassword" or "ServerState_PasswordRequired"))
            Error = null;
    }

    partial void OnConnectionLinkChanged(string value)
    {
        if (!_trackConnectionEdits) return;
        _connectionEdited = true;
        _connectionRequest?.Cancel();
        ConnectionPreview = null;
        IsWaitingForServerSetup = false;
        ShowServerPassword = false;
        ServerPassword = string.Empty;
        Error = null;
        _state.ConnectionLink = value;
        try
        {
            _state.Save();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingSaveConnectionLink");
            Error = TextValue.Resource("OnboardingStorageError");
        }
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task NextAsync()
    {
        return RunAsync(async () =>
        {
            if (IsImport)
            {
                if (!IsRecovery) await RestoreProfileAsync();
                return;
            }

            if (IsWelcome)
            {
                if (!ShowWelcomeActions) return;
                Move(ProfileStep);
                return;
            }

            if (IsProfileSetup)
            {
                if (await ProfileEditor.SaveDraftAsync(token: _lifetime.Token)) Move(ConnectionStep);
                return;
            }

            if (IsProtection)
            {
                await FinishSetupAsync(protect: ShowProtectionFields);
                return;
            }

            if (IsConnection)
            {
                if (_connectionStepFinished)
                {
                    await AdvanceAfterConnectionAsync();
                    return;
                }

                var activation = new ConnectionLinkActivation(new ConnectionLinkParser());
                if (!activation.TryParse(ConnectionLink, out var link) &&
                    ClientApplicationAddressPolicy.TryParseOrigin(ConnectionLink, out var address))
                    link = new ConnectionLink(address, null);
                if (link is null)
                {
                    Error = TextValue.Resource(string.IsNullOrWhiteSpace(ConnectionLink)
                        ? "OnboardingLinkRequired"
                        : "UiInvalidServerAddress");
                    return;
                }

                var attemptedLink = ConnectionLink;
                IsWaitingForServerSetup = false;
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _connectionRequest = cancellation;
                IsConnecting = true;
                try
                {
                    await EnsureProfileOpenAsync(null, cancellation.Token);
                    if (_readServer is not null && _connectVerified is not null)
                    {
                        var current = await _readServer(link.ServerAddress, cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (attemptedLink != ConnectionLink || !await ReviewParticipationAsync(current, cancellation.Token))
                            return;
                        ConnectedContext = await _connectVerified(link, ShowServerPassword ? ServerPassword : null,
                            _profile.DisplayName, current, cancellation.Token);
                    }
                    else
                        ConnectedContext = await _connect(link, ShowServerPassword ? ServerPassword : null,
                            _profile.DisplayName, cancellation.Token);
                    // Closing can precede propagation of CancelAsync to the linked request.
                    if (_disposed)
                    {
                        await RetireConnectionAsync();
                        return;
                    }
                    cancellation.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    await RetireConnectionAsync();
                    if (!_disposed && ConnectionLink == attemptedLink) Error = TextValue.Resource("ConnectionCancelled");
                    return;
                }
                catch (AppApiException error) when (error.ServerCode is ApiErrorCodes.ServerPasswordRequired
                                                        or ApiErrorCodes.InvalidServerPassword)
                {
                    if (ConnectionLink != attemptedLink) return;

                    ShowServerPassword = true;
                    Error = TextValue.Resource(error.ServerCode == ApiErrorCodes.InvalidServerPassword
                        ? "ConnectionError_InvalidServerPassword"
                        : "ServerState_PasswordRequired");

                    return;
                }
                catch (AppApiException error) when (error.ServerCode == "ServerSetupRequired")
                {
                    if (ConnectionLink != attemptedLink) return;
                    ShowServerPassword = false;
                    IsWaitingForServerSetup = true;
                    return;
                }
                finally
                {
                    _connectionRequest = null;
                    IsConnecting = false;
                    ServerPassword = string.Empty;
                }

                await AdvanceAfterConnectionAsync();
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task BackAsync()
    {
        return RunAsync(async () =>
        {
            if (!CanGoBack) return;
            if (IsImport && IsRecovery)
            {
                ReturnToUnlockRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            if (IsImport)
            {
                Password = Confirmation = string.Empty;
                RevealPassword = IsArchivePasswordRequired = false;
                ArchivePath = string.Empty;
                IsImport = false;
                return;
            }

            if (IsProfileSetup)
            {
                if (ProfileEditor.IsBusy) return;
                Move(WelcomeStep);
                _pendingProfile = null;
                ProfileEditor.Error = null;
                return;
            }

            var fromExistingProfile = _linkedConnections.IsFinished || InstallationImportMarker.Exists;
            Move(IsProtection ? ConnectionStep : fromExistingProfile ? WelcomeStep : ProfileStep);
            _connectionStepFinished = false;
            ConsumedActivationLink = null;
            if (_deferredActivation is { } link)
            {
                _deferredActivation = null;
                AcceptActivation(link);
            }
            await RetireConnectionAsync();
        });
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task SkipAsync()
    {
        return RunAsync(async () =>
        {
            if (!CanSkip) return;
            if (IsConnection)
            {
                await RetireConnectionAsync();
                await AdvanceAfterConnectionAsync();
                return;
            }

            if (IsProtection) await FinishSetupAsync(protect: false);
        });
    }

    private async Task EnsureProfileOpenAsync(string? password, CancellationToken token)
    {
        if (!CredentialsReady || _store.IsLocalProtectionPending)
        {
            if (!_profileVaultUnlocked)
            {
                await _store.CreateAsync(password, token);
                _profileVaultUnlocked = true;
            }

            await DesktopProfileFiles.OpenAsync(_store, token);
            CredentialsReady = true;
            OnPropertyChanged(nameof(CredentialsReady));
            OnPropertyChanged(nameof(CanImportNewProfile));
        }

        if (_pendingProfile is { } profile)
        {
            await _profile.SaveDecorationAsync(null, profile, token);
            SaveStep(Step);
            _pendingProfile = null;
        }
    }

    private Task AdvanceAfterConnectionAsync()
    {
        _connectionStepFinished = true;
        ConsumedActivationLink = _connectionActivation;
        if (HasProfilePassword || ConnectedContext?.SetupRequired == true) return FinishSetupAsync(protect: false);
        Move(ProtectionStep);
        return Task.CompletedTask;
    }

    private async Task FinishSetupAsync(bool protect)
    {
        if (protect && !HasProfilePassword)
        {
            if (Password.Length < PasswordCredentialStore.MinimumPasswordLength || string.IsNullOrWhiteSpace(Password))
            {
                Error = TextValue.Resource("ProfilePasswordTooShort");
                return;
            }
            if (Password != Confirmation)
            {
                Error = TextValue.Resource("ProfilePasswordMismatch");
                return;
            }

            if (_profileVaultUnlocked)
            {
                if (!await DesktopProfileFiles.SetPasswordAsync(_store, null, Password, _lifetime.Token))
                {
                    Error = TextValue.Resource("OnboardingStorageError");
                    return;
                }
            }
            else
            {
                await EnsureProfileOpenAsync(Password, _lifetime.Token);
            }
        }

        await EnsureProfileOpenAsync(null, _lifetime.Token);
        Password = Confirmation = string.Empty;
        RevealPassword = ShowProtectionFields = false;
        OnPropertyChanged(nameof(HasProfilePassword));
        OnPropertyChanged(nameof(CanChooseProtection));
        await CompleteAsync();
    }

    private async Task RetireConnectionAsync()
    {
        if (ConnectedContext is not { } abandoned) return;
        ConnectedContext = null;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _disconnect(abandoned, cleanup.Token);
        }
        catch (Exception error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingAbandonedConnectionCleanup");
        }
    }

    private void Move(int step)
    {
        // Until the vault opens the draft stays in memory. Resume at the editor if setup is interrupted.
        SaveStep(_pendingProfile is not null && step is ConnectionStep or ProtectionStep ? ProfileStep : step);
        Password = Confirmation = ServerPassword = string.Empty;
        RevealPassword = ShowProtectionFields = false;
        Step = step;
    }

    private void SaveStep(int step)
    {
        var previous = _state.Step;
        _state.Step = step;
        try
        {
            _state.Save();
        }
        catch
        {
            _state.Step = previous;
            throw;
        }
    }

    private async Task CompleteAsync()
    {
        ClientInstallation? installation = null;
        if (!_state.Completed && !IsImport && !WasImported && !_linkedConnections.IsFinished && !IsRecovery &&
            !InstallationImportMarker.Exists)
        {
            (int Pixels, double Scale)? display = null;
            try { display = _readDisplay?.Invoke(); }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
            {
                Log.Logger.WriteSafeFailure(error, "ReadInstallationDisplay");
            }
            var connected = ConnectedContext is not null;
            var input = connected ? ConnectionInputKind(ConnectionLink) : "not-applicable";
            installation = ClientInstallationStatistics.Create(_setupTimer?.Elapsed,
                LocalizationService.Current.Language, connected ? "connected" : "skipped", input,
                display?.Pixels, display?.Scale);
        }
        await ClientInstallationStatistics.CompleteAsync(_state, installation);
        _completed = true;
        if (!_disposed) Completed?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task ImportProfileAsync()
    {
        return RunAsync(async () =>
        {
            if (_profileVaultUnlocked || (!IsRecovery && !CanImportNewProfile))
            {
                Error = TextValue.Resource("OnboardingProfileExists");
                return;
            }

            NetworkCode = string.Empty;
            ShowNetworkCode = false;
            var path = _pickProfileArchive is null ? null : await _pickProfileArchive(_lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            if (path is null) return;
            ArchivePath = path;
            Password = Confirmation = string.Empty;
            RevealPassword = IsArchivePasswordRequired = false;
            if (!IsRecovery) await RestoreProfileAsync();
        });
    }

    private async Task RestoreProfileAsync()
    {
        if (!RecoveryArchiveSelected) return;
        if (!_profileVaultUnlocked && IsArchivePasswordRequired && string.IsNullOrEmpty(Password))
        {
            Error = TextValue.Resource("OnboardingImportPassword");
            return;
        }

        try
        {
            if (!_profileVaultUnlocked)
            {
                var profilePassword = IsArchivePasswordRequired ? Password : null;
                var imported = IsRecovery
                    ? await DesktopProfileImporter.ReplaceAsync(ArchivePath, profilePassword, _deviceUnlock,
                        _store, _lifetime.Token)
                    : await DesktopProfileImporter.ImportAsync(ArchivePath, profilePassword, _deviceUnlock,
                        _store.UnlockRestoredAsync, _lifetime.Token);
                if (!imported)
                {
                    IsArchivePasswordRequired = true;
                    IsImport = true;
                    return;
                }

                _profileVaultUnlocked = true;
                IsImport = true;
                IsArchivePasswordRequired = false;
                OnPropertyChanged(nameof(CanGoBack));
            }

            await EnsureProfileOpenAsync(null, _lifetime.Token);
            if (!WasImported)
            {
                WasImported = true;
                ProfileRestored?.Invoke(this, EventArgs.Empty);
            }
            await CompleteAsync();
        }
        catch (CryptographicException error)
        {
            if (!IsArchivePasswordRequired)
            {
                Log.Logger.WriteSafeFailure(error, "OnboardingImportDeviceUnlock");
                IsArchivePasswordRequired = true;
                IsImport = true;
                Error = null;
            }
            else
            {
                Error = TextValue.Resource("ProfilePasswordIncorrect");
            }
        }
        catch (InvalidDataException error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingImportArchive", Serilog.Events.LogEventLevel.Error);
            Error = TextValue.Resource("OnboardingImportInvalid");
        }
        catch (IOException error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingImportStorage", Serilog.Events.LogEventLevel.Error);
            Error = TextValue.Resource("OnboardingImportFailed");
        }
        catch (UnauthorizedAccessException error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingImportStorage", Serilog.Events.LogEventLevel.Error);
            Error = TextValue.Resource("OnboardingImportFailed");
        }
        finally
        {
            Password = Confirmation = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOperate))]
    private Task PasteLinkAsync()
    {
        return RunAsync(async () =>
        {
            var text = _readClipboardText is null ? null : await _readClipboardText();
            _lifetime.Token.ThrowIfCancellationRequested();
            if (text is not null) ConnectionLink = text.Trim();
        });
    }

    private Task RunAsync(Func<Task> action, string errorKey = "OnboardingStorageError",
        [CallerMemberName] string? stage = null) =>
        CanOperate() ? _workflow.RunAsync(action, errorKey, stage) : Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _networkPlan?.Dispose();
        NetworkCode = string.Empty;
        await _lifetime.CancelAsync();
        await _workflow.Idle;
        ProfileEditor.Dispose();
        Password = Confirmation = ServerPassword = string.Empty;
        _lifetime.Dispose();
    }
}
