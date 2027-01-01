using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Displays a source-message reference in the channel's newest-first pinned list.</summary>
public sealed partial class PinnedMessageItem(
    PinnedMessageDto pin,
    Func<PinnedMessageDto, CancellationToken, Task> open,
    Func<CancellationToken> navigationToken,
    Func<PinnedMessageDto, Task> unpin,
    Func<bool> canUnpin) : ObservableObject
{
    public MessageDto Message => pin.Message;
    public string Author => pin.Message.AuthorDisplayName;

    public FileAttachmentDto? Thumbnail => !Message.IsDeleted
        ? Message.Attachments?.FirstOrDefault(file => !file.IsUnavailable && AttachmentImageInfo.IsImage(file))
        : null;

    public bool HasThumbnail => Thumbnail is not null;

    public TextValue Preview => pin.Message.Kind switch
    {
        MessageKind.Poll => TextValue.Raw("{0}: {1}", TextValue.Resource("PollLabel"),
            pin.Message.Poll?.Question ?? pin.Message.Content ?? string.Empty),
        MessageKind.Voice => pin.Message.Voice is { } voice
            ? TextValue.Format(TextValue.Resource("VoiceMessageDuration"),
                TimeSpan.FromMilliseconds(voice.DurationMilliseconds).ToString(@"m\:ss"))
            : TextValue.Resource("VoiceMessageLabel"),
        _ => TextValue.Raw("{0}", (pin.Message.UseMarkdown
            ? SafeMarkdownRenderer.ToPlainText(pin.Message.Content)
            : pin.Message.Content ?? string.Empty) is { Length: > 0 } text
            ? text
            : string.Join(", ", (pin.Message.Attachments ?? []).Select(file => file.FileName)))
    };

    public TextValue PinnedBy => TextValue.Format(TextValue.Resource("PinnedBy"), pin.PinnedByDisplayName,
        TextValue.Date(pin.PinnedAt.ToLocalTime(), "FullDateTimePattern"));

    public bool CanUnpin => canUnpin();

    public void RefreshPermissions()
    {
        OnPropertyChanged(nameof(CanUnpin));
    }

    [RelayCommand]
    private Task OpenAsync()
    {
        return open(pin, navigationToken());
    }

    [RelayCommand]
    private Task UnpinAsync()
    {
        return unpin(pin);
    }
}
