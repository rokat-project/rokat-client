using System.Security.Cryptography;
using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Profile;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Serilog;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Persists the local name and avatar atomically, independently of server sessions and disposable caches.</summary>
internal sealed class DesktopLocalProfile
{
    private readonly string _path = DesktopDataDirectory.File("profile.json");
    private readonly SemaphoreSlim _writes = new(1, 1);
    private DesktopLocalProfileData _data = new(Strings.Get("ProfileDefaultDisplayName"), null);

    public string DisplayName => _data.DisplayName;
    public ProfileAvatarContent? Avatar => _data.Avatar;
    public ProfileAvatarContent? Banner => _data.Banner;
    public PresenceStatus SelectedPresence => _data.SelectedPresence;
    public bool DisableProfileAnimations => _data.DisableProfileAnimations;

    public ProfileEditorSnapshot Snapshot
    {
        get
        {
            var data = _data;
            return new(data.DisplayName, data.AboutMe, data.CustomStatus, data.AccentColor, data.Avatar, data.Banner,
                data.AvatarCrop.OrDefaultCrop(), data.BannerCrop.OrDefaultCrop(), data.Links ?? [],
                data.HideGameActivity, data.DisableProfileAnimations, data.ManualGames, data.SelectedPresence);
        }
    }

    internal static DesktopLocalProfile FromSnapshot(ProfileEditorSnapshot snapshot)
    {
        return new DesktopLocalProfile
        {
            _data = new DesktopLocalProfileData(snapshot.DisplayName, snapshot.Avatar, snapshot.Banner,
                snapshot.AboutMe, snapshot.CustomStatus,
                snapshot.AccentColor, snapshot.Links, snapshot.AvatarCrop, snapshot.BannerCrop,
                snapshot.HideGameActivity, snapshot.DisableProfileAnimations, snapshot.ManualGames,
                snapshot.SelectedPresence)
        };
    }

    public static DesktopLocalProfile Load()
    {
        var profile = new DesktopLocalProfile();
        try
        {
            var data = DesktopJsonFile.Read<DesktopLocalProfileData>(profile._path,
                RokatDesktopJsonContext.Default.DesktopLocalProfileData);
            if (data is null) return profile;
            if (string.IsNullOrWhiteSpace(data.DisplayName) || data.DisplayName.Trim().Length > 128)
            {
                Log.Warning("Local profile data was ignored. Reason={Reason}", "InvalidDisplayName");
                return profile;
            }
            // JSON can contain null despite the non-nullable record annotations. Reject an
            // incomplete decoration before the shell's editor or game detector consumes it.
            if (data.AboutMe is null || data.CustomStatus is null || data.AccentColor is null ||
                data.Links?.Any(link => link is not { Label: not null, Url: not null }) == true ||
                data.ManualGames?.Any(game => game is not { ExecutableName: not null, Name: not null }) == true)
            {
                Log.Warning("Local profile data was ignored. Reason={Reason}", "InvalidProfileFields");
                return profile;
            }
            if (data.Avatar is { } avatar && (avatar.Bytes is null ||
                                              avatar.Bytes.Length is 0 or > AvatarConstants.MaximumUploadBytes ||
                                              avatar.ContentType is not ("image/png" or "image/jpeg" or "image/webp"
                                              or "image/gif")))
            {
                Log.Warning("Local profile data was ignored. Reason={Reason}", "InvalidAvatar");
                return profile;
            }
            if (data.Banner is { } banner && (banner.Bytes is null ||
                                              banner.Bytes.Length is 0 or > ProfileConstants.MaximumBannerUploadBytes ||
                                              banner.ContentType is not ("image/png" or "image/jpeg" or "image/webp"
                                              or "image/gif")))
            {
                Log.Warning("Local profile data was ignored. Reason={Reason}", "InvalidBanner");
                return profile;
            }
            profile._data = data with
            {
                DisplayName = data.DisplayName.Trim(),
                SelectedPresence =
                Enum.IsDefined(data.SelectedPresence) && data.SelectedPresence != PresenceStatus.Offline
                    ? data.SelectedPresence
                    : PresenceStatus.Online
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Logger.WriteSafeFailure(exception, "LocalProfileRead");
        }

        return profile;
    }

    public Task SaveAsync(ProfileEditorSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        return SaveSnapshotAsync(snapshot, null, true, cancellationToken);
    }

    public Task SaveDecorationAsync(ProfileEditorSnapshot? original, ProfileEditorSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        return SaveSnapshotAsync(snapshot, original, false, cancellationToken);
    }

    private async Task SaveSnapshotAsync(ProfileEditorSnapshot snapshot, ProfileEditorSnapshot? original,
        bool includeLocalSettings, CancellationToken cancellationToken)
    {
        var links = snapshot.Links.ToArray();
        try
        {
            ProfileDraft.ValidateTextAndLinks(snapshot.DisplayName, snapshot.AboutMe, snapshot.CustomStatus, links);
        }
        catch (ProfileDraftException exception)
        {
            throw new ArgumentException("Invalid profile decoration.", nameof(snapshot), exception);
        }

        // A network update can land while the editor is open. Merge under the write gate and keep each crop with its image.
        var changeAvatar = original is null || snapshot.Avatar != original.Avatar || snapshot.AvatarCrop != original.AvatarCrop;
        var changeBanner = original is null || snapshot.Banner != original.Banner || snapshot.BannerCrop != original.BannerCrop;
        await UpdateAsync(current => current with
        {
            DisplayName = original?.DisplayName == snapshot.DisplayName ? current.DisplayName : snapshot.DisplayName.Trim(),
            AboutMe = original?.AboutMe == snapshot.AboutMe ? current.AboutMe : snapshot.AboutMe.Trim(),
            CustomStatus = original?.CustomStatus == snapshot.CustomStatus ? current.CustomStatus : snapshot.CustomStatus.Trim(),
            AccentColor = string.Equals(original?.AccentColor, snapshot.AccentColor, StringComparison.OrdinalIgnoreCase)
                ? current.AccentColor : snapshot.AccentColor,
            Links = original is not null && links.SequenceEqual(original.Links) ? current.Links : links,
            Avatar = changeAvatar ? snapshot.Avatar : current.Avatar,
            AvatarCrop = changeAvatar ? snapshot.AvatarCrop : current.AvatarCrop,
            Banner = changeBanner ? snapshot.Banner : current.Banner,
            BannerCrop = changeBanner ? snapshot.BannerCrop : current.BannerCrop,
            HideGameActivity = includeLocalSettings ? snapshot.HideGameActivity : current.HideGameActivity,
            DisableProfileAnimations = includeLocalSettings ? snapshot.DisableProfileAnimations : current.DisableProfileAnimations,
            ManualGames = includeLocalSettings ? snapshot.ManualGames?.ToArray() : current.ManualGames
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task SaveAsync(string? displayName = null, ProfileAvatarContent? avatar = null,
        bool removeAvatar = false, PresenceStatus? selectedPresence = null,
        CancellationToken cancellationToken = default)
    {
        return UpdateAsync(current =>
        {
            var name = (displayName ?? current.DisplayName).Trim();
            if (name.Length is 0 or > 128) throw new ArgumentException("Invalid profile name.", nameof(displayName));
            return current with
            {
                DisplayName = name,
                Avatar = removeAvatar ? null : avatar ?? current.Avatar,
                SelectedPresence = selectedPresence ?? current.SelectedPresence
            };
        }, cancellationToken);
    }

    /// <summary>Applies portable fields only, preserving edits made while a remote read was pending.</summary>
    internal Task ApplyNetworkCardAsync(NetworkProfileCard card, NetworkProfileCard? before, CancellationToken token)
    {
        return UpdateAsync(current => current with
        {
            DisplayName = before is null || current.DisplayName == before.DisplayName ? card.DisplayName : current.DisplayName,
            AboutMe = before is null || current.AboutMe == before.AboutMe ? card.AboutMe : current.AboutMe,
            CustomStatus = before is null || current.CustomStatus == before.Status ? card.Status : current.CustomStatus,
            AccentColor = before is null || current.AccentColor == before.Accent ? card.Accent : current.AccentColor,
            Links = before is null || (current.Links ?? []).SequenceEqual(before.Links) ? card.Links : current.Links,
            Avatar = before is null || current.Avatar == before.Avatar ? card.Avatar : current.Avatar,
            Banner = before is null || current.Banner == before.Banner ? card.Banner : current.Banner,
            AvatarCrop = before is null || current.AvatarCrop.OrDefaultCrop() == before.AvatarCrop ? card.AvatarCrop : current.AvatarCrop,
            BannerCrop = before is null || current.BannerCrop.OrDefaultCrop() == before.BannerCrop ? card.BannerCrop : current.BannerCrop,
            SelectedPresence = before is null || current.SelectedPresence == before.Presence ? card.Presence : current.SelectedPresence
        }, token);
    }

    public Task SaveProfileAnimationsAsync(bool disabled, CancellationToken cancellationToken)
    {
        return UpdateAsync(current => current with { DisableProfileAnimations = disabled }, cancellationToken);
    }

    public Task SaveGameSettingsAsync(bool hidden, IReadOnlyList<ManualGameMappingSnapshot> mappings,
        CancellationToken cancellationToken)
    {
        return UpdateAsync(current => current with
        {
            HideGameActivity = hidden,
            ManualGames = (ManualGameMappingSnapshot[])[.. mappings]
        }, cancellationToken);
    }

    private async Task UpdateAsync(Func<DesktopLocalProfileData, DesktopLocalProfileData> update,
        CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Form the update under the same gate as the write so an older editor draft
            // cannot overwrite a presence change that completed while it was waiting.
            var data = update(_data);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data,
                RokatDesktopJsonContext.Default.DesktopLocalProfileData);
            try
            {
                await DesktopProfileFiles.WriteAsync(_path, bytes, replace: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            _data = data;
        }
        finally
        {
            _writes.Release();
        }
    }
}

internal sealed record DesktopLocalProfileData(
    string DisplayName,
    ProfileAvatarContent? Avatar,
    ProfileAvatarContent? Banner = null,
    string AboutMe = "",
    string CustomStatus = "",
    string AccentColor = "#5865F2",
    IReadOnlyList<ProfileLinkDto>? Links = null,
    ProfileCropDto? AvatarCrop = null,
    ProfileCropDto? BannerCrop = null,
    bool HideGameActivity = false,
    bool DisableProfileAnimations = false,
    IReadOnlyList<ManualGameMappingSnapshot>? ManualGames = null,
    PresenceStatus SelectedPresence = PresenceStatus.Online);
