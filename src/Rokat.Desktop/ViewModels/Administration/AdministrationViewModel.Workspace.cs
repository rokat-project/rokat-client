using System.Collections.ObjectModel;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Loads the start channel options and connects channel settings to existing editors.</summary>
public sealed partial class AdministrationViewModel
{
    private bool _startChannelLoaded;
    private ObservableCollection<ManagedChannelDto> WorkspaceChannels { get; } = [];
    public bool CanManageChannels => Client.CanOpenSection("channels");

    private bool HasStartChannelDraftChanges => _startChannelLoaded && CanManageChannels &&
                                                StartChannel?.Id != _savedStartChannelId;

    private async Task LoadWorkspaceSnapshotAsync()
    {
        await LoadSnapshotAsync();
        RefreshWorkspaceRows();
    }

    private async Task LoadStartChannelAsync()
    {
        await LoadWorkspaceSnapshotAsync();
        StartChannels.ReplaceWith(new[]
                { new AdministrationChannelOption(null, TextValue.Resource("AdminNoStartChannel")) }
            .Concat(WorkspaceChannels.Where(c => c is { Type: ChannelType.Text, IsArchived: false })
                .Select(c => new AdministrationChannelOption(c.Id, TextValue.Raw(c.Name)))));
        StartChannel = StartChannels.FirstOrDefault(c => c.Id == _snapshot?.StartTextChannelId) ?? StartChannels[0];
        _savedStartChannelId = StartChannel.Id;
        _startChannelLoaded = true;
        RefreshFormCommands();
    }

    private void RefreshWorkspaceRows()
    {
        WorkspaceChannels.ReplaceWith((_snapshot?.Channels ?? []).OrderBy(c => c.Position).ThenBy(c => c.Name, StringComparer.CurrentCulture));
        OnPropertyChanged(nameof(CanManageChannels));
    }
}
