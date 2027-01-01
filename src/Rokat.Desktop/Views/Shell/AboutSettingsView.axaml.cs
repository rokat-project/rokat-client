using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Rokat.Desktop.Localization;
using Avalonia.Interactivity;
using Rokat.Client.Core.Updates;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Displays build information and links to the official Rokat resources.</summary>
public sealed partial class AboutSettingsView : UserControl
{
    public static readonly DirectProperty<AboutSettingsView, TextValue> ChannelProperty =
        AvaloniaProperty.RegisterDirect<AboutSettingsView, TextValue>(nameof(Channel), view => view.Channel);

    private TextValue _channel = DescribeChannel();

    public AboutSettingsView()
    {
        InitializeComponent();
        UpdateAbout.Click += (_, _) =>
        {
            // The update button is replaced by the cancel action during preparation.
            // Move focus only for an action initiated in this card, not a background check.
            if (!UpdateAbout.IsFocused) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!UpdateAbout.IsEffectivelyVisible && CheckUpdates.IsEffectivelyEnabled)
                    CheckUpdates.Focus(NavigationMethod.Tab);
            });
        };
        CheckUpdates.PropertyChanged += (_, change) =>
        {
            if (change.Property != IsEnabledProperty) return;
            if (!CheckUpdates.IsEnabled && CheckUpdates.IsFocused)
                CheckResult.Focus(NavigationMethod.Tab);
            else if (CheckUpdates.IsEnabled && CheckResult.IsFocused)
                CheckUpdates.Focus(NavigationMethod.Tab);
        };
        AttachedToVisualTree += (_, _) =>
        {
            ClientBuild.ChannelChanged += RefreshChannel;
            RefreshChannel();
        };
        DetachedFromVisualTree += (_, _) => ClientBuild.ChannelChanged -= RefreshChannel;
    }

    private static TextValue DescribeChannel() => ClientBuild.Channel == "Local"
        ? TextValue.Resource("AboutLocal")
        : TextValue.Raw(ClientBuild.Channel);

    private void RefreshChannel()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshChannel);
            return;
        }
        SetAndRaise(ChannelProperty, ref _channel, DescribeChannel());
    }

    public string Version => ClientBuild.Version;
    public TextValue Channel => _channel;
    public string Revision => ClientBuild.Revision;
    public string BuildDate => ClientBuild.BuildDate;
    public string Platform => ClientBuild.Platform;
    public string DonationUrl => "https://app.lava.top/xralex?tabId=donate";

    private void OnCopyBuildClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(CopyBuildAsync());

    private async Task CopyBuildAsync()
    {
        var channel = LocalizationService.Current.Render(Channel);
        var details = $"Rokat {Version} · {channel} · {Platform}{Environment.NewLine}" +
                      $"{Strings.Get("AboutRevision")} {Revision} · {BuildDate}";
        var copied = false;
        try { copied = await this.TryWriteClipboardTextAsync(details); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
        CopyResult.IsError = !copied;
        CopyResult.Text = Strings.Get(copied ? "UiCopied" : "AboutCopyFailed");
        CopyResult.EventKey = new object();
    }

    private void OpenWebsite(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(OpenLinkAsync("https://rokat.net/"));

    private void OpenGitHub(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(OpenLinkAsync("https://github.com/rokat-project"));

    private void OpenDonationPage(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(OpenLinkAsync(DonationUrl));

    private async Task OpenLinkAsync(string address)
    {
        if (TopLevel.GetTopLevel(this) is { } host)
            await host.LaunchUriIfAvailableAsync(new Uri(address));
    }
}
