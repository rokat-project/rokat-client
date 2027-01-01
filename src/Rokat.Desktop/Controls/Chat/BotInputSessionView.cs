using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Controls.Settings;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Displays an addressed bot form or reply surface with explicit file and publication consent.</summary>
public sealed class BotInputSessionView : UserControl
{
    public static readonly StyledProperty<Models.Chat.BotInputSessionItem?> SessionProperty =
        AvaloniaProperty.Register<BotInputSessionView, Models.Chat.BotInputSessionItem?>(nameof(Session));

    public Models.Chat.BotInputSessionItem? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Models.Chat.BotInputSessionItem? _observed;
    private StackPanel? _consents;
    private StackPanel? _busy;
    private Border? _busyIndicator;
    private SettingsReveal? _filePublicationReveal;
    private TextBox? _reply;
    private TextBlock? _error, _deadline;
    private Button? _submit, _cancel;
    private CheckBox? _publication, _transferConsent, _filePublication;
    private bool _attached;

    public BotInputSessionView()
    {
        _body.Bind(StackPanel.SpacingProperty, this.GetResourceObservable("RokatSettingsFieldSpacing"));
        var frame = new Border
        {
            Child = _body,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("RokatInsetBrush"));
        frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("RokatBorderBrush"));
        frame.Bind(Border.CornerRadiusProperty, frame.GetResourceObservable("ControlCornerRadius"));
        Content = frame;
        _timer.Tick += (_, _) => _observed?.PollAvailability();
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            Strings.CultureMessenger.Register<BotInputSessionView, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.Build());
            UiMotion.AnimationSettingsChanged += Refresh;
            Observe();
            Build();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            UiMotion.AnimationSettingsChanged -= Refresh;
            _timer.Stop();
            Unobserve();
            ClearBody();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!(change.Property == SessionProperty && _attached)) return;

        Observe();
        Build();
    }

    private void Observe()
    {
        Unobserve();
        _observed = Session;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnSessionChanged;
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Unobserve()
    {
        if (_observed is not null) _observed.PropertyChanged -= OnSessionChanged;
        _observed = null;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs args)
    {
        Refresh();
    }

    private static TextBlock Help(string text)
    {
        return new TextBlock { Text = text, Classes = { "settingsHelp" }, TextWrapping = TextWrapping.Wrap };
    }

    private void Build()
    {
        ClearBody();
        if (Session is not { } session) return;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        var bot = new LucideIcon
        {
            Kind = LucideIconKind.Bot,
            Size = 18,
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        bot.Bind(ForegroundProperty, this.GetResourceObservable("RokatMutedBrush"));
        header.Children.Add(bot);
        var identity = new StackPanel { Spacing = 4 };
        identity.Children.Add(new TextBlock
        { Text = session.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        identity.Children.Add(Help(session.AddressLabel));
        _deadline = Help(string.Empty);
        identity.Children.Add(_deadline);
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);
        _body.Children.Add(header);
        if (session.Fields.Any(field => field.Definition.Required))
            _body.Children.Add(Help(Strings.Get("BotInputRequiredLegend")));
        if (session.IsPrompt)
        {
            _body.Children.Add(new TextBlock { Text = session.PromptText, TextWrapping = TextWrapping.Wrap });
            var reply = _reply = new TextBox
            {
                Text = session.ReplyText,
                PlaceholderText = session.Placeholder,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxLength = 4000,
                MaxHeight = 180
            };
            reply.TextChanging += (_, _) => session.ReplyText = reply.Text ?? string.Empty;
            _body.Children.Add(reply);
        }

        foreach (var field in session.Fields) _body.Children.Add(new BotInputFieldView { Field = field });
        _consents = new StackPanel();
        var transfer = _transferConsent = Check("BotFileTransferConsent", value => session.AllowFileTransfer = value);
        var publication = _filePublication =
            Check("BotPublishSelectedFiles", value => session.AllowFilePublication = value);
        var publicationDetails = new StackPanel { Spacing = 4, Margin = new Thickness(24, 0, 0, 0) };
        publicationDetails.Children.Add(publication);
        publicationDetails.Children.Add(Help(Strings.Get("BotPublishSelectedFilesHelp")));
        _filePublicationReveal = new SettingsReveal { Child = publicationDetails };
        _consents.Children.Add(transfer);
        _consents.Children.Add(_filePublicationReveal);
        _body.Children.Add(_consents);
        _publication = Check("BotPublishInput", value => session.AllowInputPublication = value);
        _body.Children.Add(_publication);
        _body.Children.Add(Help(Strings.Get("BotAddressedInputHelp")));
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        _submit = new Button
        {
            Content = new TextBlock { Text = session.SubmitLabel, TextWrapping = TextWrapping.Wrap },
            Command = session.SubmitCommand,
            Classes = { "accent" },
            Margin = new Thickness(0, 0, 8, 0)
        };
        _cancel = new Button
        { Content = Strings.Get("Cancel"), Command = session.CancelCommand, Classes = { "quiet" } };
        actions.Children.Add(_submit);
        actions.Children.Add(_cancel);
        _body.Children.Add(actions);
        _busy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _busyIndicator = new Border
        {
            Classes = { "busySpinner", "spinning" },
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new RotateTransform(),
            Child = new LucideIcon { Kind = LucideIconKind.LoaderCircle, Size = 16 }
        };
        _busy.Children.Add(_busyIndicator);
        _busy.Children.Add(Help(Strings.Get("BotInputSending")));
        _body.Children.Add(_busy);
        _error = new TextBlock { Classes = { "errorMessage" }, TextWrapping = TextWrapping.Wrap };
        _body.Children.Add(_error);
        session.RefreshAvailability();
        Refresh();
    }

    private void ClearBody()
    {
        _body.Children.Clear();
        _consents = _busy = null;
        _busyIndicator = null;
        _filePublicationReveal = null;
        _reply = null;
        _error = _deadline = null;
        _submit = _cancel = null;
        _publication = _transferConsent = _filePublication = null;
    }

    private static CheckBox Check(string key, Action<bool> changed)
    {
        var check = new CheckBox
        { Content = new TextBlock { Text = Strings.Get(key), TextWrapping = TextWrapping.Wrap } };
        check.IsCheckedChanged += (_, _) => changed(check.IsChecked == true);
        return check;
    }

    private void Refresh()
    {
        if (Session is not { } session) return;
        _deadline?.Text = string.Format(Strings.Culture, Strings.Get("BotInputDeadline"),
                session.Interaction.ExpiresAt.ToLocalTime().ToString("g", Strings.Culture));
        _reply?.IsReadOnly = !session.CanEdit;
        _transferConsent?.IsChecked = session.AllowFileTransfer;
        if (_filePublication is not null)
        {
            _filePublication.IsChecked = session.AllowFilePublication;
            _filePublication.IsEnabled = session is { CanEdit: true, AllowFileTransfer: true };
        }

        _filePublicationReveal?.IsExpanded = session.AllowFileTransfer;
        if (_publication is not null)
        {
            _publication.IsEnabled = session.CanEdit;
            _publication.IsChecked = session.AllowInputPublication;
        }

        _submit?.IsEnabled = session.CanSubmit;
        _cancel?.IsEnabled = session is { Available: true, Sending: false };
        if (_consents is not null)
        {
            _consents.IsVisible = session.HasFiles;
            _consents.IsEnabled = session.CanEdit;
        }

        _busy?.IsVisible = session.Sending;
        _busyIndicator?.Classes.Set("motionAllowed", session.Sending && UiMotion.IsEnabled);
        if (_error is null) return;

        _error.Text = session.Error;
        _error.IsVisible = session.Error.Length > 0;
    }
}
