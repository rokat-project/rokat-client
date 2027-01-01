using System.Text.Json.Serialization;

namespace Rokat.Desktop.Infrastructure.Storage;

/// <summary>Preserves the exact property names and order used for bot consent request fingerprints.</summary>
internal sealed record BotApprovalRequestFingerprint(Guid Id, long Version, string ManifestHash,
    [property: JsonPropertyName("permissions")] string[] Permissions,
    [property: JsonPropertyName("channels")] Guid[] Channels,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("commandNamespace")] string CommandNamespace,
    [property: JsonPropertyName("manageableRoleIds")] Guid[] ManageableRoleIds);

/// <summary>Represents a bot installation mutation identity in its stable JSON fingerprint shape.</summary>
internal sealed record BotInstallationVersionFingerprint(Guid Id, long Version);

/// <summary>Represents the local bot profile fields used to retain an idempotent request identity.</summary>
internal sealed record BotLocalProfileFingerprint(Guid Id, long ProfileVersion,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("commandNamespace")] string CommandNamespace);

/// <summary>Represents bot permission grants using the same property names as the prior anonymous fingerprint.</summary>
internal sealed record BotAccessFingerprint(Guid Id, long Version,
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("permissions")] string[] Permissions,
    [property: JsonPropertyName("channels")] Guid[] Channels,
    [property: JsonPropertyName("manageableRoleIds")] Guid[] ManageableRoleIds);

/// <summary>Captures webhook avatar edits for stable retry request identities.</summary>
internal sealed record BotWebhookAvatarFingerprint(Guid Id, long ProfileVersion,
    [property: JsonPropertyName("digest")] string Digest,
    [property: JsonPropertyName("crop")] ProfileCropDto? Crop,
    [property: JsonPropertyName("remove")] bool Remove);

/// <summary>Captures webhook settings in the stable retry fingerprint property order.</summary>
internal sealed record BotWebhookUpdateFingerprint(Guid Id, long Version, string WebhookName, bool WebhookEnabled,
    bool WebhookAllowFiles, bool WebhookAllowRichContent, bool WebhookAllowMentions);

/// <summary>Captures webhook creation fields in the stable retry fingerprint property order.</summary>
internal sealed record BotWebhookCreateFingerprint(Guid Id, string WebhookName, bool WebhookAllowFiles,
    bool WebhookAllowRichContent, bool WebhookAllowMentions);

/// <summary>Captures a native bot form presentation without relying on anonymous runtime serialization.</summary>
internal sealed record BotInputPresentationFingerprint(BotFormDto? Form, BotPromptDto? Prompt);

/// <summary>Captures the command and channel fields that determine a native bot command form.</summary>
internal sealed record BotCommandFieldsFingerprint(Guid InstallationId, string Key,
    IReadOnlyList<BotCommandParameterDto>? Parameters, Guid Id);

/// <summary>Captures poll content and reply target for stable retry identity.</summary>
internal sealed record PollSubmissionFingerprint([property: JsonPropertyName("input")] PollInput Input, Guid? Reply);
