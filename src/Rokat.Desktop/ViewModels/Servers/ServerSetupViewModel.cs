using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Controls.Brand;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;
using SkiaSharp;

namespace Rokat.Desktop.ViewModels.Servers;

public enum ServerSetupStep
{
    Appearance,
    Channels,
    Access
}

/// <summary>Edits and saves the creator's resumable server setup draft.</summary>
public sealed partial class ServerSetupViewModel : ObservableObject, IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<ServerSetupDraftDto>> _load;
    private readonly Func<SaveServerSetupDraftRequest, CancellationToken, Task<ServerSetupDraftDto>> _save;
    private readonly Func<long, CancellationToken, Task> _complete;
    private readonly Func<string, string, long, CancellationToken, Task<ServerSetupDraftDto>> _upload;
    private readonly Func<string, long, CancellationToken, Task<ServerSetupDraftDto>> _remove;
    private readonly Func<string, CancellationToken, Task<Stream?>> _loadImage;
    private readonly Func<string, CancellationToken, Task<ProfileCropDto>>? _loadCrop;
    private readonly Func<string, ProfileCropDto, long, CancellationToken, Task<ServerSetupDraftDto>>? _saveCrop;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _saveDelay;
    private Func<string, CancellationToken, Task<string?>>? _pickImage;
    private Func<ProfileAvatarContent, ProfileCropDto, bool, CancellationToken, Task<ProfileCropDto?>>? _cropEditor;
    private long _revision;
    private bool _initializing;
    private bool _applyingDraft;
    private bool _draftDirty;
    private long _changeVersion;
    private long _passwordEditVersion;
    private long _savedPasswordEditVersion;
    private string _draftSection = "appearance";
    private ServerSetupStep _currentStep;
    private string? _invalidField;
    private bool _keepErrorAfterDraftSave;

    public ServerSetupViewModel(
        Func<CancellationToken, Task<ServerSetupDraftDto>> load,
        Func<SaveServerSetupDraftRequest, CancellationToken, Task<ServerSetupDraftDto>> save,
        Func<long, CancellationToken, Task> complete,
        Func<string, string, long, CancellationToken, Task<ServerSetupDraftDto>> upload,
        Func<string, long, CancellationToken, Task<ServerSetupDraftDto>> remove,
        Func<string, CancellationToken, Task<Stream?>> loadImage,
        Func<string, CancellationToken, Task<ProfileCropDto>>? loadCrop = null,
        Func<string, ProfileCropDto, long, CancellationToken, Task<ServerSetupDraftDto>>? saveCrop = null)
    {
        _load = load;
        _save = save;
        _complete = complete;
        _upload = upload;
        _remove = remove;
        _loadImage = loadImage;
        _loadCrop = loadCrop;
        _saveCrop = saveCrop;
        _lifetimeToken = _lifetime.Token;
        Channels.CollectionChanged += (_, _) =>
        {
            ScheduleSave();
            RemoveChannelCommand.NotifyCanExecuteChanged();
        };
    }

    public ObservableCollection<ServerSetupChannelViewModel> Channels { get; } = [];

    internal event Action<string>? ValidationFocusRequested;

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;
    [ObservableProperty]
    public partial bool AfkEnabled { get; set; } = true;
    [ObservableProperty]
    public partial bool CreateAdministratorRole { get; set; } = true;
    [ObservableProperty]
    public partial bool CreateModeratorRole { get; set; } = true;
    [ObservableProperty]
    public partial bool RequirePassword { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetworkEnabled))]
    [NotifyPropertyChangedFor(nameof(ShowProtectedProfileHelp))]
    private partial NetworkOptionsDto NetworkOptions { get; set; } = new();

    public bool NetworkEnabled
    {
        get => NetworkOptions.Enabled;
        set => NetworkOptions = NetworkOptions with { Enabled = value };
    }

    public bool ShowProtectedProfileHelp => NetworkEnabled && RequirePassword && NetworkOptions.Profiles;

    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;
    [ObservableProperty]
    private partial bool PasswordSet { get; set; }
    [ObservableProperty]
    public partial bool IsBusy { get; set; }
    [ObservableProperty]
    public partial bool IsConflict { get; set; }
    [ObservableProperty]
    private partial bool IsSaveFailed { get; set; }
    [ObservableProperty]
    public partial string? IconPath { get; set; }
    [ObservableProperty]
    public partial string? BannerPath { get; set; }
    [ObservableProperty]
    public partial ProfileAvatarContent? IconContent { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArtwork))]
    public partial ProfileAvatarContent? BannerContent { get; set; }
    [ObservableProperty]
    public partial ProfileCropDto IconCrop { get; set; } = new();
    [ObservableProperty]
    public partial ProfileCropDto BannerCrop { get; set; } = new();
    [ObservableProperty]
    public partial bool ShowIconAsPublishedCrop { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArtwork))]
    public partial bool ShowIconInPreview { get; set; }

    public bool IsLoaded { get; private set; }
    public bool IsEditingEnabled => IsLoaded && !IsBusy;
    public ServerSetupStep CurrentStep => _currentStep;
    public bool IsAppearanceStep => CurrentStep == ServerSetupStep.Appearance;
    public bool IsChannelsStep => CurrentStep == ServerSetupStep.Channels;
    public bool IsAccessStep => CurrentStep == ServerSetupStep.Access;
    public TextValue StepProgress => TextValue.Resource("ServerSetupStepProgress", (int)CurrentStep + 1, 3);
    public TextValue StepTitle => TextValue.Resource(CurrentStep switch
    {
        ServerSetupStep.Appearance => "ServerSetupIdentityStepTitle",
        ServerSetupStep.Channels => "ServerSetupChannelsAndRoles",
        _ => "ServerSetupAccess"
    });
    public TextValue StepDescription => TextValue.Resource(CurrentStep switch
    {
        ServerSetupStep.Appearance => "ServerSetupIdentityStepHint",
        ServerSetupStep.Channels => "ServerSetupStructureStepHint",
        _ => "ServerSetupAccessStepHint"
    });
    public StartupOrbitScene StepOrbitScene => CurrentStep switch
    {
        ServerSetupStep.Appearance => StartupOrbitScene.ServerIdentity,
        ServerSetupStep.Channels => StartupOrbitScene.ServerStructure,
        _ => StartupOrbitScene.ServerAccess
    };
    public bool HasServerName => !string.IsNullOrWhiteSpace(Name);
    private bool IsServerNameValid => HasServerName && Name.Trim().Length <= ServerAppearanceLimits.NameLength;
    public bool CanRetryLoad => !IsBusy;
    public bool HasSavedPassword => PasswordSet && RequirePassword;
    public bool IsNoPassword => !RequirePassword;
    public bool HasArtwork => ShowIconInPreview || BannerContent is not null;
    public bool CanRetrySave => IsLoaded && _draftDirty && IsSaveFailed && !IsBusy && !IsConflict;
    public bool CanCropIcon => CanEdit() && IconContent is not null && _loadCrop is not null &&
                               _saveCrop is not null && _cropEditor is not null;
    public bool CanCropBanner => CanEdit() && BannerContent is not null && _loadCrop is not null &&
                                 _saveCrop is not null && _cropEditor is not null;

    public string? Error { get; private set; }
    [ObservableProperty] public partial object? StepErrorEvent { get; private set; }
    public string? NameError => _invalidField == "name" ? Error : null;
    public string? PasswordError => _invalidField is "password.required" or "password.length" ? Error : null;
    public string? ChannelError => _invalidField is "channels" or "channels.name" ? Error : null;
    public string? AppearanceError => _invalidField is "iconcrop" or "bannercrop" ? Error : null;
    public string? StepError => _invalidField is null || ServerSetupValidation.StepForField(_invalidField) != CurrentStep ? Error : null;

    private bool HasRequiredChannels => Channels.Any(channel => channel.IsText) &&
                                        Channels.Any(channel => channel.Kind == ServerSetupChannelKinds.Voice);
    private bool HasBlankChannelName => Channels.Any(channel => string.IsNullOrWhiteSpace(channel.Name));

    public void SetImagePicker(Func<string, CancellationToken, Task<string?>>? picker)
    {
        _pickImage = picker;
        ChooseIconCommand.NotifyCanExecuteChanged();
        ChooseBannerCommand.NotifyCanExecuteChanged();
    }

    public void SetCropEditor(
        Func<ProfileAvatarContent, ProfileCropDto, bool, CancellationToken, Task<ProfileCropDto?>>? editor)
    {
        _cropEditor = editor;
        ChooseIconCommand.NotifyCanExecuteChanged();
        ChooseBannerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCropIcon));
        OnPropertyChanged(nameof(CanCropBanner));
        EditIconCropCommand.NotifyCanExecuteChanged();
        EditBannerCropCommand.NotifyCanExecuteChanged();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        IsBusy = true;
        SetError(null);
        IsConflict = false;
        IsSaveFailed = false;
        _initializing = true;
        using var linkedLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cancellationToken);
        var operationToken = linkedLifetime.Token;
        try
        {
            var draft = await _load(operationToken);
            ApplyDraft(draft, restoreStep: true);
            IsLoaded = true;
            OnPropertyChanged(nameof(IsLoaded));
            OnPropertyChanged(nameof(IsEditingEnabled));
            OnPropertyChanged(nameof(CanRetrySave));
            await LoadPreviewsAsync(operationToken);
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetFailure(exception);
        }
        finally
        {
            _initializing = false;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryLoad))]
    private async Task RetryLoadAsync() => await InitializeAsync(_lifetimeToken);

    [RelayCommand(CanExecute = nameof(CanRetryLoad))]
    private async Task ReloadLatestAsync()
    {
        if (IsBusy) return;
        CancelScheduledSave();
        await InitializeAsync(_lifetimeToken);
    }

    [RelayCommand(CanExecute = nameof(CanRetrySave))]
    private async Task RetrySaveAsync()
    {
        IsBusy = true;
        CancelScheduledSave();
        try
        {
            await SaveNowAsync(_lifetimeToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception);
            IsSaveFailed = exception is not AppApiException { FieldPath: not null };
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Flushes a pending autosave on shutdown when a draft was loaded successfully.</summary>
    public async Task FlushPendingAsync(CancellationToken cancellationToken)
    {
        if (!IsLoaded || !_draftDirty) return;
        CancelScheduledSave();
        try
        {
            await SaveNowAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetFailure(exception);
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Name):
                OnPropertyChanged(nameof(HasServerName));
                if (NameError is not null && IsServerNameValid) SetError(null);
                ScheduleSave();
                break;
            case nameof(AfkEnabled) or nameof(CreateAdministratorRole) or nameof(CreateModeratorRole):
            case nameof(NetworkOptions):
                ScheduleSave();
                break;
            case nameof(IsBusy):
                OnIsBusyChanged();
                break;
            case nameof(IconContent):
                OnPropertyChanged(nameof(CanCropIcon));
                EditIconCropCommand.NotifyCanExecuteChanged();
                break;
            case nameof(BannerContent):
                OnPropertyChanged(nameof(CanCropBanner));
                EditBannerCropCommand.NotifyCanExecuteChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }

    partial void OnRequirePasswordChanged(bool value)
    {
        OnPropertyChanged(nameof(HasSavedPassword));
        OnPropertyChanged(nameof(IsNoPassword));
        OnPropertyChanged(nameof(ShowProtectedProfileHelp));
        if (!value)
        {
            if (PasswordError is not null) SetError(null);
            Password = string.Empty;
            _savedPasswordEditVersion = _passwordEditVersion;
        }

        ScheduleSave();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void SelectNoPassword() => RequirePassword = false;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void SelectPassword() => RequirePassword = true;

    private void OnIsBusyChanged()
    {
        OnPropertyChanged(nameof(IsEditingEnabled));
        OnPropertyChanged(nameof(CanRetrySave));
        OnPropertyChanged(nameof(CanCropIcon));
        OnPropertyChanged(nameof(CanCropBanner));
        OnPropertyChanged(nameof(CanRetryLoad));
        RetryLoadCommand.NotifyCanExecuteChanged();
        ReloadLatestCommand.NotifyCanExecuteChanged();
        CompleteCommand.NotifyCanExecuteChanged();
        NextStepCommand.NotifyCanExecuteChanged();
        PreviousStepCommand.NotifyCanExecuteChanged();
        RetrySaveCommand.NotifyCanExecuteChanged();
        AddTextChannelCommand.NotifyCanExecuteChanged();
        AddVoiceChannelCommand.NotifyCanExecuteChanged();
        RemoveChannelCommand.NotifyCanExecuteChanged();
        ChooseIconCommand.NotifyCanExecuteChanged();
        ChooseBannerCommand.NotifyCanExecuteChanged();
        RemoveIconCommand.NotifyCanExecuteChanged();
        RemoveBannerCommand.NotifyCanExecuteChanged();
        EditIconCropCommand.NotifyCanExecuteChanged();
        EditBannerCropCommand.NotifyCanExecuteChanged();
        SelectNoPasswordCommand.NotifyCanExecuteChanged();
        SelectPasswordCommand.NotifyCanExecuteChanged();
    }

    partial void OnPasswordChanged(string value)
    {
        if (_applyingDraft) return;
        if (PasswordError is not null && IsValidPassword(value))
            SetError(null);
        _passwordEditVersion++;
        if (!string.IsNullOrEmpty(value)) ScheduleSave();
    }

    partial void OnIsSaveFailedChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(CanRetrySave));
        RetrySaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsConflictChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(CanRetrySave));
        RetrySaveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddTextChannel() =>
        AddChannel(Strings.Get("ServerSetupTextChannelDefault"), ServerSetupChannelKinds.Text);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddVoiceChannel() =>
        AddChannel(Strings.Get("ServerSetupVoiceChannelDefault"), ServerSetupChannelKinds.Voice);

    [RelayCommand(CanExecute = nameof(CanRemoveChannel))]
    private void RemoveChannel(ServerSetupChannelViewModel? channel)
    {
        if (channel is null || !Channels.Contains(channel)) return;
        var typeCount = Channels.Count(item => item.Kind == channel.Kind);
        if (typeCount <= 1) return;
        Channels.Remove(channel);
        ScheduleSave();
    }

    [RelayCommand(CanExecute = nameof(CanChooseImage))]
    private async Task ChooseIconAsync() => await ChooseImageAsync("icon");

    [RelayCommand(CanExecute = nameof(CanChooseImage))]
    private async Task ChooseBannerAsync() => await ChooseImageAsync("banner");

    [RelayCommand(CanExecute = nameof(CanCropIcon))]
    private async Task EditIconCropAsync() => await EditImageCropAsync("icon");

    [RelayCommand(CanExecute = nameof(CanCropBanner))]
    private async Task EditBannerCropAsync() => await EditImageCropAsync("banner");

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task RemoveIconAsync() => await RemoveImageAsync("icon");

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task RemoveBannerAsync() => await RemoveImageAsync("banner");

    private bool CanGoNext() => IsEditingEnabled && !IsAccessStep;
    private bool CanGoBack() => IsEditingEnabled && !IsAppearanceStep;
    private bool CanComplete() => IsEditingEnabled && IsAccessStep;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void NextStep()
    {
        var error = !IsAppearanceStep ? GetChannelValidationError() : IsServerNameValid ? null : "name";
        if (error is not null)
        {
            SetValidationError(error, duringCompletion: true);
            return;
        }

        SetStep(IsAppearanceStep ? ServerSetupStep.Channels : ServerSetupStep.Access, persist: true);
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void PreviousStep() => SetStep(IsAccessStep ? ServerSetupStep.Channels : ServerSetupStep.Appearance,
        persist: true);

    private void SetStep(ServerSetupStep step, bool persist = false)
    {
        if (!SetProperty(ref _currentStep, step, nameof(CurrentStep))) return;
        OnPropertyChanged(nameof(IsAppearanceStep));
        OnPropertyChanged(nameof(IsChannelsStep));
        OnPropertyChanged(nameof(IsAccessStep));
        OnPropertyChanged(nameof(StepProgress));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(StepDescription));
        OnPropertyChanged(nameof(StepOrbitScene));
        OnPropertyChanged(nameof(StepError));
        NextStepCommand.NotifyCanExecuteChanged();
        PreviousStepCommand.NotifyCanExecuteChanged();
        CompleteCommand.NotifyCanExecuteChanged();
        if (!persist) return;
        _draftSection = step switch
        {
            ServerSetupStep.Appearance => "appearance",
            ServerSetupStep.Channels => "channels",
            _ => "access"
        };
        ScheduleSave();
    }

    private string? GetChannelValidationError()
    {
        if (!HasRequiredChannels) return "channels";
        return HasBlankChannelName ? "channels.name" : null;
    }

    [RelayCommand(CanExecute = nameof(CanComplete))]
    private async Task CompleteAsync()
    {
        if (!CanComplete()) return;

        if (!IsServerNameValid)
        {
            SetValidationError("name", duringCompletion: true);
            return;
        }

        if (GetChannelValidationError() is { } channelError)
        {
            SetValidationError(channelError, duringCompletion: true);
            return;
        }

        if (RequirePassword && !PasswordSet && string.IsNullOrWhiteSpace(Password))
        {
            SetValidationError("password.required", duringCompletion: true);
            return;
        }

        if (RequirePassword && Password.Length > 0 && !IsValidPassword(Password))
        {
            SetValidationError("password.length", duringCompletion: true);
            return;
        }

        IsBusy = true;
        SetError(null);
        try
        {
            CancelScheduledSave();
            await SaveNowAsync(_lifetimeToken);
            await _complete(_revision, _lifetimeToken);
            Password = string.Empty;
            _savedPasswordEditVersion = _passwordEditVersion;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception, duringCompletion: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddChannel(string name, string kind)
    {
        if (!IsLoaded || IsBusy) return;
        Channels.Add(new ServerSetupChannelViewModel(name, kind, ScheduleSave));
    }

    private bool CanEdit() => IsLoaded && !IsBusy;

    private bool CanChooseImage() => CanEdit() && _pickImage is not null && _cropEditor is not null && _saveCrop is not null;

    private static bool IsValidPassword(string value) =>
        value.Length is >= 8 and <= 256 && !string.IsNullOrWhiteSpace(value);

    private async Task EditImageCropAsync(string kind)
    {
        if (_cropEditor is not { } editor || _loadCrop is null ||
            _saveCrop is null) return;
        var source = kind == "icon" ? IconContent : BannerContent;
        var crop = kind == "icon" ? IconCrop : BannerCrop;
        if (source is null) return;

        IsBusy = true;
        CancelScheduledSave();
        try
        {
            await SaveNowAsync(_lifetimeToken);
            var editedCrop = await editor(source, crop, kind == "icon", _lifetimeToken);
            if (editedCrop is null) return;
            var draft = await _saveCrop(kind, editedCrop, _revision, _lifetimeToken);
            ApplySavedCrop(draft, kind, editedCrop);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRemoveChannel(ServerSetupChannelViewModel? channel) => CanEdit() && channel is not null &&
                                                                           Channels.Count(item =>
                                                                               item.Kind == channel.Kind) > 1;

    private async Task ChooseImageAsync(string kind)
    {
        if (!CanEdit() || _pickImage is not { } picker || _cropEditor is not { } editor ||
            _saveCrop is null) return;
        IsBusy = true;
        var uploadedForCrop = false;
        try
        {
            var path = await picker(kind, _lifetimeToken);
            if (string.IsNullOrWhiteSpace(path)) return;

            // Hold the original open for reading so the upload uses the same bytes as the crop editor.
            await using var file = File.OpenRead(path);
            var isIcon = kind == "icon";
            if (isIcon && file.Length > AvatarConstants.MaximumUploadBytes)
                throw new InvalidDataException("Server setup icon exceeds the upload limit.");
            var source = isIcon
                ? await ServerBannerImageProcessor.ReadAsync(file, _lifetimeToken)
                : await ServerCoverImageProcessor.ReadAsync(file, _lifetimeToken);
            var initialCrop = new ProfileCropDto();
            var crop = await editor(source, initialCrop, isIcon, _lifetimeToken);
            if (crop is null) return;

            CancelScheduledSave();
            await SaveNowAsync(_lifetimeToken);
            var draft = await _upload(kind, path, _revision, _lifetimeToken);
            ApplyDraft(draft);
            // Upload resets the stored frame. Keep the preview in that state if saving the new frame fails.
            if (isIcon)
            {
                ShowIconAsPublishedCrop = true;
                IconCrop = initialCrop;
                IconContent = source;
                ShowIconInPreview = true;
            }
            else
            {
                BannerCrop = initialCrop;
                BannerContent = source;
            }

            uploadedForCrop = true;
            try
            {
                draft = await _saveCrop(kind, crop, draft.Revision, _lifetimeToken);
            }
            catch (AppApiException exception) when (exception.Code is AppApiError.Timeout or AppApiError.Unreachable
                                                       or AppApiError.InvalidResponse)
            {
                // Retry against the same revision so a committed write goes through the normal conflict recovery.
                draft = await _saveCrop(kind, crop, draft.Revision, _lifetimeToken);
            }
            ApplySavedCrop(draft, kind, crop);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetError(Strings.Get(uploadedForCrop ? "ServerSetupCropSaveFailed" : "ServerSetupImageFailed"), kind + "crop");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception);
            if (uploadedForCrop && !IsConflict && AppearanceError is null)
                SetError(Strings.Get("ServerSetupCropSaveFailed"), kind + "crop");
            IsSaveFailed = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplySavedCrop(ServerSetupDraftDto draft, string kind, ProfileCropDto crop)
    {
        _revision = draft.Revision;
        IconPath = draft.IconPath;
        BannerPath = draft.BannerPath;
        if (kind == "icon") IconCrop = crop;
        else BannerCrop = crop;
        ClearImageError(kind);
        IsConflict = false;
        IsSaveFailed = false;
    }

    private async Task RemoveImageAsync(string kind)
    {
        IsBusy = true;
        try
        {
            CancelScheduledSave();
            await SaveNowAsync(_lifetimeToken);
            var draft = await _remove(kind, _revision, _lifetimeToken);
            ApplyDraft(draft);
            await LoadPreviewsAsync(_lifetimeToken);
            ClearImageError(kind);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ScheduleSave()
    {
        if (_initializing || _applyingDraft || _lifetime.IsCancellationRequested) return;
        if ((_invalidField == "channels" && HasRequiredChannels) ||
            (_invalidField == "channels.name" && !HasBlankChannelName))
            SetError(null);
        _draftDirty = true;
        _changeVersion++;
        _saveDelay?.Cancel();
        _saveDelay?.Dispose();
        _saveDelay = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _ = SaveAfterDelayAsync(_saveDelay.Token);
    }

    private async Task SaveAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(450), cancellationToken);
            await SaveNowAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(exception);
            IsSaveFailed = exception is not AppApiException { FieldPath: not null } && !IsConflict;
        }
    }

    private async Task SaveNowAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (!_draftDirty) return;
            var changeVersion = _changeVersion;
            var passwordEditVersion = _passwordEditVersion;
            var submittedPassword = RequirePassword && passwordEditVersion != _savedPasswordEditVersion &&
                                    IsValidPassword(Password) ? Password : null;
            var request = new SaveServerSetupDraftRequest(_revision, Name, (ServerSetupChannelDto[])[.. Channels
                    .Select(channel => new ServerSetupChannelDto(channel.Name, channel.Kind))], AfkEnabled,
                CreateAdministratorRole, CreateModeratorRole, RequirePassword,
                submittedPassword, _draftSection, NetworkOptions);
            var draft = await _save(request, cancellationToken);
            _revision = draft.Revision;
            IconPath = draft.IconPath;
            BannerPath = draft.BannerPath;
            PasswordSet = draft.PasswordSet;
            if (RequirePassword && submittedPassword is not null)
                _savedPasswordEditVersion = passwordEditVersion;
            OnPropertyChanged(nameof(HasSavedPassword));
            if (changeVersion == _changeVersion)
            {
                _draftDirty = false;
                if (!_keepErrorAfterDraftSave) SetError(null);
                IsConflict = false;
                IsSaveFailed = false;
                OnPropertyChanged(nameof(CanRetrySave));
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private void ApplyDraft(ServerSetupDraftDto draft, bool restoreStep = false)
    {
        _applyingDraft = true;
        try
        {
            _revision = draft.Revision;
            Name = draft.Name;
            IconPath = draft.IconPath;
            BannerPath = draft.BannerPath;
            AfkEnabled = draft.AfkEnabled;
            CreateAdministratorRole = draft.CreateAdministratorRole;
            CreateModeratorRole = draft.CreateModeratorRole;
            RequirePassword = draft.RequirePassword;
            NetworkOptions = draft.Network ?? new NetworkOptionsDto();
            PasswordSet = draft.PasswordSet;
            _draftSection = draft.Section;
            if (restoreStep)
            {
                SetStep(draft.Section switch
                {
                    "channels" => ServerSetupStep.Channels,
                    "access" => ServerSetupStep.Access,
                    _ => ServerSetupStep.Appearance
                });
                Password = string.Empty;
                _savedPasswordEditVersion = _passwordEditVersion;
            }
            Channels.Clear();
            foreach (var channel in draft.Channels)
                Channels.Add(new ServerSetupChannelViewModel(channel.Name, channel.Kind, ScheduleSave));
            OnPropertyChanged(nameof(HasSavedPassword));
            OnPropertyChanged(nameof(IsNoPassword));
            _draftDirty = false;
            IsConflict = false;
            IsSaveFailed = false;
        }
        finally
        {
            _applyingDraft = false;
        }
    }

    private static string GetErrorText(Exception exception) => exception is AppApiException
    {
        PublicExplanation: { Length: > 0 } explanation
    }
        ? explanation
        : Strings.Get("ServerSetupSaveFailed");

    private void SetFailure(Exception exception, bool duringCompletion = false)
    {
        if (exception is AppApiException { FieldPath: { Length: > 0 } fieldPath })
        {
            IsConflict = false;
            IsSaveFailed = false;
            var field = fieldPath.ToLowerInvariant();
            if (field.StartsWith("name", StringComparison.Ordinal)) SetValidationError("name", duringCompletion);
            else if (field.StartsWith("channels", StringComparison.Ordinal))
                SetValidationError(field.Contains("name", StringComparison.Ordinal) ? "channels.name" : "channels",
                    duringCompletion);
            else if (field.StartsWith("password", StringComparison.Ordinal))
                SetValidationError(string.IsNullOrWhiteSpace(Password) && !PasswordSet
                    ? "password.required"
                    : "password.length", duringCompletion);
            else if (field is "iconcrop" or "bannercrop") SetValidationError(field, duringCompletion);
            else SetError(GetErrorText(exception));
            return;
        }

        IsConflict = exception is AppApiException
        {
            ServerCode: "ServerSetupDraftConflict" or "ServerSetupAlreadyCompleted"
        };
        IsSaveFailed = false;
        SetError(IsConflict ? Strings.Get("ServerSetupDraftConflict") : GetErrorText(exception));
    }

    private void SetValidationError(string field, bool duringCompletion = false)
    {
        var message = ServerSetupValidation.Message(field, HasServerName);
        SetError(message, field, keepAfterDraftSave: duringCompletion);
        if (!duringCompletion) return;
        SetStep(ServerSetupValidation.StepForField(field));
        ValidationFocusRequested?.Invoke(field);
    }

    private void SetError(string? error, string? field = null, bool keepAfterDraftSave = false)
    {
        _keepErrorAfterDraftSave = keepAfterDraftSave;
        StepErrorEvent = error is null ? null : new object();
        if (Error == error && _invalidField == field) return;
        Error = error;
        _invalidField = field;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(NameError));
        OnPropertyChanged(nameof(PasswordError));
        OnPropertyChanged(nameof(ChannelError));
        OnPropertyChanged(nameof(AppearanceError));
        OnPropertyChanged(nameof(StepError));
    }

    private void ClearImageError(string kind)
    {
        if (_invalidField is null || _invalidField == kind + "crop") SetError(null);
    }

    private void CancelScheduledSave()
    {
        _saveDelay?.Cancel();
        _saveDelay?.Dispose();
        _saveDelay = null;
    }

    private async Task LoadPreviewsAsync(CancellationToken cancellationToken)
    {
        var icon = await LoadImageContentAsync(IconPath, cancellationToken, inspectIcon: true);
        ShowIconAsPublishedCrop = icon.UsesSquareCrop;
        IconContent = icon.Content;
        ShowIconInPreview = icon.IsVisibleIcon;
        BannerContent = (await LoadImageContentAsync(BannerPath, cancellationToken)).Content;
        IconCrop = IconContent is not null && _loadCrop is not null
            ? await _loadCrop("icon", cancellationToken)
            : new ProfileCropDto();
        BannerCrop = BannerContent is not null && _loadCrop is not null
            ? await _loadCrop("banner", cancellationToken)
            : new ProfileCropDto();
    }

    private async Task<(ProfileAvatarContent? Content, bool UsesSquareCrop, bool IsVisibleIcon)> LoadImageContentAsync(
        string? path, CancellationToken cancellationToken, bool inspectIcon = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return default;
        await using var stream = await _loadImage(path, cancellationToken);
        if (stream is null) return default;
        // Keep the source bytes intact for cropping and playback, including animated icons.
        var bytes = await ImageContentReader.ReadAsync(stream, ServerAppearanceLimits.BannerUploadBytes,
            cancellationToken);
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid server image.");
        AvatarImageProcessor.Validate(codec);
        var contentType = ImageContentReader.ServerContentType(codec.EncodedFormat)
            ?? throw new InvalidDataException("Unsupported server image.");
        var usesSquareCrop = inspectIcon && (long)codec.Info.Width * codec.Info.Height <= 16_000_000;
        var isVisibleIcon = inspectIcon &&
                            (usesSquareCrop || ServerBannerImageProcessor.CanDecodeStoredPreview(codec, bytes.Length));
        return (new ProfileAvatarContent(contentType, bytes), usesSquareCrop, isVisibleIcon);
    }

    public ValueTask DisposeAsync()
    {
        CancelScheduledSave();
        _lifetime.Cancel();
        _lifetime.Dispose();
        Password = string.Empty;
        _savedPasswordEditVersion = _passwordEditVersion;
        ShowIconInPreview = false;
        ShowIconAsPublishedCrop = false;
        IconContent = null;
        BannerContent = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>One editable text or voice channel in the setup draft.</summary>
public sealed partial class ServerSetupChannelViewModel(string name, string kind, Action changed) : ObservableObject
{
    [ObservableProperty] public partial string Name { get; set; } = name;

    public string Kind { get; } = kind;
    public bool IsText => Kind == ServerSetupChannelKinds.Text;
    public string Icon => IsText ? "Hash" : "Volume2";

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Name)) changed();
        base.OnPropertyChanged(e);
    }
}
