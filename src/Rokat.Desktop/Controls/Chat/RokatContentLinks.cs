using Avalonia.Controls;
using Avalonia.VisualTree;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Labels content references and opens them through an existing Rokat session without an OS URI handler.</summary>
internal static class RokatContentLinks
{
    public static string? Label(string target)
    {
        if (!ContentLinkParser.TryParse(target, out var link) || link is null) return null;
        var topic = link.ForumId is not null;
        var name = string.IsNullOrWhiteSpace(link.Label)
            ? Strings.Get(topic ? "ContentLinkUnnamedTopic" : "ContentLinkUnnamedChannel")
            : link.Label;
        var key = link.IsVoiceChannel
            ? "ContentLinkVoiceChannel"
            : (topic, link.MessageId is not null) switch
            {
                (true, true) => "ContentLinkTopicMessage",
                (true, false) => "ContentLinkTopic",
                (false, true) => "ContentLinkMessage",
                _ => "ContentLinkChannel"
            };
        return string.Format(Strings.Culture, Strings.Get(key), name);
    }

    public static async Task OpenAsync(Control source, ContentLink link)
    {
        if (TopLevel.GetTopLevel(source)?.DataContext is ViewModels.Shell.MainWindowViewModel shell)
        {
            await shell.NavigateContentLinkAsync(link);
            return;
        }

        var chat = source.GetVisualAncestors().OfType<Control>()
            .Select(control => control.DataContext).OfType<ViewModels.Chat.TextChatViewModel>().FirstOrDefault();
        if (chat is not null) await chat.NavigateContentLinkAsync(link);
    }
}
