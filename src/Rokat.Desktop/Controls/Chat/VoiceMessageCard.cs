using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Adapts one authorized voice attachment to the shared single-active audio player.</summary>
public sealed class VoiceMessageCard : ContentControl
{
    public static readonly StyledProperty<FileAttachmentDto?> AttachmentProperty =
        AvaloniaProperty.Register<VoiceMessageCard, FileAttachmentDto?>(nameof(Attachment));

    public static readonly StyledProperty<Func<FileAttachmentDto, CancellationToken, Task<Stream>>?>
        OpenAttachmentProperty =
            AvaloniaProperty.Register<VoiceMessageCard, Func<FileAttachmentDto, CancellationToken, Task<Stream>>?>(
                nameof(OpenAttachment));

    public static readonly StyledProperty<bool> IsAccessAllowedProperty =
        AvaloniaProperty.Register<VoiceMessageCard, bool>(nameof(IsAccessAllowed));

    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<VoiceMessageCard, string>(nameof(Label), string.Empty);

    public static readonly StyledProperty<long> DurationMillisecondsProperty =
        AvaloniaProperty.Register<VoiceMessageCard, long>(nameof(DurationMilliseconds));

    private Files.FileVideoPlayerView? _player;

    public FileAttachmentDto? Attachment
    {
        get => GetValue(AttachmentProperty);
        set => SetValue(AttachmentProperty, value);
    }

    public Func<FileAttachmentDto, CancellationToken, Task<Stream>>? OpenAttachment
    {
        get => GetValue(OpenAttachmentProperty);
        set => SetValue(OpenAttachmentProperty, value);
    }

    public bool IsAccessAllowed
    {
        get => GetValue(IsAccessAllowedProperty);
        set => SetValue(IsAccessAllowedProperty, value);
    }

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public long DurationMilliseconds
    {
        get => GetValue(DurationMillisecondsProperty);
        set => SetValue(DurationMillisecondsProperty, value);
    }

    public VoiceMessageCard()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_player is null) return default;
        var width = Math.Min(Files.FileVideoPlayerView.CompactAudioWidth, availableSize.Width);
        var measured = base.MeasureOverride(new Size(width, availableSize.Height));
        return new Size(width, measured.Height);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AttachmentProperty && Attachment is null)
        {
            var previous = _player;
            _player = null;
            previous?.StopPlayback();
            Content = null;
            return;
        }

        if (_player is null)
        {
            if (Attachment is not { } attachment) return;
            var open = OpenAttachment;
            _player = new Files.FileVideoPlayerView
            {
                IsAudio = true,
                IsVoiceMessage = true,
                MaxWidth = 440,
                FileName = Label,
                DurationMilliseconds = DurationMilliseconds,
                FileSize = attachment.Size,
                IsAccessAllowed = IsAccessAllowed && !attachment.IsUnavailable,
                OpenSource = open is null ? null : token => open(attachment, token)
            };
            Content = _player;
            return;
        }

        if (change.Property == LabelProperty) _player.FileName = Label;
        if (change.Property == DurationMillisecondsProperty) _player.DurationMilliseconds = DurationMilliseconds;
        if (change.Property == IsAccessAllowedProperty || change.Property == AttachmentProperty)
            _player.IsAccessAllowed = IsAccessAllowed && Attachment is { IsUnavailable: false };
        if (change.Property != AttachmentProperty && change.Property != OpenAttachmentProperty) return;

        var current = Attachment;
        var openCurrent = OpenAttachment;
        _player.FileSize = current?.Size ?? 0;
        _player.OpenSource = current is null || openCurrent is null ? null : token => openCurrent(current, token);
    }
}
