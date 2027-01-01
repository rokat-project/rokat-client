using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Notifications;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.SingleInstance;

namespace Rokat.Desktop.Infrastructure.Storage;

/// <summary>Provides generated JSON metadata for local desktop state without reflection-based serialization.</summary>
[JsonSerializable(typeof(DesktopShellPreferences))]
[JsonSerializable(typeof(UpdatePreferences))]
[JsonSerializable(typeof(DesktopNotificationPreferences))]
[JsonSerializable(typeof(OnboardingState))]
[JsonSerializable(typeof(DesktopLocalProfileData))]
[JsonSerializable(typeof(ScreenStreamPreferences))]
[JsonSerializable(typeof(GameOverlayPreferences))]
[JsonSerializable(typeof(DesktopAudioPreferences))]
[JsonSerializable(typeof(DesktopShortcutPreferences))]
[JsonSerializable(typeof(Dictionary<string, float>))]
[JsonSerializable(typeof(SavedFileUpload[]))]
[JsonSerializable(typeof(DesktopActivation))]
[JsonSerializable(typeof(BotCommandCatalogEntryDto[]))]
[JsonSerializable(typeof(BotCommandDefinitionDto))]
[JsonSerializable(typeof(BotFormDto))]
[JsonSerializable(typeof(BotPromptDto))]
[JsonSerializable(typeof(BotApprovalRequestFingerprint))]
[JsonSerializable(typeof(BotInstallationVersionFingerprint))]
[JsonSerializable(typeof(BotLocalProfileFingerprint))]
[JsonSerializable(typeof(BotAccessFingerprint))]
[JsonSerializable(typeof(BotWebhookAvatarFingerprint))]
[JsonSerializable(typeof(BotWebhookUpdateFingerprint))]
[JsonSerializable(typeof(BotWebhookCreateFingerprint))]
[JsonSerializable(typeof(BotInputPresentationFingerprint))]
[JsonSerializable(typeof(BotCommandFieldsFingerprint))]
[JsonSerializable(typeof(PollSubmissionFingerprint))]
[JsonSerializable(typeof(ServerMetricsPageResponse))]
[JsonSerializable(typeof(AutoModEventDto))]
[JsonSerializable(typeof(AutoModRuleWriteRequest))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonElement[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
internal partial class RokatDesktopJsonContext : JsonSerializerContext;
