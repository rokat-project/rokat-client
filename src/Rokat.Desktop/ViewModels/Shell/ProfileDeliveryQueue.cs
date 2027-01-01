using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Profiles;
using Serilog;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Coalesces local profile edits per server and retries delivery with the latest connected credentials.</summary>
internal sealed class ProfileDeliveryQueue(DesktopLocalProfile local, IProfileApi api,
    IEnumerable<ServerContextEntry> entries, IReadOnlyDictionary<ServerContextKey, ProfileSession> sessions,
    ILogger logger, CancellationToken lifetime)
{
    private readonly Dictionary<ServerContextKey, ProfileUpdate> _pending = [];
    private readonly Dictionary<ServerContextKey, ProfileUpdate> _delivered = [];
    private readonly Dictionary<ServerContextKey, SemaphoreSlim> _signals = [];

    public bool HasPending(ServerContextKey key) => _pending.ContainsKey(key);

    public void Invalidate(ServerContextKey key) => _delivered.Remove(key);

    public void Forget(ServerContextKey key)
    {
        _pending.Remove(key);
        Invalidate(key);
    }

    public void Enqueue(ServerContextKey key)
    {
        if (!_pending.ContainsKey(key) && _delivered.TryGetValue(key, out var delivered) &&
            MatchesLocalProfile(delivered)) return;
        if (!_pending.TryGetValue(key, out var pending) || !MatchesLocalProfile(pending))
        {
            var profile = local.Snapshot;
            _pending[key] = new ProfileUpdate(Guid.NewGuid(), local.DisplayName,
                local.Avatar, local.Avatar is null, local.Banner, local.Banner is null, profile.AboutMe,
                profile.CustomStatus, profile.AccentColor, profile.Links, profile.AvatarCrop, profile.BannerCrop);
        }
        Start(key);
    }

    private bool MatchesLocalProfile(ProfileUpdate update)
    {
        var profile = local.Snapshot;
        return update.DisplayName == local.DisplayName &&
               ReferenceEquals(update.Avatar, local.Avatar) &&
               ReferenceEquals(update.Banner, local.Banner) &&
               update.AboutMe == profile.AboutMe &&
               update.CustomStatus == profile.CustomStatus &&
               update.AccentColor == profile.AccentColor &&
               update.AvatarCrop == profile.AvatarCrop &&
               update.BannerCrop == profile.BannerCrop &&
               (update.Links ?? []).SequenceEqual(profile.Links);
    }

    public void Flush(ServerContextKey key, ProfileSession session)
    {
        if (!session.Token.IsCancellationRequested) Start(key);
    }

    private void Start(ServerContextKey key)
    {
        if (lifetime.IsCancellationRequested ||
            !_pending.ContainsKey(key) ||
            !entries.Any(entry => entry.Key == key && entry.IsConnected)) return;
        if (_signals.TryGetValue(key, out var activeSignal))
        {
            if (activeSignal.CurrentCount == 0) activeSignal.Release();
            return;
        }

        var signal = new SemaphoreSlim(0, 1);
        _signals[key] = signal;
        _ = DeliverAsync(key, signal);
    }

    private async Task DeliverAsync(ServerContextKey key, SemaphoreSlim signal)
    {
        await Task.Yield();
        try
        {
            while (!lifetime.IsCancellationRequested && _pending.TryGetValue(key, out var update))
            {
                var entry = entries.FirstOrDefault(item =>
                    item.Key == key && item is { IsConnected: true, Context.SessionToken: not null });
                if (entry is null) return;
                try
                {
                    if (sessions.TryGetValue(key, out var session) && session.Matches(entry.Context))
                        await session.UpdateAsync(update).ConfigureAwait(true);
                    else
                        await api.UpdateProfileAsync(entry.ServerAddress, entry.Context.SessionToken!, update,
                            lifetime).ConfigureAwait(true);
                    if (_pending.TryGetValue(key, out var pending) &&
                        pending.RequestId == update.RequestId)
                    {
                        _delivered[key] = update;
                        _pending.Remove(key);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    logger.WriteSafeFailure(exception, "ProfileUpdateRetry", LogEventLevel.Debug);
                    if (!entries.Any(item => item.Key == key && item.IsConnected)) return;
                    await signal.WaitAsync(TimeSpan.FromMinutes(3), lifetime).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _signals.Remove(key);
            signal.Dispose();
        }
    }
}
