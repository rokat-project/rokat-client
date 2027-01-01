using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Maintains versioned self-timeout state across reconnects and announces expiry without imposing new entry conditions.</summary>
public sealed partial class TextChannelCoordinator
{
    private static readonly AutoModSettingsDto UnknownAutoModSettings = new(false, 0);
    private MemberTimeoutDto? _currentTimeout;
    private ITimer? _timeoutExpiryTimer;
    private Task? _timeoutRefresh;
    private MemberTimeoutDto? _timeoutAtConnect;
    private AutoModSettingsDto? _autoModAtConnect;
    private MemberTimeoutDto? _pendingTimeoutNotice;
    private AutoModSettingsDto? _pendingSettingsNotice;
    private bool _rebaseTimeout;
    private TimeoutRefresh? _timeoutRefreshOwner;
    private AutoModSettingsDto? _autoModSettings;
    public MemberTimeoutDto? CurrentTimeout => Volatile.Read(ref _currentTimeout);

    public AutoModSettingsDto AutoModSettings => Volatile.Read(ref _autoModSettings) ?? UnknownAutoModSettings;

    public bool IsTimedOut => CurrentTimeout?.ExpiresAt > ServerUtcNow;
    public event Action<MemberTimeoutDto>? MemberTimeoutChanged;
    public event Action<AutoModChangedNotice>? AutoModChanged;
    public event Action<AutoModSettingsDto>? AutoModSettingsChanged;

    private void InitializeAutoModeration()
    {
        _realtime.MemberTimeoutChanged += OnMemberTimeoutChangedAsync;
        _realtime.AutoModChanged += OnAutoModChangedAsync;
        _realtime.AutoModSettingsChanged += OnAutoModSettingsChangedAsync;
        _timeoutExpiryTimer = _timeProvider.CreateTimer(_ =>
        {
            if (!_disposed && CurrentTimeout is { } current) MemberTimeoutChanged?.Invoke(current);
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private Task OnAutoModSettingsChangedAsync(AutoModSettingsDto settings)
    {
        ApplyAutoModSettings(settings);
        return Task.CompletedTask;
    }

    public void ApplyAutoModSettings(AutoModSettingsDto settings)
    {
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || settings.Version < 1) return;
            if (_pendingSettingsNotice is null || settings.Version >= _pendingSettingsNotice.Version)
                _pendingSettingsNotice = settings;
            if (settings.Version <= AutoModSettings.Version) return;
            Volatile.Write(ref _autoModSettings, settings);
        }

        AutoModSettingsChanged?.Invoke(settings);
    }

    private Task OnAutoModChangedAsync(AutoModChangedNotice notice)
    {
        if (!_disposed && notice.EventId != Guid.Empty) AutoModChanged?.Invoke(notice);
        return Task.CompletedTask;
    }

    private Task OnMemberTimeoutChangedAsync(MemberTimeoutDto notice)
    {
        ApplyMemberTimeout(notice);
        return Task.CompletedTask;
    }

    private void ApplyMemberTimeout(MemberTimeoutDto notice, TimeoutRefresh? owner = null)
    {
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || notice.UserId != UserId || notice.Version < 0 ||
                owner is not null && !ReferenceEquals(_timeoutRefreshOwner, owner)) return;
            // A push from the restored database can arrive before the subscription confirms the rollback.
            if (owner is null && (_pendingTimeoutNotice is null || notice.Version >= _pendingTimeoutNotice.Version))
                _pendingTimeoutNotice = notice;
            if (CurrentTimeout is { } previous && notice.Version < previous.Version &&
                !(_rebaseTimeout && ReferenceEquals(previous, _timeoutAtConnect))) return;
            SetTimeoutCore(notice);
        }

        MemberTimeoutChanged?.Invoke(notice);
    }

    private void SetTimeoutCore(MemberTimeoutDto notice)
    {
        _rebaseTimeout = false;
        Volatile.Write(ref _currentTimeout, notice);
        var delay = notice.ExpiresAt is { } until ? until - ServerUtcNow : Timeout.InfiniteTimeSpan;
        _timeoutExpiryTimer?.Change(delay > TimeSpan.Zero ? delay : Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>Records the old projection so a confirmed database restore cannot override a newer live change.</summary>
    private void CaptureModerationBaseline()
    {
        _timeoutAtConnect = CurrentTimeout;
        _autoModAtConnect = _autoModSettings;
        _pendingTimeoutNotice = null;
        _pendingSettingsNotice = null;
        _rebaseTimeout = false;
    }

    private void ReconcileRestoredModeration(long generation, AutoModSettingsDto settings)
    {
        MemberTimeoutDto? timeoutChanged = null;
        AutoModSettingsDto? settingsChanged = null;
        lock (_scopeGate)
        {
            ThrowIfConnectionChanged(generation);
            _rebaseTimeout = ReferenceEquals(_timeoutAtConnect, CurrentTimeout);
            if (_rebaseTimeout && _pendingTimeoutNotice is { } pending)
            {
                SetTimeoutCore(pending);
                timeoutChanged = pending;
            }

            if (_pendingSettingsNotice is { } latest && latest.Version >= settings.Version)
                settings = latest;
            if (ReferenceEquals(_autoModAtConnect, _autoModSettings) && settings != _autoModSettings)
            {
                Volatile.Write(ref _autoModSettings, settings);
                settingsChanged = settings;
            }
        }
        if (timeoutChanged is not null) MemberTimeoutChanged?.Invoke(timeoutChanged);
        if (settingsChanged is not null) AutoModSettingsChanged?.Invoke(settingsChanged);
    }

    /// <summary>Starts or retires a read in the same critical section as the connection state transition.</summary>
    private void RefreshOwnTimeout()
    {
        if (_timeoutRefreshOwner is { } retired)
        {
            _timeoutRefreshOwner = null;
            // The callback may reenter the coordinator. Dispatch it after recording who owns cleanup.
            retired.Cancellation = Task.Run(retired.Source.CancelAsync);
        }

        if (State != TextConnectionState.Connected || _disposed || _sessionRevocationReason is not null ||
            _api is not IAutoModerationApi api) return;
        var owner = new TimeoutRefresh(_lifetime.Token);
        _timeoutRefreshOwner = owner;
        var accessToken = _accessToken;
        var refresh = Task.Run(() => RefreshOwnTimeoutAsync(api, accessToken, owner));
        // Earlier reads remain drainable even when the HTTP implementation ignores cancellation.
        _timeoutRefresh = _timeoutRefresh is { IsCompleted: false } previous
            ? Task.WhenAll(previous, refresh) : refresh;
    }

    private bool IsCurrentTimeoutRefresh(TimeoutRefresh owner)
    {
        lock (_scopeGate)
            return !_disposed && _sessionRevocationReason is null && ReferenceEquals(_timeoutRefreshOwner, owner);
    }

    private async Task RefreshOwnTimeoutAsync(IAutoModerationApi api, string accessToken, TimeoutRefresh owner)
    {
        using var source = owner.Source;
        var token = source.Token;
        var backoff = TimeSpan.FromSeconds(1);
        try
        {
            while (IsCurrentTimeoutRefresh(owner))
            {
                try
                {
                    var result = await api.GetMemberTimeoutAsync(_serverAddress, accessToken, UserId, token)
                        .ConfigureAwait(false);
                    ApplyMemberTimeout(result, owner);
                    return;
                }
                catch (Exception error) when (CanRetryConnection(error) && !token.IsCancellationRequested)
                {
                    if (!IsCurrentTimeoutRefresh(owner)) return;
                    var delay = ApiRetryDelay.WithJitter(backoff, (error as AppApiException)?.RetryAfter);
                    await Task.Delay(delay, _timeProvider, token).ConfigureAwait(false);
                    backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (AppApiException)
        {
            // A permanent failure is refreshed on the next connection.
        }
        catch (Exception error)
        {
            if (IsCurrentTimeoutRefresh(owner)) OperationFailed?.Invoke(this, error);
        }
        finally
        {
            lock (_scopeGate)
                if (ReferenceEquals(_timeoutRefreshOwner, owner)) _timeoutRefreshOwner = null;
            await owner.Cancellation.ConfigureAwait(false);
        }
    }

    /// <summary>Tracks a single read across cancellation and asynchronous completion.</summary>
    private sealed class TimeoutRefresh(CancellationToken lifetime)
    {
        public CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public Task Cancellation { get; set; } = Task.CompletedTask;
    }

    private Task DisposeAutoModerationAsync()
    {
        _realtime.MemberTimeoutChanged -= OnMemberTimeoutChangedAsync;
        _realtime.AutoModChanged -= OnAutoModChangedAsync;
        _realtime.AutoModSettingsChanged -= OnAutoModSettingsChangedAsync;
        lock (_scopeGate)
        {
            _timeoutExpiryTimer?.Dispose();
            _timeoutExpiryTimer = null;
            return _timeoutRefresh ?? Task.CompletedTask;
        }
    }
}
