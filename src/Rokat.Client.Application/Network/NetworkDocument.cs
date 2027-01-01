using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Client.Core.Profile;

namespace Rokat.Client.Application.Network;

/// <summary>Orders edits independently of wall clocks. A deletion fence outranks edits from a stale installation.</summary>
public sealed record NetworkValue(string? Text, long Clock, Guid Author, long Epoch)
{
    internal int Compare(NetworkValue other)
    {
        if (Epoch != other.Epoch) return Epoch.CompareTo(other.Epoch);
        return Clock != other.Clock ? Clock.CompareTo(other.Clock) : Author.CompareTo(other.Author);
    }
}

public sealed record NetworkAuthority(Guid UserId, string ProfileSecret, string IdentityKey)
{
    public override string ToString() => nameof(NetworkAuthority);
}

/// <summary>Contains only portable appearance and public profile fields. No session or installation credentials.</summary>
public sealed record NetworkProfileCard(string DisplayName, string AboutMe, string Status, string Accent,
    ProfileLinkDto[] Links, ProfileCropDto AvatarCrop, ProfileCropDto BannerCrop,
    ProfileAvatarContent? Avatar, ProfileAvatarContent? Banner, PresenceStatus Presence, long ProfileVersion = 0,
    long? DecorationExpiredVersion = null)
{
    /// <summary>Only the exact pre-retention card may replace a cleanup. A manual edit always wins.</summary>
    public bool CanRestoreFrom(NetworkProfileCard saved) => DecorationExpiredVersion is { } before
        ? before == saved.ProfileVersion && before < ProfileVersion
        : ProfileVersion < saved.ProfileVersion;
}

/// <summary>Correlates a registration by installation without treating a saved name as an access grant.</summary>
public sealed record NetworkRegistration(Guid InstanceId, Guid DeviceId, Guid InstallationId, string Name);

public sealed record NetworkAppearance(string Language, string Theme, int CornerRadius, bool Animations,
    int TextScale, int ChatScale, int IconScale, int SpacingScale, bool CatalogCards, Guid[] DisabledFeeds);

/// <summary>Replicates an explicit field allowlist, keeping access secrets and image bytes outside user text.</summary>
public sealed class NetworkDocument
{
    internal const int MaximumFields = 131072;
    internal const int MaximumConnections = 4096;
    internal const int MaximumImages = 8194;
    internal const int MaximumStringBytes = 32768;
    internal readonly Dictionary<string, NetworkValue> Fields = new(StringComparer.Ordinal);
    internal readonly Dictionary<Guid, NetworkAuthority> Authorities = [];
    internal readonly Dictionary<string, byte[]> Images = new(StringComparer.Ordinal);
    public byte[] VoteSeed { get; }
    public long Clock { get; private set; }
    public int ImageCount => Images.Count;

    public NetworkDocument(ReadOnlySpan<byte> voteSeed)
    {
        if (voteSeed.Length != 32) throw new InvalidDataException("Invalid Network profile seed.");
        VoteSeed = [.. voteSeed];
    }

    internal NetworkDocument(NetworkDocument source, byte[]? verifiedSeed = null) : this(verifiedSeed ?? source.VoteSeed)
    {
        foreach (var pair in source.Fields) Fields.Add(pair.Key, pair.Value);
        foreach (var pair in source.Authorities) Authorities.Add(pair.Key, pair.Value);
        foreach (var pair in source.Images) Images.Add(pair.Key, pair.Value);
        Clock = source.Clock;
    }

    internal void AddField(string key, NetworkValue value)
    {
        if (value.Clock <= 0 || value.Clock >= long.MaxValue - MaximumFields || value.Epoch < 0 ||
            value.Epoch > value.Clock || value.Author == Guid.Empty || !ValidKey(key) || !Fields.TryAdd(key, value))
            throw new InvalidDataException("Invalid Network field.");
        Clock = Math.Max(Clock, value.Clock);
    }

    private static bool ValidKey(string key)
    {
        if (key.Length is 0 or > 100) return false;
        var parts = key.Split('/');
        return parts switch
        {
            ["ui", "language" or "theme" or "radius" or "animations" or "text" or "chat" or "icons" or "spacing" or "cards"] => true,
            ["feed", var id] => Id(id),
            ["network", "recommendations"] => true,
            ["server", var id, "origin" or "name" or "display" or "bookmark" or "trust" or "source" or "pending"] => Id(id),
            ["device", var server, var device] => Id(server) && Id(device),
            ["profile", var server, "version"] => Id(server),
            ["profile", var profile, "name" or "about" or "status" or "accent" or "presence" or "links" or
                "avatar" or "banner" or "avatarCrop" or "bannerCrop"] => profile == "local" || Id(profile),
            _ => false
        };

        static bool Id(string s) => Guid.TryParseExact(s, "N", out var id) && id != Guid.Empty;
    }

    private void Edit(string key, string? value, Guid author)
    {
        if (author == Guid.Empty) throw new ArgumentException("Missing installation identity.", nameof(author));
        var previous = Fields.GetValueOrDefault(key);
        if (previous?.Text == value) return;
        var epoch = previous?.Epoch ?? 0;
        if (value is null) epoch = checked(epoch + 1);
        Fields[key] = new NetworkValue(value, checked(++Clock), author, epoch);
    }

    private string? Get(string key) => Fields.GetValueOrDefault(key)?.Text;

    // The local checkpoint contains the same allowlisted values and image digests as the copy.
    // It never duplicates the original images or captures sessions and device-specific settings.
    internal NetworkDocument LocalSnapshot(NetworkLocalProfile local, Guid author)
    {
        var result = new NetworkDocument(VoteSeed);
        if (local.Card is not null) result.CaptureCard(null, local.Card, author);
        if (local.Appearance is not null) result.CaptureAppearance(local.Appearance, author);
        return result;
    }

    internal NetworkDocument PreserveLocalEdits(Dictionary<string, string?> baseline, NetworkLocalProfile current,
        Guid author)
    {
        var local = LocalSnapshot(current, author);
        var view = new NetworkDocument(this);
        foreach (var key in baseline.Keys.Union(local.Fields.Keys))
        {
            if (key.StartsWith("profile/local/", StringComparison.Ordinal) ? current.Card is null : current.Appearance is null)
                continue;
            var value = local.Get(key);
            if (value != baseline.GetValueOrDefault(key)) view.Edit(key, value, author);
        }
        foreach (var (digest, image) in local.Images) view.Images.TryAdd(digest, image);
        return view;
    }

    internal void RememberDecision(bool participating, long revision, Guid author)
    {
        if (revision == 0 && participating) return;
        Edit("network/recommendations", revision.ToString(CultureInfo.InvariantCulture) + (participating ? ":1" : ":0"), author);
    }

    internal (bool Participating, long Revision) RecommendationDecision()
    {
        if (Get("network/recommendations") is not { } text) return (true, 0);
        if (text.Length < 3 || text[^2] != ':' || text[^1] is not ('0' or '1') ||
            !long.TryParse(text.AsSpan(0, text.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            revision is < 0 or long.MaxValue) throw new InvalidDataException("Invalid recommendation decision.");
        return (text[^1] == '1', revision);
    }

    public void CaptureAppearance(NetworkAppearance preferences, Guid author)
    {
        Edit("ui/language", preferences.Language, author);
        Edit("ui/theme", preferences.Theme, author);
        Edit("ui/radius", preferences.CornerRadius.ToString(CultureInfo.InvariantCulture), author);
        Edit("ui/animations", preferences.Animations ? "1" : "0", author);
        Edit("ui/text", preferences.TextScale.ToString(CultureInfo.InvariantCulture), author);
        Edit("ui/chat", preferences.ChatScale.ToString(CultureInfo.InvariantCulture), author);
        Edit("ui/icons", preferences.IconScale.ToString(CultureInfo.InvariantCulture), author);
        Edit("ui/spacing", preferences.SpacingScale.ToString(CultureInfo.InvariantCulture), author);
        Edit("ui/cards", preferences.CatalogCards ? "1" : "0", author);
        var excluded = preferences.DisabledFeeds.Where(id => id != Guid.Empty).Select(id => $"feed/{id:N}").ToHashSet();
        foreach (var key in Fields.Keys.Where(x => x.StartsWith("feed/", StringComparison.Ordinal)).ToArray())
            if (!excluded.Contains(key)) Edit(key, null, author);
        foreach (var key in excluded.Order(StringComparer.Ordinal)) Edit(key, "1", author);
    }

    public NetworkAppearance? Appearance()
    {
        if (Get("ui/language") is not { } language) return null;
        return new NetworkAppearance(language, Required("ui/theme"), Number("radius"), Get("ui/animations") == "1",
            Number("text"), Number("chat"), Number("icons"), Number("spacing"), Get("ui/cards") == "1",
            [.. Fields.Where(p => p.Key.StartsWith("feed/", StringComparison.Ordinal) && p.Value.Text == "1")
                .Select(p => Guid.ParseExact(p.Key.AsSpan(5), "N")).Order()]);

        int Number(string field) => int.Parse(Required("ui/" + field), CultureInfo.InvariantCulture);
    }

    public void CaptureCard(Guid? instance, NetworkProfileCard card, Guid author)
    {
        var prefix = Prefix(instance);
        if (instance is { } id)
        {
            // The expiry marker describes a server-side cleanup, never a new user-authored blank card.
            if (card.DecorationExpiredVersion.HasValue || card.ProfileVersion < ServerCardVersion(id)) return;
            if (card.ProfileVersion > 0) Edit(prefix + "version", card.ProfileVersion.ToString(CultureInfo.InvariantCulture), author);
        }
        Edit(prefix + "name", card.DisplayName, author);
        Edit(prefix + "about", card.AboutMe, author);
        Edit(prefix + "status", card.Status, author);
        Edit(prefix + "accent", card.Accent, author);
        Edit(prefix + "presence", card.Presence.ToString(), author);
        Edit(prefix + "links", JsonSerializer.Serialize(card.Links, NetworkFieldsJson.Default.ProfileLinkDtoArray), author);
        Edit(prefix + "avatarCrop", JsonSerializer.Serialize(card.AvatarCrop, NetworkFieldsJson.Default.ProfileCropDto), author);
        Edit(prefix + "bannerCrop", JsonSerializer.Serialize(card.BannerCrop, NetworkFieldsJson.Default.ProfileCropDto), author);
        Edit(prefix + "avatar", RememberImage(card.Avatar), author);
        Edit(prefix + "banner", RememberImage(card.Banner), author);
    }

    public NetworkProfileCard? Card(Guid? instance)
    {
        var prefix = Prefix(instance);
        if (Get(prefix + "name") is not { } name) return null;
        var links = JsonSerializer.Deserialize(Required(prefix + "links"), NetworkFieldsJson.Default.ProfileLinkDtoArray)
                    ?? throw new InvalidDataException();
        if (!Enum.TryParse<PresenceStatus>(Required(prefix + "presence"), out var presence) || !Enum.IsDefined(presence))
            throw new InvalidDataException("Invalid presence.");
        var card = new NetworkProfileCard(name, Required(prefix + "about"), Required(prefix + "status"),
            Required(prefix + "accent"), links, Crop("avatarCrop"), Crop("bannerCrop"),
            Image(Get(prefix + "avatar")), Image(Get(prefix + "banner")), presence,
            instance is { } id ? ServerCardVersion(id) : 0);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 ||
            card.AboutMe.Length > ProfileConstants.MaximumAboutMeLength ||
            card.Status.Length > ProfileConstants.MaximumStatusLength || card.Accent.Length > 32 ||
            card.Avatar?.Bytes.Length > AvatarConstants.MaximumUploadBytes ||
            card.Banner?.Bytes.Length > ProfileConstants.MaximumBannerUploadBytes ||
            links.Length > ProfileConstants.MaximumLinks || links.Any(link => link?.Label is null || link.Label.Length > ProfileConstants.MaximumLinkLabelLength ||
                link.Url is null || link.Url.Length > ProfileConstants.MaximumLinkUrlLength))
            throw new InvalidDataException("Invalid profile card.");
        try
        {
            _ = new ProfileDraft(card.DisplayName, card.AboutMe, card.Status, card.Accent, links,
                card.AvatarCrop, card.BannerCrop);
        }
        catch (ProfileDraftException error) { throw new InvalidDataException("Invalid profile decoration.", error); }
        return card;

        ProfileCropDto Crop(string field) => JsonSerializer.Deserialize(Required(prefix + field),
            NetworkFieldsJson.Default.ProfileCropDto) ?? throw new InvalidDataException();
    }

    private long ServerCardVersion(Guid id)
    {
        if (Get(Prefix(id) + "version") is not { } text) return 0;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version >= 0
            ? version : throw new InvalidDataException("Invalid server profile revision.");
    }

    internal void ConfirmServerRestore(Guid id, long revision, Guid author)
    {
        // A database rollback can restart the server's sequence below the old value. Fence the obsolete
        // sequence so that user edits made after a confirmed repair can win on every installation.
        if (revision < 0 || !Authorities.ContainsKey(id)) throw new NetworkIdentityConflictException();
        var key = Prefix(id) + "version";
        Edit(key, null, author);
        Edit(key, revision.ToString(CultureInfo.InvariantCulture), author);
    }

    /// <summary>A newly registered local account can replace an account deleted while profile sync was paused.
    /// A remote document or a changed secret for the same account never authorizes this transition.</summary>
    internal void CaptureVaultConnections(IReadOnlyList<StoredServerContext> contexts, Guid author)
    {
        foreach (var item in contexts)
        {
            if (item.Hidden || item.SetupRequired || item.UserId == Guid.Empty ||
                string.IsNullOrEmpty(item.ProfileSecret) || string.IsNullOrEmpty(item.ProfileIdentityKey) ||
                !Authorities.TryGetValue(item.InstanceId, out var saved) || saved.UserId == item.UserId ||
                saved.ProfileSecret == item.ProfileSecret) continue;
            RemoveConnection(item.InstanceId, author);
        }
        CaptureConnections(contexts, author);
    }

    public void CaptureConnections(IEnumerable<StoredServerContext> contexts, Guid author)
    {
        var observed = new HashSet<Guid>();
        foreach (var item in contexts.Where(x => !x.Hidden && (!x.SetupRequired || NetworkBookmark.IsUnjoined(x)) &&
                                                 x.InstanceId != Guid.Empty)
                     .OrderBy(x => x.InstanceId).ThenBy(NetworkBookmark.IsUnjoined))
        {
            var id = item.InstanceId;
            var bookmark = NetworkBookmark.IsUnjoined(item);
            if (string.IsNullOrWhiteSpace(item.ServerIdentityKey) ||
                !ConnectionLinkParser.IsValidReference(item.FirstConnectionLinkCode))
                throw new NetworkIdentityConflictException();
            _ = ServerTrustPin.Create(item.ServerAddress, id, item.ServerIdentityKey);
            if (!bookmark && (item.UserId == Guid.Empty || string.IsNullOrEmpty(item.ProfileSecret) ||
                              string.IsNullOrEmpty(item.ProfileIdentityKey))) continue;
            if (!observed.Add(id)) continue;
            if (bookmark)
            {
                if (Authorities.ContainsKey(id)) RemoveConnection(id, author);
                Edit($"server/{id:N}/bookmark", "1", author);
            }
            else
            {
                var authority = new NetworkAuthority(item.UserId, item.ProfileSecret!, item.ProfileIdentityKey!);
                if (Authorities.TryGetValue(id, out var saved) && saved != authority)
                    throw new NetworkIdentityConflictException();
                Authorities[id] = authority;
                Edit($"server/{id:N}/bookmark", null, author);
            }
            Edit($"server/{id:N}/origin", ServerContext.NormalizeAddress(item.ServerAddress).AbsoluteUri, author);
            Edit($"server/{id:N}/trust", item.ServerIdentityKey, author);
            Edit($"server/{id:N}/source", bookmark ? null : item.FirstConnectionLinkCode, author);
            Edit($"server/{id:N}/pending", bookmark ? item.PendingConnectionLinkCode : null, author);
            Edit($"server/{id:N}/name", item.ServerName ?? item.ServerAddress.Host, author);
            Edit($"server/{id:N}/display", item.DisplayName, author);
        }

        foreach (var id in Authorities.Keys.Concat(BookmarkIds()).Except(observed).ToArray()) RemoveConnection(id, author);
    }

    /// <summary>Fences stale copies of a retired login before replaying pending projections.</summary>
    internal void ForgetReplacedServer(ServerTrustPin pin, Guid author)
    {
        if (!pin.Retired) return;
        Edit($"feed/{pin.InstanceId:N}", null, author);
        if (Get($"server/{pin.InstanceId:N}/trust") == pin.IdentityKey)
            RemoveConnection(pin.InstanceId, author);
    }

    private void RemoveConnection(Guid id, Guid author)
    {
        foreach (var key in Fields.Keys.Where(key => BelongsTo(key, id)).ToArray()) Edit(key, null, author);
        Authorities.Remove(id);
    }

    private IEnumerable<Guid> BookmarkIds() => Fields.Where(field => field.Value.Text == "1" &&
            field.Key.StartsWith("server/", StringComparison.Ordinal) && field.Key.EndsWith("/bookmark", StringComparison.Ordinal))
        .Select(field => Guid.ParseExact(field.Key.AsSpan(7, 32), "N")).Where(id => !Authorities.ContainsKey(id));

    /// <summary>Lists saved origins and pending invitations without passwords or device credentials.</summary>
    public IReadOnlyList<NetworkBookmark> Bookmarks() =>
        (NetworkBookmark[])[.. BookmarkIds().Order().Select(id => new NetworkBookmark(id,
            ParseOrigin(Required($"server/{id:N}/origin")),
            Required($"server/{id:N}/display"), Required($"server/{id:N}/name"), Required($"server/{id:N}/trust"),
            Get($"server/{id:N}/pending")))];

    public IReadOnlyList<LinkedProfileCredential> Connections()
    {
        var result = new List<LinkedProfileCredential>(Authorities.Count);
        foreach (var (id, authority) in Authorities.OrderBy(x => x.Key))
        {
            var address = ParseOrigin(Required($"server/{id:N}/origin"));
            result.Add(new LinkedProfileCredential(address, id, Required($"server/{id:N}/display"),
                authority.ProfileSecret, authority.UserId, authority.IdentityKey, Get($"server/{id:N}/name"),
                ServerIdentityKey: Required($"server/{id:N}/trust"),
                FirstConnectionLinkCode: Get($"server/{id:N}/source")));
        }
        return result;
    }

    public IEnumerable<Guid> RemovedConnections() =>
        Fields.Where(x => x.Key.StartsWith("server/", StringComparison.Ordinal) &&
                          x.Key.EndsWith("/origin", StringComparison.Ordinal) && x.Value.Text is null)
            .Select(x => Guid.ParseExact(x.Key.AsSpan(7, 32), "N"));

    public void CaptureDevices(Guid instance, IReadOnlyList<DeviceDto> devices, Guid author)
    {
        var prefix = $"device/{instance:N}/";
        var seen = new HashSet<string>();
        foreach (var device in devices)
        {
            if (device.DeviceId == Guid.Empty) throw new InvalidDataException("Invalid device registration.");
            var key = prefix + device.DeviceId.ToString("N");
            seen.Add(key);
            // Registration IDs are never reactivated. A delayed device list cannot undo a revocation.
            if (Fields.TryGetValue(key, out var registration) && registration.Text is null) continue;
            var prior = Get(key);
            var installation = device.IsCurrent ? author.ToString("N") :
                prior is { Length: >= 33 } ? prior[..32] : Guid.Empty.ToString("N");
            Edit(key, installation + ":" + device.Name, author);
        }
        foreach (var key in Fields.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Except(seen).ToArray())
            Edit(key, null, author);
    }

    public IReadOnlyList<NetworkRegistration> Registrations()
    {
        var result = new List<NetworkRegistration>();
        foreach (var (key, value) in Fields)
        {
            if (!key.StartsWith("device/", StringComparison.Ordinal) || value.Text is not { } text) continue;
            var instance = Guid.ParseExact(key.AsSpan(7, 32), "N");
            if (text.Length is < 34 or > 113 || text[32] != ':' || !Guid.TryParseExact(text.AsSpan(0, 32), "N", out var author) ||
                !Authorities.ContainsKey(instance) || string.IsNullOrWhiteSpace(text[33..]))
                throw new InvalidDataException("Invalid Network registration.");
            result.Add(new NetworkRegistration(instance, Guid.ParseExact(key.AsSpan(40), "N"), author, text[33..]));
        }
        return (NetworkRegistration[])[.. result.OrderBy(item => item.InstanceId).ThenBy(item => item.DeviceId)];
    }

    public NetworkDocument Merge(NetworkDocument other)
    {
        if (!CryptographicOperations.FixedTimeEquals(VoteSeed, other.VoteSeed)) throw new NetworkIdentityConflictException();
        var merged = new NetworkDocument(this);
        // A deletion fences the whole membership, including devices and decoration first observed
        // on an offline peer. Only the newer incarnation may supply fields for the re-added server.
        var memberships = new Dictionary<Guid, NetworkDocument>();
        foreach (var (key, previous) in Fields)
        {
            if (!key.StartsWith("server/", StringComparison.Ordinal) || !key.EndsWith("/origin", StringComparison.Ordinal) ||
                !other.Fields.TryGetValue(key, out var next) || next.Epoch == previous.Epoch) continue;
            memberships[Guid.ParseExact(key.AsSpan(7, 32), "N")] = next.Epoch > previous.Epoch ? other : this;
        }
        var preferredCards = new Dictionary<Guid, NetworkDocument>();
        foreach (var id in Authorities.Keys.Intersect(other.Authorities.Keys))
        {
            var key = Prefix(id) + "version";
            var comparison = (Fields.GetValueOrDefault(key)?.Epoch ?? 0)
                .CompareTo(other.Fields.GetValueOrDefault(key)?.Epoch ?? 0);
            if (comparison == 0) comparison = ServerCardVersion(id).CompareTo(other.ServerCardVersion(id));
            if (comparison != 0) preferredCards[id] = comparison > 0 ? this : other;
        }
        foreach (var key in Fields.Keys.Except(other.Fields.Keys))
        {
            if (Membership(key) is { } winner)
            {
                if (winner == other) merged.Fields.Remove(key);
            }
            else if (key.StartsWith("profile/", StringComparison.Ordinal) && key.Length > 40 &&
                    Guid.TryParseExact(key.AsSpan(8, 32), "N", out var owner) &&
                    preferredCards.GetValueOrDefault(owner) == other)
                merged.Fields.Remove(key);
        }
        foreach (var (key, incoming) in other.Fields)
        {
            if (Membership(key) is { } winner)
            {
                if (winner == other) merged.Fields[key] = incoming;
                continue;
            }
            // A server profile is an authoritative, complete snapshot. Lamport order still applies to
            // independently edited local fields and to records from the same server revision.
            if (key.StartsWith("profile/", StringComparison.Ordinal) && key.Length > 40 &&
                Guid.TryParseExact(key.AsSpan(8, 32), "N", out var instance) &&
                preferredCards.TryGetValue(instance, out var preferred))
            {
                if (ReferenceEquals(preferred, other)) merged.Fields[key] = incoming;
                continue;
            }
            if (key == "network/recommendations" && merged.Fields.ContainsKey(key))
            {
                var previous = merged.RecommendationDecision();
                var remote = other.RecommendationDecision();
                if (remote != previous)
                {
                    if (remote.Revision > previous.Revision ||
                        remote.Revision == previous.Revision && !remote.Participating) merged.Fields[key] = incoming;
                    continue;
                }
            }
            if (key.StartsWith("device/", StringComparison.Ordinal) && merged.Fields.TryGetValue(key, out var bound) &&
                bound.Text is { Length: >= 33 } known && incoming.Text is { Length: >= 33 } received)
            {
                var unknown = Guid.Empty.ToString("N");
                var previousEmpty = known.StartsWith(unknown, StringComparison.Ordinal);
                var remoteEmpty = received.StartsWith(unknown, StringComparison.Ordinal);
                if (previousEmpty != remoteEmpty)
                {
                    var name = incoming.Compare(bound) > 0 ? incoming : bound;
                    merged.Fields[key] = name with { Text = (previousEmpty ? received : known)[..32] + name.Text![32..] };
                    continue;
                }
            }
            if (!merged.Fields.TryGetValue(key, out var current) || incoming.Compare(current) > 0)
                merged.Fields[key] = incoming;
            else if (incoming.Compare(current) == 0 && incoming.Text != current.Text)
                throw new InvalidDataException("Ambiguous change history.");
        }
        merged.Clock = Math.Max(Clock, other.Clock);
        // A server removed and then saved as a bookmark is a new membership. Do not recover
        // credentials for its previous incarnation from a peer that missed the removal.
        foreach (var id in Authorities.Keys.Where(HasNewerMembership)) merged.Authorities.Remove(id);

        foreach (var (id, authority) in other.Authorities)
        {
            var origin = $"server/{id:N}/origin";
            if (other.Fields[origin].Epoch < merged.Fields[origin].Epoch) continue;
            if (merged.Authorities.TryGetValue(id, out var existing) && existing != authority)
                throw new NetworkIdentityConflictException();
            merged.Authorities[id] = authority;
        }
        foreach (var id in merged.RemovedConnections().ToArray())
        {
            merged.Authorities.Remove(id);
            foreach (var key in merged.Fields.Keys.Where(k => BelongsTo(k, id)).ToArray())
                merged.Fields[key] = merged.Fields[$"server/{id:N}/origin"];
        }
        foreach (var (hash, image) in other.Images) merged.Images.TryAdd(hash, image);
        merged.Validate();
        return merged;

        bool HasNewerMembership(Guid id)
        {
            var origin = $"server/{id:N}/origin";
            return Fields[origin].Epoch < merged.Fields[origin].Epoch;
        }

        NetworkDocument? Membership(string key)
        {
            if (memberships.Count == 0) return null;
            var offset = key.IndexOf('/') + 1;
            return offset > 0 && key.Length > offset + 32 && key[offset + 32] == '/' &&
                   Guid.TryParseExact(key.AsSpan(offset, 32), "N", out var id)
                ? memberships.GetValueOrDefault(id) : null;
        }
    }

    internal void Validate()
    {
        if (Fields.Count > MaximumFields || Authorities.Count > MaximumConnections || Images.Count > MaximumImages)
            throw new InvalidDataException("Too many profile entries.");
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, field) in Fields)
        {
            if (!ValidKey(key)) throw new InvalidDataException("Unsupported Network field.");
            if (field.Text is not { } text) continue;
            if (key.StartsWith("server/", StringComparison.Ordinal))
            {
                var id = Guid.ParseExact(key.AsSpan(7, 32), "N");
                if (!Authorities.ContainsKey(id) && Get($"server/{id:N}/bookmark") != "1")
                    throw new InvalidDataException("Missing connection authority.");
                if (key.EndsWith("/bookmark", StringComparison.Ordinal) && text != "1")
                    throw new InvalidDataException("Invalid bookmark marker.");
            }
            if (!key.EndsWith("/avatar", StringComparison.Ordinal) && !key.EndsWith("/banner", StringComparison.Ordinal))
                continue;

            _ = Image(text);
            references.Add(text[(text.IndexOf(':') + 1)..]);
        }
        foreach (var key in Images.Keys.Except(references).ToArray()) Images.Remove(key);
        _ = Appearance();
        _ = RecommendationDecision();
        _ = Registrations();
        _ = Card(null);
        var addresses = new HashSet<Uri>();
        if (Bookmarks().Any(bookmark => !addresses.Add(bookmark.ServerAddress) ||
                string.IsNullOrWhiteSpace(bookmark.DisplayName) || bookmark.DisplayName.Length > 128 ||
                string.IsNullOrWhiteSpace(bookmark.ServerName) || bookmark.ServerName.Length > 512 ||
                addresses.Count + Authorities.Count > MaximumConnections))
            throw new InvalidDataException("Invalid saved server.");
        foreach (var bookmark in Bookmarks())
        {
            _ = ServerTrustPin.Create(bookmark.ServerAddress, bookmark.InstanceId, bookmark.ServerIdentityKey);
            if (!ConnectionLinkParser.IsValidReference(bookmark.PendingConnectionLinkCode))
                throw new InvalidDataException("Invalid pending connection source.");
        }
        foreach (var link in Connections())
        {
            if (!addresses.Add(link.ServerAddress) || link.UserId == Guid.Empty ||
                string.IsNullOrWhiteSpace(link.ProfileSecret) || string.IsNullOrWhiteSpace(link.ProfileIdentityKey) ||
                !ConnectionLinkParser.IsValidReference(link.FirstConnectionLinkCode) ||
                string.IsNullOrWhiteSpace(link.DisplayName) || link.DisplayName.Length > 128 || link.ServerName?.Length > 512)
                throw new NetworkIdentityConflictException();
            _ = ServerTrustPin.Create(link.ServerAddress, link.InstanceId, link.ServerIdentityKey);
            _ = Card(link.InstanceId);
        }
    }

    private static string Prefix(Guid? instance) => "profile/" + (instance?.ToString("N") ?? "local") + "/";
    private static Uri ParseOrigin(string value) => ClientApplicationAddressPolicy.TryParseExplicitOrigin(value, out var address)
        ? ServerContext.NormalizeAddress(address) : throw new InvalidDataException("Invalid server origin.");
    private string Required(string key) => Get(key) ?? throw new InvalidDataException("Incomplete profile data.");
    private static bool BelongsTo(string key, Guid id) =>
        key.StartsWith($"server/{id:N}/", StringComparison.Ordinal) ||
        key.StartsWith($"profile/{id:N}/", StringComparison.Ordinal) ||
        key.StartsWith($"device/{id:N}/", StringComparison.Ordinal);

    private string? RememberImage(ProfileAvatarContent? image)
    {
        if (image is null) return null;
        var hash = Convert.ToHexString(SHA256.HashData(image.Bytes));
        Images.TryAdd(hash, image.Bytes);
        return image.ContentType + ":" + hash;
    }

    private ProfileAvatarContent? Image(string? reference)
    {
        if (reference is null) return null;
        var split = reference.IndexOf(':');
        if (split <= 0 || reference[..split] is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif") ||
            !Images.TryGetValue(reference[(split + 1)..], out var image) || image.Length == 0)
            throw new InvalidDataException("Missing profile image.");
        return new ProfileAvatarContent(reference[..split], image);
    }
}

/// <summary>Signals ownership or signing material that cannot be merged with this local identity.</summary>
public sealed class NetworkIdentityConflictException() : Exception("The saved profile identity does not match.");

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProfileLinkDto[]))]
[JsonSerializable(typeof(ProfileCropDto))]
internal sealed partial class NetworkFieldsJson : JsonSerializerContext;
