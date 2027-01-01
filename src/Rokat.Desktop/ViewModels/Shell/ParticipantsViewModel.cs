using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Presents the current member directory and its loading state.</summary>
public sealed partial class ParticipantsViewModel(MemberDirectory directory) : ObservableObject
{
    public MemberDirectory Directory { get; } = directory;
    [ObservableProperty] public partial bool IsServerConnecting { get; internal set; }
}
