using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Persists the alert modes selected for servers and channels without message content.</summary>
public sealed class TextNotificationPreferences(string path, IProfileFileAccess? fileAccess = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter<TextNotificationMode>(allowIntegerValues: false) }
    };

    private static readonly TextNotificationJsonContext JsonContext = new(JsonOptions);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TextNotificationMode> _settings = Read(path, fileAccess);

    public TextNotificationMode Resolve(TextContextKey context, Guid? channelId = null, Uri? serverAddress = null)
    {
        lock (_gate)
        {
            return _settings.TryGetValue(Key(context, channelId, serverAddress), out var mode)
                ? mode
                : _settings.GetValueOrDefault(Key(context, null, serverAddress), TextNotificationMode.MentionsOnly);
        }
    }

    public IReadOnlyDictionary<Guid, TextNotificationMode> GetChannelOverrides(TextContextKey context,
        Uri? serverAddress = null)
    {
        var prefix = Key(context, null, serverAddress) + "/";
        lock (_gate)
        {
            return _settings.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(x => (Id: Guid.TryParse(x.Key[prefix.Length..], out var id) ? id : Guid.Empty, x.Value))
                .Where(x => x.Id != Guid.Empty).ToDictionary(x => x.Id, x => x.Value);
        }
    }

    public void Set(TextContextKey context, Guid? channelId, TextNotificationMode? mode,
        Uri? serverAddress = null)
    {
        lock (_gate)
        {
            var key = Key(context, channelId, serverAddress);
            if (mode is { } selected) _settings[key] = selected;
            else _settings.Remove(key);
            Save();
        }
    }

    /// <summary>Removes server and channel overrides belonging to the forgotten instance.</summary>
    public void ForgetServer(Guid instanceId)
    {
        lock (_gate)
        {
            var keys = _settings.Keys.Where(key => TextPreferenceStorageKey.MatchesInstance(key, instanceId)).ToArray();
            foreach (var key in keys) _settings.Remove(key);
            if (keys.Length > 0) Save();
        }
    }

    private void Save()
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(_settings,
            JsonContext.DictionaryStringTextNotificationMode);
        if (fileAccess is not null)
        {
            fileAccess.Write(path, serialized);
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null) Directory.CreateDirectory(directory);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, serialized);
        File.Move(temporary, path, true);
    }

    private static string Key(TextContextKey context, Guid? channel, Uri? address)
    {
        return TextPreferenceStorageKey.Create(context, address) + (channel is { } id ? $"/{id:D}" : string.Empty);
    }

    private static Dictionary<string, TextNotificationMode> Read(string path, IProfileFileAccess? fileAccess)
    {
        try
        {
            return fileAccess is not null || File.Exists(path)
                ? JsonSerializer.Deserialize(fileAccess?.Read(path) ?? File.ReadAllBytes(path),
                    JsonContext.DictionaryStringTextNotificationMode) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            if (exception is not (FileNotFoundException or DirectoryNotFoundException))
                ClientFailureDiagnostics.Record(exception, "Text.NotificationPreferences", stage: "Load",
                    failureCode: "PreferenceUnavailable");
            return [];
        }
    }
}

/// <summary>Provides reflection-free metadata while honoring notification enum string settings.</summary>
[JsonSerializable(typeof(Dictionary<string, TextNotificationMode>))]
internal sealed partial class TextNotificationJsonContext : JsonSerializerContext;
