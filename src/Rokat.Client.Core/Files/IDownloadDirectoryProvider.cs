namespace Rokat.Client.Core.Files;

/// <summary>Resolves the current user's system Downloads directory without exposing platform APIs to the client core.</summary>
public interface IDownloadDirectoryProvider
{
    string GetDownloadsDirectory();
}
