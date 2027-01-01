using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Shell;

internal enum ConnectionReviewResult { Connect, Preview, DifferentServer, DifferentNewsSource }

/// <summary>Checks the confirmed server identity and any change to the Network disclosure before sign-in.</summary>
internal static class ConnectionReview
{
    public static ConnectionReviewResult Evaluate(Uri address, ServerInfoResponse verified,
        ServerInfoResponse? reviewed, IEnumerable<ServerContextEntry> savedServers, Guid? newsSource,
        ServerContextKey? selectedServer = null)
    {
        if (reviewed is not null && (reviewed.InstanceId != verified.InstanceId ||
                                     reviewed.IdentityKey != verified.IdentityKey))
            return ConnectionReviewResult.DifferentServer;
        var checkNetwork = newsSource is null && verified is { SetupRequired: false, Network.Enabled: true };
        var alreadyConnected = false;
        var selectionMatches = false;
        foreach (var saved in savedServers)
        {
            if (selectedServer is not null && saved.Key == selectedServer &&
                saved.InstanceId == verified.InstanceId && saved.Context.ServerIdentityKey == verified.IdentityKey &&
                !string.IsNullOrWhiteSpace(verified.IdentityKey))
                selectionMatches = true;
            if (saved.ServerAddress == address)
            {
                if (saved.InstanceId != verified.InstanceId ||
                    saved.Context.ServerIdentityKey is { } key && key != verified.IdentityKey)
                    return ConnectionReviewResult.DifferentServer;
            }
            if (checkNetwork && !alreadyConnected && saved.IsConnected && saved.InstanceId == verified.InstanceId)
                alreadyConnected = true;
        }

        if (selectedServer is not null && !selectionMatches) return ConnectionReviewResult.DifferentServer;
        if (newsSource is { } source)
            return source == verified.InstanceId ? ConnectionReviewResult.Connect : ConnectionReviewResult.DifferentNewsSource;

        if (!checkNetwork || alreadyConnected) return ConnectionReviewResult.Connect;
        if (reviewed is null)
            return selectionMatches ? ConnectionReviewResult.Connect : ConnectionReviewResult.Preview;
        if (reviewed.Network != verified.Network || reviewed.PasswordRequired != verified.PasswordRequired)
            return ConnectionReviewResult.Preview;
        return ConnectionReviewResult.Connect;
    }
}
