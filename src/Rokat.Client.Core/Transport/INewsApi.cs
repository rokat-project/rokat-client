using Rokat.Contracts;

namespace Rokat.Client.Core.Transport;

/// <summary>Reads pages of a profile's server activity feed.</summary>
public interface INewsApi
{
    Task<ServerNewsPageDto> ListServerNewsAsync(Uri server, string token, long? before,
        CancellationToken cancellationToken = default);
}
