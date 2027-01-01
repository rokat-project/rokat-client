using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists manual voice gains separately for each server instance and user.</summary>
internal sealed class DesktopParticipantVolumePreferences
{
    private static string FilePath => DesktopDataDirectory.File("participant-volumes.json");
    private readonly Dictionary<string, float> _gains;

    private DesktopParticipantVolumePreferences(Dictionary<string, float> gains)
    {
        _gains = gains;
    }

    public static DesktopParticipantVolumePreferences Load()
    {
        var gains = DesktopJsonFile.Read<Dictionary<string, float>>(FilePath,
            RokatDesktopJsonContext.Default.DictionaryStringSingle) ?? [];
        return new DesktopParticipantVolumePreferences(gains
            .Where(item => ParticipantPlaybackGain.IsValid(item.Value))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal));
    }

    public float Get(Guid instanceId, Guid userId, float fallback)
    {
        return _gains.GetValueOrDefault(Key(instanceId, userId), fallback);
    }

    public void Set(Guid instanceId, Guid userId, float gain)
    {
        if (!float.IsFinite(gain)) return;
        var key = Key(instanceId, userId);
        gain = Math.Clamp(gain, 0, ParticipantPlaybackGain.Maximum);
        if (gain.Equals(1f)) _gains.Remove(key);
        else _gains[key] = gain;
        Save();
    }

    /// <summary>Removes gains belonging to the forgotten server.</summary>
    internal void ForgetServer(Guid instanceId)
    {
        var prefix = instanceId.ToString("N") + "/";
        var keys = _gains.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        foreach (var key in keys) _gains.Remove(key);
        if (keys.Length > 0) Save();
    }

    private void Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, _gains, RokatDesktopJsonContext.Default.DictionaryStringSingle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "SaveParticipantVolumePreferences");
        }
    }

    private static string Key(Guid instanceId, Guid userId)
    {
        return $"{instanceId:N}/{userId:N}";
    }
}
