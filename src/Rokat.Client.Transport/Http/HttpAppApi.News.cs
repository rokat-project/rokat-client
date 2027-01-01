using Rokat.Client.Core.Transport;
using Rokat.Contracts;

namespace Rokat.Client.Transport.Http;

/// <summary>Transfers announcement pages.</summary>
public sealed partial class HttpAppApi : INewsApi
{
    public Task<ServerNewsPageDto> ListServerNewsAsync(Uri server, string token, long? before,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(server, token, (client, ct) => client.ListServerNewsAsync(before, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
}
