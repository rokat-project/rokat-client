using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats a server link's statistics and validity for the administration list.</summary>
public sealed partial class AdministrationConnectionLinkItem(TrackedConnectionLinkDto source) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRevoke))]
    public partial bool IsRevocationPending { get; internal set; }

    public TrackedConnectionLinkDto Source { get; } = source;
    public bool CanRevoke => Source.RevokedAt is null && !IsRevocationPending;

    public TextValue MetaText => Source.ExpiresAt is { } expires
        ? TextValue.Resource("TrackedLinkMetaExpires", Source.Connections, expires.ToLocalTime())
        : TextValue.Resource("TrackedLinkMetaNoExpiry", Source.Connections);

    public TextValue StateText => TextValue.Resource(Source.RevokedAt is not null ? "TrackedLinkRevoked" :
        Source.IsActive ? "TrackedLinkActive" : "TrackedLinkExpired");
}
