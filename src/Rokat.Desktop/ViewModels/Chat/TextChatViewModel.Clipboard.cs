using System.Threading;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Exposes the current composer selection lifetime to asynchronous clipboard reads.</summary>
public sealed partial class TextChatViewModel
{
    internal CancellationToken ComposerSelectionLifetime => _historySelectionLifetime.Token;

    internal Task SelectClipboardAttachmentsAsync(IEnumerable<string> paths, Guid channelId, CancellationToken lifetime) =>
        SelectAttachmentsAsync(paths, channelId, lifetime, _historySelectionLifetime.Token);
}
