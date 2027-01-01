using System.ComponentModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Rokat.Desktop.Infrastructure.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.Views.Files;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Renders only typed bot cards and controls, using ordinary Markdown and file viewers with addressed action requests.</summary>
public sealed class BotMessageView : UserControl
{
    public static readonly StyledProperty<BotMessageContentDto?> MessageProperty =
        AvaloniaProperty.Register<BotMessageView, BotMessageContentDto?>(nameof(Message));

    public static readonly StyledProperty<ViewModels.Chat.TextChatViewModel?> OwnerProperty =
        AvaloniaProperty.Register<BotMessageView, ViewModels.Chat.TextChatViewModel?>(nameof(Owner));

    public static readonly StyledProperty<Guid> ChannelIdProperty =
        AvaloniaProperty.Register<BotMessageView, Guid>(nameof(ChannelId));

    public static readonly StyledProperty<Guid> InstallationIdProperty =
        AvaloniaProperty.Register<BotMessageView, Guid>(nameof(InstallationId));

    public static readonly StyledProperty<Guid> SourceIdProperty =
        AvaloniaProperty.Register<BotMessageView, Guid>(nameof(SourceId));

    public static readonly StyledProperty<long?> SourceVersionProperty =
        AvaloniaProperty.Register<BotMessageView, long?>(nameof(SourceVersion));

    public long? SourceVersion
    {
        get => GetValue(SourceVersionProperty);
        set => SetValue(SourceVersionProperty, value);
    }

    public static readonly StyledProperty<IReadOnlyList<FileAttachmentDto>?> AttachmentsProperty =
        AvaloniaProperty.Register<BotMessageView, IReadOnlyList<FileAttachmentDto>?>(nameof(Attachments));

    public static readonly StyledProperty<bool> RenderTextProperty =
        AvaloniaProperty.Register<BotMessageView, bool>(nameof(RenderText), true);

    public static readonly StyledProperty<bool> RenderAttachmentsProperty =
        AvaloniaProperty.Register<BotMessageView, bool>(nameof(RenderAttachments), true);

    public static readonly StyledProperty<bool> PrivateMessageProperty =
        AvaloniaProperty.Register<BotMessageView, bool>(nameof(PrivateMessage));

    public static readonly StyledProperty<IReadOnlyList<ProfileMention>?> ProfileMentionsProperty =
        AvaloniaProperty.Register<BotMessageView, IReadOnlyList<ProfileMention>?>(nameof(ProfileMentions));

    public IReadOnlyList<ProfileMention>? ProfileMentions
    {
        get => GetValue(ProfileMentionsProperty);
        set => SetValue(ProfileMentionsProperty, value);
    }

    public bool PrivateMessage
    {
        get => GetValue(PrivateMessageProperty);
        set => SetValue(PrivateMessageProperty, value);
    }

    private CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _contentLifetime = new();
    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly DispatcherTimer _expirationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<Action> _availabilityUpdates = [];
    private readonly List<BotInputFieldItem> _resourceFields = [];
    private ViewModels.Chat.TextChatViewModel? _observedOwner;
    private AttachmentPreviewLayouts? _previewLayouts;
    private ViewModels.Chat.TextChatViewModel? _availabilityOwner;
    private Guid _availabilityChannel;
    private Window? _window;
    private Visual[]? _availabilityAncestors;
    private bool _availabilityRefreshQueued;
    private ImageViewer? _botImageViewer;
    private bool _attached;
    private bool _contentDirty = true;
    private bool _rebuildQueued;
    private long _contentRevision;
    private long _rebuildGeneration;
    private string? _renderedCulture;
    private readonly List<SafeMarkdownView> _mentionViews = [];
    private string? _mentionSource;

    public BotMessageContentDto? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public ViewModels.Chat.TextChatViewModel? Owner
    {
        get => GetValue(OwnerProperty);
        set => SetValue(OwnerProperty, value);
    }

    public Guid ChannelId
    {
        get => GetValue(ChannelIdProperty);
        set => SetValue(ChannelIdProperty, value);
    }

    public Guid InstallationId
    {
        get => GetValue(InstallationIdProperty);
        set => SetValue(InstallationIdProperty, value);
    }

    public Guid SourceId
    {
        get => GetValue(SourceIdProperty);
        set => SetValue(SourceIdProperty, value);
    }

    public IReadOnlyList<FileAttachmentDto>? Attachments
    {
        get => GetValue(AttachmentsProperty);
        set => SetValue(AttachmentsProperty, value);
    }

    public bool RenderText
    {
        get => GetValue(RenderTextProperty);
        set => SetValue(RenderTextProperty, value);
    }

    public bool RenderAttachments
    {
        get => GetValue(RenderAttachmentsProperty);
        set => SetValue(RenderAttachmentsProperty, value);
    }

    public BotMessageView()
    {
        _body.Bind(StackPanel.SpacingProperty, this.GetResourceObservable("RokatUiSpacing"));
        Content = _body;
        DataContextChanged += (_, _) => UpdateProfileMentions();
        _expirationTimer.Tick += (_, _) => RefreshAvailability();
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_lifetime.IsCancellationRequested)
            {
                _lifetime.Dispose();
                _lifetime = new CancellationTokenSource();
            }

            Strings.CultureMessenger.Register<BotMessageView, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.OnCultureChanged());
            UiMotion.AnimationSettingsChanged += RefreshAvailability;
            ObserveOwner();
            ResetContentLifetime();
            UpdateExpirationTimer();
            if (_renderedCulture != Strings.Culture.Name) _contentDirty = true;
            if (_contentDirty) EnsureContentBuilt();
            else
                RefreshAvailability();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            _window = null;
            _expirationTimer.Stop();
            foreach (var field in _resourceFields) field.Dispose();
            _resourceFields.Clear();
            _contentDirty = true;
            _rebuildGeneration++;
            _rebuildQueued = false;
            _lifetime.Cancel();
            _contentLifetime.Cancel();
            _botImageViewer?.Close();
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            UiMotion.AnimationSettingsChanged -= RefreshAvailability;
            ObserveOwner();
        };
    }

    private void OnCultureChanged()
    {
        RequestRebuild();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OwnerProperty)
        {
            _previewLayouts = ChatAttachmentLayouts.Get(Owner);
            ObserveOwner();
        }
        if (change.Property == ChannelIdProperty) UpdateAvailabilityDemand();
        if (change.Property == ProfileMentionsProperty || change.Property == PrivateMessageProperty)
            UpdateProfileMentions();
        if (change.Property == MessageProperty || change.Property == OwnerProperty ||
            change.Property == AttachmentsProperty ||
            change.Property == SourceIdProperty || change.Property == SourceVersionProperty ||
            change.Property == InstallationIdProperty ||
            change.Property == RenderTextProperty || change.Property == RenderAttachmentsProperty ||
            change.Property == PrivateMessageProperty) RequestRebuild();
    }

    private void EnsureContentBuilt()
    {
        if (!_attached || !_contentDirty) return;
        _contentDirty = false;
        Rebuild();
    }

    private void RequestRebuild()
    {
        _contentDirty = true;
        _contentLifetime.Cancel();
        if (!_attached || _rebuildQueued) return;
        _rebuildQueued = true;
        var generation = _rebuildGeneration;
        // Keep existing geometry until settled bindings can replace it outside the layout pass.
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _rebuildGeneration) return;
            _rebuildQueued = false;
            EnsureContentBuilt();
        }, DispatcherPriority.Send);
    }

    private void ResetContentLifetime()
    {
        _contentLifetime.Cancel();
        _contentLifetime.Dispose();
        _contentLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    private bool IsCurrentContent(long revision)
    {
        return _attached && !_contentDirty && revision == _contentRevision;
    }

    private void RefreshAvailability()
    {
        foreach (var update in _availabilityUpdates) update();
        UpdateExpirationTimer();
    }

    private bool HasExpired(BotComponentDto component)
    {
        var now = Owner?.BotServerNow ?? DateTimeOffset.UtcNow;
        return (Message?.ExpiresAt is { } messageExpiry && now >= messageExpiry) ||
               (component.ExpiresAt is { } componentExpiry && now >= componentExpiry);
    }

    private void UpdateExpirationTimer()
    {
        var now = Owner?.BotServerNow ?? DateTimeOffset.UtcNow;
        var expirations = (Message?.Components ?? []).SelectMany(row => row.Components)
            .Select(component => component.ExpiresAt).Append(Message?.ExpiresAt);
        if (_attached && expirations.Any(expiry => expiry > now)) _expirationTimer.Start();
        else _expirationTimer.Stop();
    }

    private void ObserveOwner()
    {
        var owner = _attached ? Owner : null;
        if (!ReferenceEquals(_observedOwner, owner))
        {
            if (_observedOwner is not null) _observedOwner.PropertyChanged -= OnOwnerChanged;
            _observedOwner = owner;
            if (owner is not null) owner.PropertyChanged += OnOwnerChanged;
        }

        UpdateAvailabilityDemand();
    }

    private bool HasCallbackSource => InstallationId != Guid.Empty && SourceId != Guid.Empty && SourceVersion is > 0;

    private void UpdateAvailabilityDemand()
    {
        var channel = ChannelId;
        var hasControls = _observedOwner is not null && _window is not null && channel != Guid.Empty && HasCallbackSource &&
                          Message?.Components?.Any(row => row.Components.Any(component => component.Style != "link")) ==
                          true;
        ObserveAvailabilityVisibility(hasControls);
        var owner = hasControls && IsEffectivelyVisible &&
                    _window is { IsVisible: true, WindowState: not WindowState.Minimized }
            ? _observedOwner
            : null;
        if (ReferenceEquals(_availabilityOwner, owner) && _availabilityChannel == channel) return;
        _availabilityOwner?.SetBotAvailabilityDemand(_availabilityChannel, false);
        _availabilityOwner = owner;
        _availabilityChannel = channel;
        owner?.SetBotAvailabilityDemand(channel, true);
    }

    private void ObserveAvailabilityVisibility(bool observe)
    {
        switch (observe, _availabilityAncestors)
        {
            case (true, null):
                _availabilityAncestors = [.. this.GetSelfAndVisualAncestors()];
                foreach (var visual in _availabilityAncestors) visual.PropertyChanged += OnAvailabilityVisibilityChanged;
                break;
            case (false, { } previous):
                foreach (var visual in previous) visual.PropertyChanged -= OnAvailabilityVisibilityChanged;
                _availabilityAncestors = null;
                break;
        }
    }

    private void OnAvailabilityVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Window.WindowStateProperty)
        {
            UpdateAvailabilityDemand();
            return;
        }

        if (args.Property != IsVisibleProperty || _availabilityRefreshQueued) return;
        _availabilityRefreshQueued = true;
        // Avalonia propagates effective visibility after the ancestor's property notification.
        Dispatcher.UIThread.Post(() =>
        {
            _availabilityRefreshQueued = false;
            UpdateAvailabilityDemand();
        }, DispatcherPriority.Loaded);
    }

    private void OnOwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModels.Chat.TextChatViewModel.BotControlsGeneration)
            or nameof(ViewModels.Chat.TextChatViewModel.CanUseBotCommands)
            or nameof(ViewModels.Chat.TextChatViewModel.CanDownloadAttachments)
            or nameof(ViewModels.Chat.TextChatViewModel.IsBotSurfaceReadable)) RefreshAvailability();
    }

    private void Rebuild()
    {
        ResetContentLifetime();
        _contentRevision++;
        _renderedCulture = Strings.Culture.Name;
        _botImageViewer?.Close();
        _availabilityUpdates.Clear();
        foreach (var field in _resourceFields) field.Dispose();
        _resourceFields.Clear();
        _body.Children.Clear();
        _mentionViews.Clear();
        _mentionSource = null;
        UpdateAvailabilityDemand();
        if (Message is not { } message) return;
        // Match the server summary order exactly, including the fields rendered without Markdown.
        var summary = new StringBuilder();
        int Consume(string? part)
        {
            if (string.IsNullOrWhiteSpace(part)) return -1;
            if (summary.Length > 0) summary.Append('\n');
            var start = summary.Length;
            summary.Append(part);
            return start;
        }

        UpdateExpirationTimer();
        var textOffset = Consume(message.Text);
        if (RenderText && !string.IsNullOrEmpty(message.Text))
            _body.Children.Add(Markdown(message.Text, message.UseMarkdown, textOffset));
        foreach (var card in message.Cards ?? [])
        {
            var content = new StackPanel();
            content.Bind(StackPanel.SpacingProperty, this.GetResourceObservable("RokatUiSpacing"));
            if (!string.IsNullOrEmpty(card.Title)) content.Children.Add(CardLabel(card.Title, Consume(card.Title)));
            var descriptionOffset = Consume(card.Description);
            if (!string.IsNullOrEmpty(card.Description))
                content.Children.Add(Markdown(card.Description, message.UseMarkdown, descriptionOffset));
            if (card.ThumbnailFileId is { } thumbnail) content.Children.Add(File(thumbnail, true));
            var fields = CardFields();
            foreach (var field in card.Fields ?? [])
            {
                var group = new StackPanel
                {
                    Spacing = 4,
                    Margin = new Thickness(0, 0, 12, 8),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                group.Children.Add(CardLabel(field.Name, Consume(field.Name)));
                group.Children.Add(Markdown(field.Value, message.UseMarkdown, Consume(field.Value)));
                if (field.Inline)
                {
                    group.MinWidth = 120;
                    fields.Children.Add(group);
                }
                else
                {
                    if (fields.Children.Count > 0)
                    {
                        content.Children.Add(fields);
                        fields = CardFields();
                    }

                    content.Children.Add(group);
                }
            }

            if (fields.Children.Count > 0) content.Children.Add(fields);
            if (card.ImageFileId is { } image) content.Children.Add(File(image, false));
            if (!string.IsNullOrEmpty(card.Footer))
                content.Children.Add(CardLabel(card.Footer, Consume(card.Footer), muted: true));

            var frame = new Border
            { Child = content, BorderThickness = new Thickness(1) };
            frame.Bind(Decorator.PaddingProperty, frame.GetResourceObservable("RokatSettingsCardPadding"));
            frame.Bind(BackgroundProperty, frame.GetResourceObservable("RokatSurfaceBrush"));
            frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("RokatBorderBrush"));
            frame.Bind(Border.CornerRadiusProperty, frame.GetResourceObservable("ControlCornerRadius"));
            var border = new Border
            {
                Child = frame,
                BorderThickness = new Thickness(3, 0, 0, 0),
                MaxWidth = 520,
                HorizontalAlignment = HorizontalAlignment.Left,
                BorderBrush = card.Color is { } color && Color.TryParse(color, out var accent)
                    ? new SolidColorBrush(accent)
                    : null
            };
            border.Bind(BackgroundProperty, border.GetResourceObservable("RokatSurfaceBrush"));
            if (border.BorderBrush is null)
                border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("RokatBorderBrush"));
            border.Bind(Border.CornerRadiusProperty, border.GetResourceObservable("ControlCornerRadius"));
            _body.Children.Add(border);
        }

        foreach (var row in message.Components ?? [])
        {
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var component in row.Components)
            {
                Consume(component.Label);
                panel.Children.Add(component.Type switch
                {
                    "button" => Button(component),
                    "select" => Select(component),
                    "user_select" or "role_select" or "channel_select" => ResourceSelect(component),
                    _ => Hint(Strings.Get("BotComponentUnavailable"))
                });
            }
            _body.Children.Add(panel);
        }

        _mentionSource = summary.ToString();
        UpdateProfileMentions();
        if (!RenderAttachments) return;
        foreach (var file in (Attachments ?? []).Where(file =>
                     !(message.Cards ?? []).Any(card =>
                         card.ImageFileId == file.FileId || card.ThumbnailFileId == file.FileId)))
            _body.Children.Add(File(file.FileId, false));
    }

    private void UpdateProfileMentions()
    {
        var valid = !PrivateMessage && _mentionSource is not null &&
                    DataContext is ChatMessageItem row && row.Message.Content == _mentionSource;
        foreach (var view in _mentionViews)
            view.ProfileMentions = valid ? ProfileMentions : null;
    }

    private Control CardLabel(string content, int offset, bool muted = false)
    {
        if (PrivateMessage || offset < 0 || !content.Contains('@'))
            return muted ? Hint(content) : Text(content, true);

        var view = Markdown(content, false, offset, isLabel: true);
        if (muted)
        {
            view.Bind(FontSizeProperty, view.GetResourceObservable("RokatChatSmallFontSize"));
            view.Bind(ForegroundProperty, view.GetResourceObservable("RokatMutedBrush"));
        }
        else view.FontWeight = FontWeight.SemiBold;
        return view;
    }

    private SafeMarkdownView Markdown(string content, bool useMarkdown, int offset, bool isLabel = false)
    {
        var view = new SafeMarkdownView
        {
            Markdown = content,
            UseMarkdown = useMarkdown,
            ServerEmojis = Owner?.ServerEmojis,
            ProfileMentionOffset = Math.Max(0, offset),
            IsPlainLabel = isLabel
        };
        if (offset >= 0 && content.Contains('@')) _mentionViews.Add(view);
        return view;
    }

    private static BotCardFieldsPanel CardFields()
    {
        return new BotCardFieldsPanel();
    }

    private static TextBlock Text(string value, bool bold = false)
    {
        var text = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal
        };
        text.Bind(TextBlock.FontSizeProperty, text.GetResourceObservable("RokatChatFontSize"));
        text.Bind(TextBlock.LineHeightProperty, text.GetResourceObservable("RokatChatLineHeight"));
        return text;
    }

    private static TextBlock Hint(string value)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.FontSizeProperty, text.GetResourceObservable("RokatChatSmallFontSize"));
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("RokatMutedBrush"));
        return text;
    }

    private Control File(Guid id, bool thumbnail)
    {
        var attachment = Attachments?.FirstOrDefault(file => file.FileId == id);
        if (attachment is null) return Text(Strings.Get("AttachmentRemoved"));
        var revision = _contentRevision;
        var sourceId = SourceId;
        var privateResult = PrivateMessage;
        var card = new AttachmentCard
        {
            Attachment = attachment,
            IsThumbnail = thumbnail,
            IsAccessAllowed = Owner?.CanDownloadAttachments == true,
            PreviewLayouts = _previewLayouts,
            PreviewLabel = Strings.Get("ViewImage"),
            UnavailableLabel = Strings.Get("AttachmentRemoved"),
            DownloadLabel = Strings.Get("UiDownload")
        };
        if (Owner is { } owner)
        {
            if (PrivateMessage)
            {
                card.ReadImage = (file, preview, ct, size) =>
                    owner.ReadBotMessageImageAsync(sourceId, file, preview, ct, size);
                card.ReadVideo = (file, ct) => owner.OpenBotMessageVideoAsync(sourceId, file, ct);
                card.ReadAudio = (file, ct) => owner.ReadBotMessageAudioAsync(sourceId, file, ct);
                card.ReadContent = (file, lines, destination, ct) =>
                    owner.ReadBotMessageContentAsync(sourceId, file, lines, destination, ct);
            }
            else
            {
                card.ReadImage = owner.ReadAttachmentImage;
                card.ReadVideo = owner.ReadAttachmentVideo;
                card.ReadAudio = owner.ReadAttachmentAudio;
                card.ReadContent = owner.ReadAttachmentContent;
            }
        }

        _availabilityUpdates.Add(() =>
            card.IsAccessAllowed = IsCurrentContent(revision) && Owner?.CanDownloadAttachments == true);
        card.DownloadRequested += async (_, args) =>
        {
            if (!IsCurrentContent(revision)) return;
            var token = _contentLifetime.Token;
            try
            {
                if (this.FindAncestorOfType<Views.Chat.TextChatView>() is { } view)
                    await view.DownloadBotFileAsync(args.Attachment, privateResult ? sourceId : null, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!token.IsCancellationRequested && IsCurrentContent(revision) && Owner is { } model)
                    model.ShowAttachmentError();
            }
        };
        card.PreviewRequested += (_, args) =>
        {
            if (IsCurrentContent(revision)) OpenImages(card, args.Attachment);
        };
        return card;
    }

    internal void OpenImages(AttachmentCard card, FileAttachmentDto attachment)
    {
        if (TopLevel.GetTopLevel(this) is not Window window || OverlayLayer.GetOverlayLayer(this) is not { } layer ||
            Owner is not { } owner || card.ReadImage is not { } read ||
            this.FindAncestorOfType<Views.Chat.TextChatView>() is not { } view) return;
        var images = (Attachments ?? []).Where(file => !file.IsUnavailable && AttachmentImageInfo.IsImage(file))
            .ToArray();
        var sourceId = SourceId;
        var privateResult = PrivateMessage;
        var index = Array.FindIndex(images, file => file.FileId == attachment.FileId);
        if (index < 0) return;
        _botImageViewer?.Close();
        var viewer = _botImageViewer = new ImageViewer
        { Width = window.ClientSize.Width, Height = window.ClientSize.Height };
        viewer.Closed += (_, _) =>
        {
            layer.Children.Remove(viewer);
            if (ReferenceEquals(_botImageViewer, viewer)) _botImageViewer = null;
            card.Focus();
        };
        layer.Children.Add(viewer);
        viewer.Open(images, index, read,
            (file, _) => view.DownloadBotFileAsync(file, privateResult ? sourceId : null, CancellationToken.None), card.PreviewSurface,
            card.AcquirePreview());
        viewer.SetDownloadProgress(owner.Downloads);
        viewer.Focus();
    }

    private bool IsAvailable(BotComponentDto component, long revision)
    {
        return IsCurrentContent(revision) &&
               !component.Disabled && !HasExpired(component) &&
               Owner?.IsBotSurfaceReadable == true &&
               (component.Style == "link" || HasCallbackSource && Owner.CanUseBotComponent(InstallationId));
    }

    private StackPanel Button(BotComponentDto component)
    {
        var revision = _contentRevision;
        var owner = Owner;
        var installationId = InstallationId;
        var sourceId = SourceId;
        var sourceVersion = SourceVersion;
        var group = ComponentGroup();
        var (button, showBusy) = ActionButton(component.Label, component.Style switch
        {
            "link" => LucideIconKind.ExternalLink,
            "danger" => LucideIconKind.TriangleExclamationPoint,
            _ => LucideIconKind.Send
        }, component.Style != "link");
        switch (component.Style)
        {
            case "primary":
                button.Classes.Add("accent");
                break;
            case "danger":
                button.Classes.Add("danger");
                break;
        }
        var error = new StatusCard { IsError = true };
        var confirm = false;
        var busy = false;
        var activeToken = CancellationToken.None;
        var unavailable = Hint(Strings.Get(component.Disabled ? "BotComponentDisabled" : "BotComponentUnavailable"));
        var confirmation = new StackPanel();
        confirmation.Bind(StackPanel.SpacingProperty, this.GetResourceObservable("RokatUiSpacing"));
        var warning = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        var warningIcon = new LucideIcon { Kind = LucideIconKind.TriangleExclamationPoint, Size = 16 };
        warningIcon.Bind(ForegroundProperty, this.GetResourceObservable("RokatWarningBrush"));
        warning.Children.Add(warningIcon);
        var explanation = Hint(Strings.Get("BotConfirmAction") + " «" + component.Label + "»");
        Grid.SetColumn(explanation, 1);
        warning.Children.Add(explanation);
        confirmation.Children.Add(warning);
        var confirmActions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var (confirmButton, _) = ActionButton(Strings.Get("UiConfirm"), LucideIconKind.Check, false);
        confirmButton.Classes.Add("danger");
        var cancel = new Button
        {
            Classes = { "quiet", "iconButton" },
            Content = new LucideIcon { Kind = LucideIconKind.X, Size = 16 }
        };
        ToolTip.SetTip(cancel, Strings.Get("Cancel"));
        Grid.SetColumn(cancel, 1);
        confirmActions.Children.Add(confirmButton);
        confirmActions.Children.Add(cancel);
        confirmation.Children.Add(confirmActions);
        UiMotion.SetEffect(confirmation, MotionEffect.Fade);
        UiMotion.SetIsShown(confirmation, false);
        cancel.Click += (_, _) => CancelConfirmation();
        group.KeyDown += (_, args) =>
        {
            if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) || !confirm)
                return;
            CancelConfirmation();
            args.Handled = true;
        };
        _availabilityUpdates.Add(UpdateAvailability);
        UpdateAvailability();
        button.Click += async (_, _) =>
        {
            if (busy || !IsAvailable(component, revision)) return;
            switch (component.Style)
            {
                case "link":
                    {
                        try
                        {
                            if (!SafeMarkdownRenderer.IsSafeLink(component.Url ?? "", out var url) ||
                                url is not { Scheme: "http" or "https", UserInfo.Length: 0 } ||
                                TopLevel.GetTopLevel(this) is not { } top || !await top.Launcher.LaunchUriAsync(url))
                                ShowError(error, Strings.Get("BotLinkOpenFailed"));
                        }
                        catch
                        {
                            if (IsCurrentContent(revision)) ShowError(error, Strings.Get("BotLinkOpenFailed"));
                        }

                        return;
                    }
                case "danger":
                    confirm = true;
                    UpdateAvailability();
                    confirmButton.Focus();
                    return;
            }

            await InvokeAsync();
        };
        confirmButton.Click += async (_, _) =>
        {
            if (confirm && !busy && IsAvailable(component, revision)) await InvokeAsync();
        };
        group.Children.Add(button);
        group.Children.Add(confirmation);
        group.Children.Add(new StatusStack { Children = { error } });
        group.Children.Add(unavailable);
        return group;

        async Task InvokeAsync()
        {
            var token = activeToken = _contentLifetime.Token;
            busy = true;
            confirm = false;
            UpdateAvailability();
            error.Text = null;
            try
            {
                await owner!.InvokeBotComponentAsync(installationId, sourceId, component, null,
                    token, sourceVersion);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!token.IsCancellationRequested && IsCurrentContent(revision) && activeToken == token)
                    ShowError(error, Strings.Get("BotComponentFailed"));
            }
            finally
            {
                if (activeToken == token)
                {
                    busy = false;
                    UpdateAvailability();
                }
            }
        }

        void CancelConfirmation()
        {
            confirm = false;
            UpdateAvailability();
            button.Focus();
        }

        void UpdateAvailability()
        {
            if (busy && activeToken.IsCancellationRequested)
            {
                busy = false;
                activeToken = CancellationToken.None;
                confirm = false;
            }

            var available = IsAvailable(component, revision);
            if (!available) confirm = false;
            button.IsEnabled = !busy && !confirm && available;
            confirmButton.IsEnabled = cancel.IsEnabled = !busy && available;
            unavailable.Text = Strings.Get(HasExpired(component) ? "BotComponentExpired" :
                component.Disabled ? "BotComponentDisabled" : "BotComponentUnavailable");
            unavailable.IsVisible = !available;
            showBusy(busy);
            UiMotion.SetIsShown(confirmation, confirm);
        }
    }

    private Control ResourceSelect(BotComponentDto component)
    {
        if (Owner is not { } owner) return Hint(Strings.Get("BotComponentUnavailable"));
        var field = owner.CreateBotComponentSelection(InstallationId, SourceId, component);
        _resourceFields.Add(field);
        var revision = _contentRevision;
        var installationId = InstallationId;
        var sourceId = SourceId;
        var sourceVersion = SourceVersion;
        var group = ComponentGroup();
        group.MaxWidth = 360;
        group.Children.Add(new BotInputFieldView { Field = field });
        var (apply, showBusy) = ActionButton(Strings.Get("UiChoose"), LucideIconKind.Send);
        var unavailable = Hint(Strings.Get("BotComponentUnavailable"));
        var busy = false;
        group.Children.Add(apply);
        group.Children.Add(unavailable);

        _availabilityUpdates.Add(Update);
        Update();
        apply.Click += async (_, _) =>
        {
            if (busy || !IsAvailable(component, revision) || !field.TryRead(out var selected)) return;
            var values = selected is { ValueKind: System.Text.Json.JsonValueKind.Array } selection
                ? selection.EnumerateArray().Select(value => value.GetString()!).ToArray()
                : [];
            busy = true;
            Update();
            try
            {
                await owner.InvokeBotComponentAsync(installationId, sourceId, component, values, _contentLifetime.Token,
                    sourceVersion);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (IsCurrentContent(revision)) field.SetError(Strings.Get("BotComponentFailed"));
            }
            finally
            {
                busy = false;
                if (IsCurrentContent(revision)) Update();
            }
        };
        return group;

        void Update()
        {
            var available = IsAvailable(component, revision);
            field.Enabled = !busy && available;
            apply.IsEnabled = !busy && available;
            unavailable.Text = Strings.Get(HasExpired(component) ? "BotComponentExpired" : "BotComponentUnavailable");
            unavailable.IsVisible = !available;
            showBusy(busy);
        }
    }

    private StackPanel Select(BotComponentDto component)
    {
        var revision = _contentRevision;
        var owner = Owner;
        var installationId = InstallationId;
        var sourceId = SourceId;
        var sourceVersion = SourceVersion;
        var group = ComponentGroup();
        group.HorizontalAlignment = HorizontalAlignment.Left;
        group.MaxWidth = 360;
        group.Children.Add(Text(component.Label, true));
        var singleRequired = component is { MinValues: 1, MaxValues: 1 };
        string SelectionLimitText() => string.Format(Strings.Culture, Strings.Get("BotSelectLimitHint"),
            component.MinValues, component.MaxValues);
        if (!singleRequired) group.Children.Add(Hint(SelectionLimitText()));
        var search = new TextBox { PlaceholderText = Strings.Get("BotInputSearch") };
        var choices = (component.Options ?? []).Select(option => new BotSelectChoice(option.Label, option.Value))
            .ToArray();
        search.IsVisible = choices.Length > 7;
        var list = new ListBox
        {
            MaxHeight = 180,
            SelectionMode = component.MaxValues > 1
                ? SelectionMode.Multiple | SelectionMode.Toggle
                : SelectionMode.Single,
            // A recycled presenter asks for an empty template while its previous item is detached.
            ItemTemplate = new FuncDataTemplate<BotSelectChoice?>((choice, _) =>
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
                var unselected = new LucideIcon
                {
                    Kind = component.MaxValues > 1 ? LucideIconKind.Square : LucideIconKind.Circle,
                    Size = 16,
                    Classes = { "botChoiceUnselected" },
                    VerticalAlignment = VerticalAlignment.Center
                };
                var selectedIcon = new LucideIcon
                {
                    Kind = component.MaxValues > 1 ? LucideIconKind.SquareCheck : LucideIconKind.CircleDot,
                    Size = 16,
                    Classes = { "botChoiceSelected" },
                    VerticalAlignment = VerticalAlignment.Center
                };
                var label = Text(choice?.Name ?? "");
                Grid.SetColumn(label, 1);
                row.Children.Add(unselected);
                row.Children.Add(selectedIcon);
                row.Children.Add(label);
                return row;
            }),
            Classes = { "botOptions" },
            ItemsSource = choices
        };
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var updatingFilter = false;
        var selectionCount = Hint("");
        selectionCount.IsVisible = component.MaxValues > 1;
        var empty = Hint(Strings.Get("BotInputNoOptions"));
        empty.IsVisible = choices.Length == 0;
        var unavailable = Hint(Strings.Get(component.Disabled ? "BotComponentDisabled" : "BotComponentUnavailable"));
        var error = new StatusCard { IsError = true };
        var (apply, showBusy) = ActionButton(Strings.Get("UiChoose"), LucideIconKind.Check);
        apply.Classes.Add("accent");
        apply.HorizontalAlignment = HorizontalAlignment.Left;
        var busy = false;
        var activeToken = CancellationToken.None;
        list.SelectionChanged += (_, args) =>
        {
            if (updatingFilter) return;
            foreach (var choice in args.RemovedItems.OfType<BotSelectChoice>()) selected.Remove(choice.Value);
            if (component.MaxValues <= 1 && args.AddedItems.Count > 0) selected.Clear();
            foreach (var choice in args.AddedItems.OfType<BotSelectChoice>()) selected.Add(choice.Value);
            RefreshSelectionCount();
            UpdateAvailability();
            error.Text = null;
        };
        RefreshSelectionCount();
        _availabilityUpdates.Add(UpdateAvailability);
        UpdateAvailability();
        apply.Click += async (_, _) =>
        {
            if (busy || !IsAvailable(component, revision)) return;
            var values = choices.Where(choice => selected.Contains(choice.Value)).Select(choice => choice.Value)
                .ToArray();
            if (values.Length < component.MinValues || values.Length > component.MaxValues)
            {
                ShowError(error, singleRequired ? Strings.Get("BotSelectSingleInvalid") : SelectionLimitText());
                list.Focus();
                return;
            }

            var token = activeToken = _contentLifetime.Token;
            busy = true;
            UpdateAvailability();
            error.Text = null;
            try
            {
                await owner!.InvokeBotComponentAsync(installationId, sourceId, component, values,
                    token, sourceVersion);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!token.IsCancellationRequested && IsCurrentContent(revision) && activeToken == token)
                    ShowError(error, Strings.Get("BotComponentFailed"));
            }
            finally
            {
                if (activeToken == token)
                {
                    busy = false;
                    UpdateAvailability();
                }
            }
        };
        search.TextChanged += (_, _) =>
        {
            var filtered = choices.Where(choice => choice.Name.Contains(search.Text ?? "",
                StringComparison.CurrentCultureIgnoreCase)).ToArray();
            // Filtering changes only the visible options; it must not discard a user's choices.
            updatingFilter = true;
            try
            {
                list.ItemsSource = filtered;
                list.SelectedItems?.Clear();
                foreach (var choice in filtered.Where(choice => selected.Contains(choice.Value)))
                    list.SelectedItems?.Add(choice);
            }
            finally
            {
                updatingFilter = false;
            }

            empty.Text = Strings.Get(string.IsNullOrWhiteSpace(search.Text) ? "BotInputNoOptions" : "BotNoMatchingOptions");
            empty.IsVisible = filtered.Length == 0;
        };
        group.Children.Add(search);
        var optionsFrame = new Border { Child = list, Padding = new Thickness(4), BorderThickness = new Thickness(1) };
        optionsFrame.Bind(BackgroundProperty, this.GetResourceObservable("RokatSurfaceBrush"));
        optionsFrame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("RokatBorderBrush"));
        optionsFrame.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ControlCornerRadius"));
        group.Children.Add(optionsFrame);
        group.Children.Add(empty);
        group.Children.Add(selectionCount);
        group.Children.Add(new StatusStack { Children = { error } });
        group.Children.Add(apply);
        group.Children.Add(unavailable);
        return group;

        void RefreshSelectionCount()
        {
            selectionCount.Text =
                string.Format(Strings.Culture, Strings.Get("BotSelectCount"), selected.Count);
        }

        void UpdateAvailability()
        {
            if (busy && activeToken.IsCancellationRequested)
            {
                busy = false;
                activeToken = CancellationToken.None;
            }

            var available = IsAvailable(component, revision);
            list.IsEnabled = search.IsEnabled = !busy && available;
            apply.IsEnabled = !busy && available && selected.Count >= component.MinValues &&
                              selected.Count <= component.MaxValues;
            unavailable.Text = Strings.Get(HasExpired(component) ? "BotComponentExpired" :
                component.Disabled ? "BotComponentDisabled" : "BotComponentUnavailable");
            unavailable.IsVisible = !available;
            showBusy(busy);
        }
    }

    private StackPanel ComponentGroup()
    {
        var group = new StackPanel { Margin = new Thickness(0, 0, 8, 8), MaxWidth = 520 };
        group.Bind(StackPanel.SpacingProperty, this.GetResourceObservable("RokatUiSpacing"));
        return group;
    }

    private static void ShowError(StatusCard error, string message)
    {
        error.EventKey = new object();
        error.Text = message;
    }

    private static (Button Button, Action<bool> ShowBusy) ActionButton(string label, LucideIconKind kind,
        bool sendsAction = true)
    {
        var normal = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        var sending = new TextBlock
        {
            Text = sendsAction ? Strings.Get("OutgoingSending") : label,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0
        };
        var labels = new Grid { Children = { normal, sending } };
        var icon = new LucideIcon { Kind = kind, Size = 16 };
        var indicator = new Border
        {
            Classes = { "busySpinner" },
            Width = 16,
            Height = 16,
            Child = icon,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new RotateTransform()
        };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        Grid.SetColumn(labels, 1);
        content.Children.Add(indicator);
        content.Children.Add(labels);
        var button = new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        return (button, busy =>
                {
                    // Both labels stay measured, keeping the button and its neighbors stable while sending.
                    normal.Opacity = busy ? 0 : 1;
                    sending.Opacity = busy ? 1 : 0;
                    icon.Kind = busy ? LucideIconKind.LoaderCircle : kind;
                    indicator.Classes.Set("spinning", busy);
                    indicator.Classes.Set("motionAllowed", UiMotion.IsEnabled);
                }
        );
    }
}
