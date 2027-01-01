using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Confirms member actions and reloads live role capabilities without requiring an owner login.</summary>
public sealed partial class MemberModerationViewModel(
    IMemberModerationApi api,
    ServerContextEntry entry,
    AdministrationClient? owner,
    Guid userId,
    string displayName,
    string action,
    ILogger logger) : ObservableObject, IAdministrationEditor
{
    private readonly CancellationTokenSource _lifetime = new();
    private ChannelPermission _permissions;
    private IReadOnlyList<MemberMoveChannelDto> _destinations = [];
    private readonly ModerationCommandAttempt _attempt = new();
    private Guid? _removeRequestId;
    private bool _disposed;
    private MemberTimeoutDto? _timeoutState;
    private MemberTimeoutRequest? _timeoutAttempt;
    private (decimal? Duration, string Reason, long Version, bool Remove)? _timeoutDraft;
    private DispatcherTimer? _timeoutTimer;
    internal UnsavedChangesPrompt UnsavedChanges { get; init; } = new();
    public TextValue? UnsavedSection => HasDraftChanges ? Title : null;
    public event EventHandler? CloseRequested;
    public string DisplayName { get; } = displayName;
    public bool IsKick => action == "kick";
    public bool IsRemove => action == "remove";
    public bool IsBan => action == "ban";
    public bool IsMute => action == "mute";
    public bool IsMove => action == "move";
    public bool IsTimeout => action == "timeout";
    public bool IsVoiceAction => IsMute || IsMove;
    public bool IsDangerousAction => IsKick || IsRemove || IsBan || IsTimeout;

    public TextValue Title => TextValue.Resource(action switch
    {
        "kick" => "PermissionKickMembers",
        "remove" => "MemberRemoveTitle",
        "ban" => "PermissionBanMembers",
        "mute" => "PermissionMuteMembers",
        "timeout" => "PermissionModerateMembers",
        _ => "PermissionMoveMembers"
    });

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInteract))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand), nameof(RefreshCommand), nameof(CloseCommand))]
    public partial bool Busy { get; private set; }

    public bool CanInteract => !Busy;
    [ObservableProperty] public partial TextValue Status { get; private set; } = string.Empty;

    [RelayCommand]
    private void DismissStatus() => Status = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial string Reason { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial bool PermanentBan { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial decimal? BanMinutes { get; set; } = 60;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial decimal? TimeoutSeconds { get; set; } = 600;

    public bool HasTimeoutDurationError => IsTimeout && (TimeoutSeconds is not >= 1 or > 2419200 ||
                                                         decimal.Truncate(TimeoutSeconds.Value) !=
                                                         TimeoutSeconds.Value);

    public bool HasTimeoutReasonError => IsTimeout && Reason.Length > 512;
    private DateTimeOffset? ServerNow => (api as IServerClock)?.GetServerUtcNow(entry.ServerAddress);
    public bool HasActiveTimeout => IsTimeout && _timeoutState?.ExpiresAt is { } expiresAt &&
                                    ServerNow is { } now && expiresAt > now;

    public bool CanLiftTimeout => !Busy && IsTimeout &&
                                  _permissions.HasFlag(ChannelPermission.ModerateMembers) &&
                                  ServerNow is { } now && _timeoutState?.ExpiresAt > now;

    public TextValue TimeoutSummary => ServerNow is not { } now
        ? TextValue.Resource("MemberTimeoutClockUnavailable")
        : _timeoutState?.ExpiresAt is { } until && until > now
            ? TextValue.Resource("MemberTimeoutActive", until.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture),
                _timeoutState.Reason ?? string.Empty)
            : TextValue.Resource("MemberTimeoutNotActive");

    [ObservableProperty] public partial IReadOnlyList<MemberVoiceTargetDto> VoiceRooms { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicrophoneActionText), nameof(Destinations))]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial MemberVoiceTargetDto? SelectedVoiceRoom { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    public partial MemberMoveChannelDto? Destination { get; set; }

    public IReadOnlyList<MemberMoveChannelDto> Destinations =>
        (MemberMoveChannelDto[])[.. _destinations.Where(channel => channel.ChannelId != SelectedVoiceRoom?.ChannelId)];

    public TextValue MicrophoneActionText => TextValue.Resource(SelectedVoiceRoom?.MicrophoneRestrictions.Count > 0
        ? "MemberAllowMicrophone"
        : "MemberMuteMicrophone");

    public TextValue ApplyText => IsTimeout
        ? TextValue.Resource(HasActiveTimeout ? "MemberTimeoutRemove" : "MemberTimeoutApply")
        : IsRemove ? TextValue.Resource("MemberRemoveAction")
        : IsMute ? MicrophoneActionText : Title;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TimeoutSeconds):
                OnPropertyChanged(nameof(HasTimeoutDurationError));
                break;
            case nameof(Reason):
                OnPropertyChanged(nameof(HasTimeoutReasonError));
                break;
            case nameof(SelectedVoiceRoom):
                Destination = Destinations.Count == 0 ? null : Destinations[0];
                OnPropertyChanged(nameof(ApplyText));
                break;
        }

        base.OnPropertyChanged(e);
    }

    public Task InitializeAsync()
    {
        return RunAsync(async () =>
        {
            var snapshot = await ExecuteAsync((address, token, ct) =>
                api.GetMemberModerationAsync(address, token, userId, owner is not null, ct));
            _permissions = snapshot.Permissions;
            _destinations = snapshot.Destinations;
            VoiceRooms = (MemberVoiceTargetDto[])[.. snapshot.VoiceRooms.Where(room => IsMute ? room.CanMute : room.CanMove)];
            SelectedVoiceRoom = VoiceRooms is [var firstRoom, ..] ? firstRoom : null;
            if (IsTimeout && api is IAutoModerationApi autoMod)
            {
                _timeoutState = await ExecuteAsync((address, token, ct) =>
                    autoMod.GetMemberTimeoutAsync(address, token, userId, ct));
                _timeoutTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
                    (_, _) => RefreshTimeoutPresentation());
                _timeoutTimer.Start();
            }

            OnPropertyChanged(nameof(TimeoutSummary));
            OnPropertyChanged(nameof(CanLiftTimeout));
            OnPropertyChanged(nameof(HasActiveTimeout));
            OnPropertyChanged(nameof(ApplyText));
            OnPropertyChanged(nameof(Destinations));
            ApplyCommand.NotifyCanExecuteChanged();
        });
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task RefreshAsync()
    {
        return InitializeAsync();
    }

    private bool CanApply()
    {
        return !Busy && (IsRemove
            ? _permissions.HasFlag(ChannelPermission.RemoveMembers)
            : IsTimeout
            ? _permissions.HasFlag(ChannelPermission.ModerateMembers) && _timeoutState is not null &&
              (HasActiveTimeout ||
               !HasTimeoutDurationError && !HasTimeoutReasonError && ServerNow.HasValue)
            : ModerationPolicy.CanRequest(action, _permissions, PermanentBan, BanMinutes,
                Reason, SelectedVoiceRoom?.CanMute == true, SelectedVoiceRoom?.CanMove == true,
                Destination is not null));
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    private Task ApplyAsync()
    {
        return RunAsync(async () =>
        {
            if (IsTimeout)
            {
                await SetTimeoutAsync(HasActiveTimeout);
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (IsRemove)
            {
                await ExecuteAsync(async (address, token, ct) =>
                {
                    await api.RemoveMemberAsync(address, token, userId,
                        new RemoveMemberRequest(_removeRequestId ??= Guid.NewGuid()), ct);
                    return true;
                });
                _removeRequestId = null;
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            var command = _attempt.Prepare(new ModerationDraft(action, PermanentBan, BanMinutes, Reason,
                SelectedVoiceRoom?.AdmissionId,
                SelectedVoiceRoom?.ChannelId, Destination?.ChannelId,
                SelectedVoiceRoom?.MicrophoneRestrictions.Count > 0), DateTimeOffset.UtcNow);
            var draft = command.Draft;

            await ExecuteAsync(async (address, token, ct) =>
            {
                switch (draft.Action)
                {
                    case "kick":
                        await api.KickMemberAsync(address, token, userId, new MemberKickRequest(command.RequestId),
                            owner is not null,
                            ct);
                        break;
                    case "ban":
                        await api.BanMemberAsync(address, token, userId,
                            new MemberBanRequest(command.RequestId, command.BanExpiresAt, draft.Reason),
                            owner is not null, ct);
                        break;
                    case "mute" when draft is { AdmissionId: { } admission, ChannelId: { } channel }:
                        await api.SetMemberMicrophoneAsync(address, token, userId, new MemberMicrophoneRequest(
                            command.RequestId, admission,
                            channel, !draft.MicrophoneRestricted), owner is not null, ct);
                        break;
                    case "move" when draft is
                    {
                        AdmissionId: { } moveAdmission, ChannelId: { } source,
                        DestinationChannelId: { } destination
                    }:
                        await api.MoveMemberAsync(address, token, userId, new MoveMemberVoiceRequest(command.RequestId,
                            moveAdmission,
                            source, destination), owner is not null, ct);
                        break;
                }

                return true;
            });
            _attempt.Confirm(command);
            CloseRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    private async Task SetTimeoutAsync(bool remove)
    {
        if (api is not IAutoModerationApi autoMod || _timeoutState is null ||
            !_permissions.HasFlag(ChannelPermission.ModerateMembers))
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
        var draft = (remove ? null : TimeoutSeconds, Reason.Trim(), _timeoutState.Version, remove);
        if (_timeoutDraft != draft || _timeoutAttempt is null)
        {
            _timeoutDraft = draft;
            _timeoutAttempt = new MemberTimeoutRequest(Guid.NewGuid(), _timeoutState.Version,
                remove
                    ? null
                    : (ServerNow ?? throw new InvalidOperationException("The server clock is unavailable."))
                    .AddSeconds((double)TimeoutSeconds!.Value),
                string.IsNullOrWhiteSpace(Reason) ? null : Reason.Trim());
        }

        try
        {
            _timeoutState = await ExecuteAsync((address, token, ct) => autoMod.SetMemberTimeoutAsync(address, token,
                userId, _timeoutAttempt, ct));
        }
        catch (AppApiException error) when (error.ServerCode == ApiErrorCodes.Conflict || error.StatusCode == 409)
        {
            _timeoutAttempt = null;
            _timeoutDraft = null;
            _timeoutState = await ExecuteAsync((address, token, ct) =>
                autoMod.GetMemberTimeoutAsync(address, token, userId, ct));
            RefreshTimeoutPresentation();
            throw;
        }

        _timeoutAttempt = null;
        _timeoutDraft = null;
        RefreshTimeoutPresentation();
    }

    private void RefreshTimeoutPresentation()
    {
        OnPropertyChanged(nameof(TimeoutSummary));
        OnPropertyChanged(nameof(CanLiftTimeout));
        OnPropertyChanged(nameof(HasActiveTimeout));
        OnPropertyChanged(nameof(ApplyText));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private Task<T> ExecuteAsync<T>(Func<Uri, string, CancellationToken, Task<T>> operation)
    {
        return owner is not null
            ? owner.ExecuteAsync((_, address, token, ct) => operation(address, token, ct), _lifetime.Token)
            : operation(entry.ServerAddress,
                entry.Context.SessionToken ?? throw new InvalidOperationException("The session is unavailable."),
                _lifetime.Token);
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_disposed || Busy || _lifetime.IsCancellationRequested) return;
        Busy = true;
        Status = string.Empty;
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "MemberModeration");
            Status = ModerationFeedback.ForException(exception, "MemberModerationFailed");
        }
        finally
        {
            Busy = false;
            OnPropertyChanged(nameof(CanLiftTimeout));
            if (_disposed) _lifetime.Dispose();
        }
    }

    internal bool HasDraftChanges =>
        (IsTimeout && (TimeoutSeconds != 600 || !string.IsNullOrWhiteSpace(Reason))) ||
        (IsBan && (!PermanentBan || BanMinutes != 60 || !string.IsNullOrWhiteSpace(Reason)));

    internal Func<bool> CaptureEditGuard()
    {
        var fields = (TimeoutSeconds, PermanentBan, BanMinutes, Reason);
        return () => fields == (TimeoutSeconds, PermanentBan, BanMinutes, Reason);
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private void Close() => UnsavedChanges.RequestClose(UnsavedSection, this,
        () => CloseRequested?.Invoke(this, EventArgs.Empty));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnsavedChanges.CancelFor(this);
        _timeoutTimer?.Stop();
        _lifetime.Cancel();
        if (!Busy) _lifetime.Dispose();
    }
}
