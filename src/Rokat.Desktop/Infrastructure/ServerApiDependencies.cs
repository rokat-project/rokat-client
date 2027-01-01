using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Infrastructure;

/// <summary>Declares the server adapters required by the desktop composition without probing them at runtime.</summary>
public sealed record ServerApiDependencies(
    IAppApi Application,
    ITextChannelApi Text,
    ITextManagementApi Management,
    IMediaSessionApi Media,
    IForumApi Forums,
    IServerEmojiApi Emojis,
    IFileApi Files,
    IFilePlaybackApi Playback,
    IFileContentApi FileContent,
    IImageFileApi Images,
    ILinkPreviewApi LinkPreviews,
    IMessageSearchApi Search,
    IProfileApi Profiles,
    IAdministrationApi Administration,
    IMemberModerationApi Moderation,
    IBotApi Bots,
    IServerSetupApi? ServerSetup = null);
