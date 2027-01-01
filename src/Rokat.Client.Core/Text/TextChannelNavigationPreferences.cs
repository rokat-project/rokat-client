using System.Text.Json;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Persists the last text channel independently for each server address and local profile.</summary>
public sealed class TextChannelNavigationPreferences(string? path = null, IProfileFileAccess? fileAccess = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Guid> _channels = Read(path, fileAccess);
    private bool _saveFailed;

    public Guid? GetLastChannel(TextContextKey context, Uri serverAddress)
    {
        lock (_gate)
        {
            return _channels.TryGetValue(TextPreferenceStorageKey.Create(context, serverAddress), out var channel) &&
                   channel != Guid.Empty
                ? channel
                : null;
        }
    }

    public void Remember(TextContextKey context, Uri serverAddress, Guid channelId)
    {
        if (channelId == Guid.Empty) throw new ArgumentException("A channel identity is required.", nameof(channelId));
        lock (_gate)
        {
            var key = TextPreferenceStorageKey.Create(context, serverAddress);
            if (!_saveFailed && _channels.GetValueOrDefault(key) == channelId) return;
            _channels[key] = channelId;
            Save();
        }
    }

    /// <summary>Removes navigation for a server whose local login has been forgotten.</summary>
    public void ForgetServer(Guid instanceId)
    {
        lock (_gate)
        {
            var keys = _channels.Keys.Where(key => TextPreferenceStorageKey.MatchesInstance(key, instanceId)).ToArray();
            foreach (var key in keys) _channels.Remove(key);
            if (keys.Length > 0 || _saveFailed) Save();
        }
    }

    private void Save()
    {
        if (path is null) return;
        try
        {
            var serialized = JsonSerializer.SerializeToUtf8Bytes(_channels,
                ClientCoreJsonContext.Default.DictionaryStringGuid);
            if (fileAccess is not null)
            {
                fileAccess.Write(path, serialized);
                _saveFailed = false;
                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (directory is not null) Directory.CreateDirectory(directory);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, serialized);
            File.Move(temporary, path, true);
            _saveFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!_saveFailed)
            {
                _saveFailed = true;
                ClientFailureDiagnostics.Record(exception, "Text.ChannelNavigationPreferences", stage: "Save",
                    failureCode: "PreferenceUnavailable");
            }
            // Unavailable preference storage must not prevent reading a server's channels.
        }
    }

    private static Dictionary<string, Guid> Read(string? path, IProfileFileAccess? fileAccess)
    {
        try
        {
            return path is not null && (fileAccess is not null || File.Exists(path))
                ? JsonSerializer.Deserialize(fileAccess?.Read(path) ?? File.ReadAllBytes(path),
                    ClientCoreJsonContext.Default.DictionaryStringGuid) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            if (exception is not (FileNotFoundException or DirectoryNotFoundException))
                ClientFailureDiagnostics.Record(exception, "Text.ChannelNavigationPreferences", stage: "Load",
                    failureCode: "PreferenceUnavailable");
            return [];
        }
    }
}
