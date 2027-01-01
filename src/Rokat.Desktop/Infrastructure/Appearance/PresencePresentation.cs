using Avalonia.Media;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Provides consistent solid presence dots and localized labels for every profile surface.</summary>
public static class PresencePresentation
{
    // Keep every dot above 3:1 against the panel, chat and inset surfaces of all shipped themes.
    private static readonly IBrush Online = new SolidColorBrush(Color.Parse("#34915E"));
    private static readonly IBrush Away = new SolidColorBrush(Color.Parse("#9D7D2D"));
    private static readonly IBrush Busy = new SolidColorBrush(Color.Parse("#D95357"));
    private static readonly IBrush Offline = new SolidColorBrush(Color.Parse("#7E808A"));

    public static IBrush Brush(PresenceStatus status)
    {
        return status switch
        {
            PresenceStatus.Online => Online,
            PresenceStatus.Away => Away,
            PresenceStatus.DoNotDisturb => Busy,
            _ => Offline
        };
    }

    public static TextValue Text(PresenceStatus status)
    {
        return TextValue.Resource(status switch
        {
            PresenceStatus.Online => "UiOnline",
            PresenceStatus.Away => "MemberAway",
            PresenceStatus.DoNotDisturb => "MemberDoNotDisturb",
            PresenceStatus.Invisible => "MemberInvisible",
            _ => "UiOffline"
        });
    }
}

public sealed record PresenceOption(PresenceStatus Status)
{
    public TextValue Label => PresencePresentation.Text(Status);
    public IBrush Brush => PresencePresentation.Brush(Status);
}
