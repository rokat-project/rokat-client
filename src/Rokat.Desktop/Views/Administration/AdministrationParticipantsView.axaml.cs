using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.ViewModels.Administration;
using Rokat.Desktop.Views.Shell;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Renders the administrator's paginated participant directory.</summary>
public sealed partial class AdministrationParticipantsView : UserControl
{
    public AdministrationParticipantsView()
    {
        InitializeComponent();
    }

    internal TextBox SearchField => ParticipantsSearch;

    private void OnParticipantActionsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AdministrationParticipantItem participant } anchor ||
            DataContext is not AdministrationParticipantsViewModel participants ||
            TopLevel.GetTopLevel(anchor) is not MainWindow window) return;

        e.Handled = window.ShowAdministrationParticipantMenu(anchor, participants, participant);
    }

    private void OnParticipantIdCopyClick(object? sender, RoutedEventArgs e) =>
        UiEvent.Observe(CopyParticipantIdAsync(sender));

    private static async Task CopyParticipantIdAsync(object? sender)
    {
        if (sender is not Control { DataContext: AdministrationParticipantItem participant } anchor) return;
        participant.ProfileCopyFeedback = string.Empty;
        var copied = false;
        try
        {
            copied = await anchor.TryWriteClipboardTextAsync(participant.UserId);
        }
        catch (Exception)
        {
            // The selectable ID in the flyout remains available if another process owns the clipboard.
        }

        participant.ProfileCopyFeedback = TextValue.Resource(copied ? "UiCopied" : "UiCopyManually");
    }
}
