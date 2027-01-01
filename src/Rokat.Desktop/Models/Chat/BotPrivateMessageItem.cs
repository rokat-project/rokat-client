namespace Rokat.Desktop.Models.Chat;

/// <summary>Binds a private bot message to its original author and audience without entering channel history.</summary>
public sealed record BotPrivateMessageItem(
    Guid InstallationId,
    Guid SourceId,
    long Version,
    BotMessageContentDto Message,
    string Author,
    string Visibility,
    ViewModels.Chat.TextChatViewModel Owner,
    IReadOnlyList<FileAttachmentDto>? Attachments = null);
