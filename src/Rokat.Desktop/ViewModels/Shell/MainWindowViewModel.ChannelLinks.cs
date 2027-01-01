using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Copies channel links for the active server context.</summary>
public sealed partial class MainWindowViewModel
{
    private Func<string, Task<bool>>? _channelLinkClipboardWriter;
    private long _channelLinkContextRevision;

    internal ChannelLinkCopyRequest? CreateChannelLinkCopyRequest(ChannelSummary? channel)
    {
        return channel is not null && ActiveContext is { IsConnected: true } context &&
               Chat is { } chat && chat.CanCopyChannelLink(channel)
            ? new ChannelLinkCopyRequest(context, chat, channel.Id, channel.Type, _channelLinkContextRevision)
            : null;
    }

    internal void SetChannelLinkClipboardWriter(Func<string, Task<bool>>? writer)
    {
        if (ReferenceEquals(_channelLinkClipboardWriter, writer)) return;
        _channelLinkClipboardWriter = writer;
        _channelLinkContextRevision++;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CopyChannelLinkAsync(object? parameter)
    {
        if (parameter is not ChannelLinkCopyRequest request ||
            _channelLinkClipboardWriter is not { } writeClipboard ||
            FindCurrentLinkChannel(request) is not { } channel || request.Chat.GetChannelLink(channel) is not { } link)
            return;

        try
        {
            await writeClipboard(link);
        }
        catch (Exception)
        {
            if (FindCurrentLinkChannel(request) is not null)
                request.Chat.ShowAttachmentError();
        }
    }

    private ChannelSummary? FindCurrentLinkChannel(ChannelLinkCopyRequest request)
    {
        if (_lifetime.IsCancellationRequested || request.ContextRevision != _channelLinkContextRevision ||
            !ReferenceEquals(ActiveContext, request.Context) ||
            !request.Context.IsConnected || !ReferenceEquals(Chat, request.Chat) ||
            request.Chat.ContextKey.InstanceId != request.Context.InstanceId ||
            request.Chat.ContextKey.ProfileId != request.Context.UserId)
            return null;

        var currentChannel = request.Chat.ServerChannels.FirstOrDefault(item =>
            item.Id == request.ChannelId && item.Type == request.ChannelType);
        return currentChannel is not null && request.Chat.CanCopyChannelLink(currentChannel) ? currentChannel : null;
    }
}

internal sealed record ChannelLinkCopyRequest(ServerContextEntry Context, TextChatViewModel Chat,
    Guid ChannelId, ChannelType ChannelType, long ContextRevision);
