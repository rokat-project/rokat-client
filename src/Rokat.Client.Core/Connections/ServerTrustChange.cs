using System.Security.Cryptography;

namespace Rokat.Client.Core.Connections;

/// <summary>The saved pin and the different peer that proved possession of its identity key at the same origin.</summary>
public sealed record ServerTrustChange(ServerTrustPin Previous, ServerTrustPin Candidate, bool CanReplace = false)
{
    /// <summary>Identifies the local account covered by this review, even if hidden from navigation.</summary>
    public Guid PreviousUserId { get; init; }

    public string PreviousFingerprint => Fingerprint(Previous.IdentityKey);
    public string CandidateFingerprint => Fingerprint(Candidate.IdentityKey);

    /// <summary>SHA-256 of the canonical DER SubjectPublicKeyInfo, displayed as colon-separated uppercase hex.</summary>
    public static string Fingerprint(string publicKey) =>
        string.Join(":", SHA256.HashData(Convert.FromBase64String(publicKey)).Select(value => value.ToString("X2")));
}
