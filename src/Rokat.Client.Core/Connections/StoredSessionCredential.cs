namespace Rokat.Client.Core.Connections;

/// <summary>Stores the server session key needed to restore a profile connection.</summary>
public sealed record StoredSessionCredential(
    string SessionToken,
    DateTimeOffset ExpiresAt,
    long PasswordVersion,
    Guid UserId,
    Guid SessionId)
{
    public override string ToString() => $"{nameof(StoredSessionCredential)} {{ SessionId = {SessionId:D} }}";

    public static StoredSessionCredential? FromSession(SessionTokenResponse? session)
    {
        return session is null
            ? null
            : new StoredSessionCredential(session.SessionToken, session.ExpiresAt, session.PasswordVersion,
                session.UserId, session.SessionId);
    }
}
