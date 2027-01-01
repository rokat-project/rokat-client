using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Captures the exact profile and server used by a channel editor outside the administration panel.</summary>
internal sealed record ProfileChannelEditorContext(
    ITextManagementApi Api,
    Uri Address,
    Func<string> ReadToken,
    ChannelPermission Permissions,
    ChannelSummary? Channel,
    IReadOnlyCollection<ChannelSummary> Channels,
    Guid UserId = default);
