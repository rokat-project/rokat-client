using System.Runtime.CompilerServices;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Shares preview geometry across recycled controls and views for the same chat session.</summary>
internal static class ChatAttachmentLayouts
{
    private static readonly ConditionalWeakTable<TextChatViewModel, AttachmentPreviewLayouts> Scopes = new();

    internal static AttachmentPreviewLayouts? Get(TextChatViewModel? chat) =>
        chat is null || chat.LifetimeToken.IsCancellationRequested
            ? null
            : Scopes.GetValue(chat, static owner =>
            {
                var layouts = new AttachmentPreviewLayouts(owner.LifetimeToken);
                owner.DataCacheResetting += layouts.Clear;
                return layouts;
            });
}
