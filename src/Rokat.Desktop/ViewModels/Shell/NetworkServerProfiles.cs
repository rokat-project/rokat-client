using System.Collections.Concurrent;
using Avalonia.Threading;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Reads server profiles and registrations and repairs missing images only for the same authorized session.</summary>
internal sealed class NetworkServerProfiles(IProfileApi profiles, ITextChannelApi text,
    IEnumerable<ServerContextEntry> entries, ProfileDeliveryQueue delivery,
    IReadOnlyDictionary<ServerContextKey, ProfileSession> sessionsByServer)
{
    private sealed record CardCache(Guid UserId, long AvatarVersion, long BannerVersion, NetworkProfileCard Card);
    private readonly ConcurrentDictionary<Guid, CardCache> _cache = new();

    public void Forget(Guid instanceId) => _cache.TryRemove(instanceId, out _);
    public void Clear() => _cache.Clear();

    public async Task<NetworkLocalProfile> CaptureAsync(NetworkLocalProfile local, IReadOnlyList<NetworkSession> sessions,
        CancellationToken token)
    {
        var cards = new ConcurrentDictionary<Guid, NetworkProfileCard>();
        var devices = new ConcurrentDictionary<Guid, IReadOnlyList<DeviceDto>>();
        await Parallel.ForEachAsync(sessions, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 },
            async (session, ct) =>
            {
                try
                {
                    var current = await profiles.GetProfileAsync(session.Address, session.AccessToken, ct)
                        .ConfigureAwait(false);
                    if (current.UserId != session.UserId) return;
                    var cached = _cache.GetValueOrDefault(session.InstanceId);
                    if (cached?.UserId != current.UserId) cached = null;
                    var avatar = !current.HasAvatar ? null :
                        cached?.AvatarVersion == current.AvatarVersion && cached.Card.Avatar is not null
                            ? cached.Card.Avatar
                            : await profiles.GetAvatarAsync(session.Address, session.AccessToken, current.UserId,
                                current.AvatarVersion, ct).ConfigureAwait(false);
                    var banner = !current.HasBanner ? null :
                        cached?.BannerVersion == current.BannerVersion && cached.Card.Banner is not null
                            ? cached.Card.Banner
                            : await profiles.GetBannerAsync(session.Address, session.AccessToken, current.UserId,
                                current.BannerVersion, ct).ConfigureAwait(false);
                    if ((!current.HasAvatar || avatar is not null) && (!current.HasBanner || banner is not null))
                    {
                        var card = new NetworkProfileCard(current.DisplayName, current.AboutMe ?? "",
                            current.CustomStatus ?? "", current.AccentColor ?? "#5865F2", current.Links?.ToArray() ?? [],
                            current.AvatarCrop ?? new ProfileCropDto(), current.BannerCrop ?? new ProfileCropDto(), avatar, banner, current.SelectedPresence,
                            current.ProfileVersion, current.DecorationExpiredVersion);
                        cards[session.InstanceId] = card;
                        _cache[session.InstanceId] = new CardCache(current.UserId, current.AvatarVersion,
                            current.BannerVersion, card);
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested && error is
                    AppApiException or HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    // A partial profile read must not erase the last confirmed avatar or banner.
                }
                try
                {
                    var list = await text.GetDevicesAsync(session.Address, session.AccessToken, ct).ConfigureAwait(false);
                    if (list.Devices.Any(d => d.IsCurrent && d.DeviceId == session.DeviceId))
                        devices[session.InstanceId] = list.Devices;
                }
                catch (Exception error) when (!ct.IsCancellationRequested && error is
                    AppApiException or HttpRequestException or OperationCanceledException)
                {
                    // An unavailable registration list is not proof of revocation.
                }
            }).ConfigureAwait(false);
        return local with { ServerCards = cards, Registrations = devices };
    }

    public async Task<long?> RestoreServerCardAsync(NetworkSession session, NetworkProfileCard current,
        NetworkProfileCard saved, CancellationToken token)
    {
        var key = new ServerContextKey(session.InstanceId, session.Address);
        if (!await Dispatcher.UIThread.InvokeAsync(IsCurrent)) return null;
        var verified = await profiles.GetProfileAsync(session.Address, session.AccessToken, token).ConfigureAwait(false);
        if (verified.UserId != session.UserId || verified.ProfileVersion != current.ProfileVersion ||
            verified.DecorationExpiredVersion != current.DecorationExpiredVersion ||
            !await Dispatcher.UIThread.InvokeAsync(IsCurrent)) return null;
        var update = BuildServerCardRestore(current, saved);
        if (!update.HasChanges) return current.ProfileVersion;
        var response = await profiles.UpdateProfileAsync(session.Address, session.AccessToken, update, token)
            .ConfigureAwait(false);
        if (response.UserId != session.UserId || response.ProfileVersion <= current.ProfileVersion) return null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (IsCurrent() && sessionsByServer.TryGetValue(key, out var profile)) profile.ApplyProfile(response);
        });
        return response.ProfileVersion;

        bool IsCurrent() => !delivery.HasPending(key) && entries.Any(entry =>
            entry.Key == key && entry.IsConnected && entry.UserId == session.UserId &&
            entry.Context.SessionToken == session.AccessToken && entry.Context.DeviceId == session.DeviceId &&
            entry.Context.ServerInfo?.Network is { Enabled: true, Profiles: true });
    }

    /// <summary>Only the older server's own appearance is repaired. Its current presence and permissions stay local.</summary>
    internal static ProfileUpdate BuildServerCardRestore(NetworkProfileCard current, NetworkProfileCard saved)
    {
        if (!current.CanRestoreFrom(saved)) return new ProfileUpdate(Guid.NewGuid());
        return new ProfileUpdate(Guid.NewGuid(),
            current.DecorationExpiredVersion is null && current.DisplayName != saved.DisplayName ? saved.DisplayName : null,
            Same(current.Avatar, saved.Avatar) ? null : saved.Avatar, current.Avatar is not null && saved.Avatar is null,
            Same(current.Banner, saved.Banner) ? null : saved.Banner, current.Banner is not null && saved.Banner is null,
            current.AboutMe != saved.AboutMe ? saved.AboutMe : null,
            current.Status != saved.Status ? saved.Status : null, current.Accent != saved.Accent ? saved.Accent : null,
            current.Links.SequenceEqual(saved.Links) ? null : saved.Links,
            current.AvatarCrop != saved.AvatarCrop ? saved.AvatarCrop : null,
            current.BannerCrop != saved.BannerCrop ? saved.BannerCrop : null, current.ProfileVersion);

        static bool Same(ProfileAvatarContent? a, ProfileAvatarContent? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null && a.ContentType == b.ContentType &&
            a.Bytes.AsSpan().SequenceEqual(b.Bytes);
    }
}
