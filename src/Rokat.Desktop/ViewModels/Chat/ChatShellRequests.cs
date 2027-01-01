using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Identifies one live chat instance, including across reconnects with the same profile.</summary>
internal readonly record struct ChatMessageSource(TextContextKey Context, Guid NavigationToken);

/// <summary>Asks the shell to show a chat after it has validated a notification target.</summary>
internal sealed record ChatActivationRequested(ChatMessageSource Source, Guid ChannelId);

/// <summary>Asks the shell to open an AutoMod journal entry from the current chat.</summary>
internal sealed record OpenAutoModEventRequest(ChatMessageSource Source, Guid EventId);

/// <summary>Asks the shell to start an AutoMod keyword draft from the current chat.</summary>
internal sealed record OpenAutoModWordRequest(ChatMessageSource Source, string Text);

/// <summary>Signals a remote change to the active AutoMod workspace.</summary>
internal sealed record AutoModNoticeReceived(ChatMessageSource Source);

/// <summary>Invalidates moderation details when the chat loses access to a source.</summary>
internal sealed record AutoModSourceAccessInvalidated(ChatMessageSource Source);
