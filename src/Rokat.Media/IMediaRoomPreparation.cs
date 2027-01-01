namespace Rokat.Media;

/// <summary>Negotiates a room without disturbing the current media session.</summary>
public interface IMediaRoomPreparation
{
    Task<IPreparedMediaRoom> PrepareRoomAsync(Uri mediaServer, string roomToken, Guid instanceId,
        string identityKey, Uri authenticatedOrigin, CancellationToken cancellationToken);
}

/// <summary>Owns a negotiated room until it is activated or disposed.</summary>
public interface IPreparedMediaRoom : IAsyncDisposable
{
    /// <summary>Transfers the negotiated connection to the media session when it is free.</summary>
    Task ActivateAsync(CancellationToken cancellationToken);
}
