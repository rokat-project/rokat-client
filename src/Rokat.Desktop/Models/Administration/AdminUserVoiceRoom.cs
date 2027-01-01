using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Captures the server owner, room and exact connections represented by a participant context menu.</summary>
internal sealed record AdminUserVoiceRoom(
    ServerContextEntry Context,
    AdministrationClient? Owner,
    Guid UserId,
    string DisplayName,
    Guid ChannelId,
    string ChannelName,
    ChannelPermission Permissions,
    IReadOnlyList<VoiceParticipantResponse> Connections,
    IReadOnlyList<VoiceRestrictionResponse> Restrictions);
