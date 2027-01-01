using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Video;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Presents live call actions and the selected ICE route using the shared video controls.</summary>
public sealed partial class DirectMessagesViewModel
{
    private Action? _toggleCallMute;
    private Func<bool>? _isCallMuted;
    private Func<DirectConversationKey, Task>? _openCallConversation;
    private DirectCallOverview? _call;
    private DirectConversationKey? _callConversation;

    [ObservableProperty]
    public partial string CallError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial object? CallErrorEvent { get; private set; }

    partial void OnCallErrorChanged(string value) => CallErrorEvent = string.IsNullOrEmpty(value) ? null : new object();

    [RelayCommand]
    private void DismissCallError() => CallError = string.Empty;

    public VideoViewModel? CallVideo { get; private set; }
    public bool IsCallConversationOpen => _callConversation is { } key && IsConversationOpen(key);
    public bool ShowInlineCallScreen => IsCallConversationOpen &&
                                       CallVideo is { IsViewingCallScreen: true } video &&
                                       (video.IsViewerMinimized || video.IsViewerExpanded);
    public bool IsInlineCallExpanded => ShowInlineCallScreen && CallVideo?.IsViewerExpanded == true;
    public bool IsInlineCallFullscreen => IsInlineCallExpanded && CallVideo?.IsViewerFullscreen == true;
    public bool HasCall => _call is not null;
    public bool IsIncomingCall => _call?.State == DirectCallState.Incoming;
    public bool IsCallConnected => _call?.State == DirectCallState.Connected;
    public bool IsCallMuted => _isCallMuted?.Invoke() ?? false;
    public bool CanCallSelected => Selected is
    {
        Connected: true, Blocked: false, KeyChanged: false,
        ActivationRequired: false
    } && !HasCall;
    public string CallPeerName => _call?.PeerName ?? string.Empty;

    public TextValue CallMuteLabel => TextValue.Resource(IsCallMuted ? "UiUnmuteMicrophone" : "UiMuteMicrophone");
    public TextValue CallEndLabel => TextValue.Resource(IsIncomingCall ? "DirectCallDecline" : "DirectCallEnd");

    public TextValue CallStatus => TextValue.Resource(_call?.State switch
    {
        DirectCallState.Incoming => "DirectCallIncoming",
        DirectCallState.Calling => "DirectCallCalling",
        DirectCallState.Connecting => "UiConnecting",
        DirectCallState.Ending => "DirectCallEnding",
        _ => "DirectCallConnected"
    });

    public TextValue CallRouteLabel => TextValue.Resource(_call?.Route switch
    {
        DirectCallRoute.Direct => "DirectCallRouteDirect",
        DirectCallRoute.Relay => "DirectCallRouteRelay",
        _ => "DirectCallRoutePending"
    });

    internal void InitializeCalls(VideoViewModel? video, Action toggleCallMute, Func<bool> isCallMuted,
        Func<DirectConversationKey, Task> openCallConversation)
    {
        CallVideo = video;
        if (video is not null) video.PropertyChanged += OnCallVideoChanged;
        _toggleCallMute = toggleCallMute;
        _isCallMuted = isCallMuted;
        _openCallConversation = openCallConversation;
        _service.CallChanged += OnCallChanged;
        OnPropertyChanged(nameof(CallVideo));
        OnCallChanged();
    }

    internal void RefreshCallMute()
    {
        OnPropertyChanged(nameof(IsCallMuted));
        OnPropertyChanged(nameof(CallMuteLabel));
    }

    private void OnCallChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_lifetime.IsCancellationRequested) return;
        _call = _service.Call;
        if (_call is { } call) _callConversation = call.Conversation;
        CallError = _service.CallError ?? string.Empty;
        OnPropertyChanged(nameof(HasCall));
        RefreshCallPlacement();
        OnPropertyChanged(nameof(IsIncomingCall));
        OnPropertyChanged(nameof(IsCallConnected));
        OnPropertyChanged(nameof(CanCallSelected));
        OnPropertyChanged(nameof(CallPeerName));
        OnPropertyChanged(nameof(CallStatus));
        OnPropertyChanged(nameof(CallRouteLabel));
        OnPropertyChanged(nameof(CallEndLabel));
        RefreshCallMute();
    });

    private void OnCallVideoChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(VideoViewModel.IsViewingCallScreen) or nameof(VideoViewModel.IsViewerMinimized)
            or nameof(VideoViewModel.IsViewerExpanded) or nameof(VideoViewModel.IsViewerFullscreen))
            OnPropertyChanged(nameof(ShowInlineCallScreen));
    }

    private void RefreshCallPlacement()
    {
        OnPropertyChanged(nameof(IsCallConversationOpen));
        OnPropertyChanged(nameof(ShowInlineCallScreen));
    }

    private bool CanOpenCallConversation() => !IsDeletingConversation;

    [RelayCommand(CanExecute = nameof(CanOpenCallConversation))]
    private Task OpenCallConversationAsync()
    {
        if (!CanOpenCallConversation() || _call is not { } call || _openCallConversation is not { } open)
            return Task.CompletedTask;
        CancelDeleteConfirmation();
        return open(call.Conversation);
    }

    [RelayCommand]
    private async Task StartCallAsync()
    {
        if (!CanCallSelected || Selected is not { } selected) return;
        CallError = string.Empty;
        _callConversation = selected.Key;
        await RunAsync(() => _service.StartCallAsync(selected.Key, _lifetime));
    }

    [RelayCommand]
    private Task AcceptCallAsync() => _call is { State: DirectCallState.Incoming } call
        ? RunAsync(() => _service.AcceptCallAsync(call.Id, _lifetime), false) : Task.CompletedTask;

    [RelayCommand]
    private Task DeclineCallAsync() => _call is { State: DirectCallState.Incoming } call
        ? RunAsync(() => _service.DeclineCallAsync(call.Id, _lifetime), false) : Task.CompletedTask;

    [RelayCommand]
    private Task SilenceCallHereAsync() => _call is { State: DirectCallState.Incoming } call
        ? RunAsync(() => _service.SilenceIncomingCallHereAsync(call.Id, _lifetime), false) : Task.CompletedTask;

    [RelayCommand]
    private Task EndCallAsync() => _call is { } call
        ? RunAsync(() => _service.EndCallAsync(call.Id, _lifetime), false) : Task.CompletedTask;

    [RelayCommand]
    private void ToggleCallMute()
    {
        if (!IsCallConnected) return;
        _toggleCallMute?.Invoke();
        RefreshCallMute();
    }
}
