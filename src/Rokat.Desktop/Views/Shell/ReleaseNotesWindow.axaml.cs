using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Client.Core.Updates;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Shows the signed notes as selectable plain text and offers a separate action for the verified release URL.</summary>
public sealed partial class ReleaseNotesWindow : Window
{
    public TextValue Heading { get; } = TextValue.Raw("");
    public TextValue Body { get; } = TextValue.Raw("");

    public ReleaseNotesWindow() => InitializeComponent();

    internal ReleaseNotesWindow(StableRelease release) : this()
    {
        Heading = TextValue.Resource(release.Product == ReleaseProduct.WindowsClient
            ? "UpdatesClientNotes" : "UpdatesServerNotes", release.Manifest.Version);
        Body = string.IsNullOrWhiteSpace(release.Notes)
            ? TextValue.Resource("UpdatesEmptyNotes") : TextValue.Raw(release.Notes);
        DataContext = this;
        Opened += (_, _) => CloseNotes.Focus();
    }

    private void OnClose(object? sender, RoutedEventArgs args) => Close(false);
    private void OnOpenRelease(object? sender, RoutedEventArgs args) => Close(true);
}
