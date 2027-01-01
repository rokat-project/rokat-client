using Rokat.Desktop.Localization;
using Rokat.Media;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats a locally observed connection quality rating for one remote participant.</summary>
public sealed record ParticipantConnectionQualityItem(MediaParticipantConnectionQuality Value)
{
    public TextValue Quality => TextValue.Resource(Value.Quality == MediaConnectionQuality.Unknown
        ? "UiUnknown" : "UserAdminVoiceQuality_" + Value.Quality);
    public TextValue LastUpdatedAt => TextValue.Resource("UserAdminVoiceQualityUpdatedAt", Value.ObservedAt.ToLocalTime());
}
