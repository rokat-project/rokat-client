using System.Globalization;

namespace Rokat.Media.Capture;

public enum ProcessAudioCaptureMode
{
    IncludeProcessTree,
    ExcludeProcessTree
}

public sealed record ProcessAudioCaptureSource(uint ProcessId, ProcessAudioCaptureMode Mode);

public sealed record SystemAudioCaptureCapability(
    bool SupportsProcessLoopback,
    bool EndpointLoopbackRequiresSeparateConversationOutput);

/// <summary>Describes whether system audio can exclude the application conversation output on this host.</summary>
public interface ISystemAudioCapabilityProvider
{
    SystemAudioCaptureCapability AudioCapability { get; }
}

/// <summary>Parses explicit process capture choices and prevents inclusion of the conversation process itself.</summary>
public static class SystemAudioSourcePolicy
{
    public const string ExcludeApplicationSource = "exclude-rokat";

    public static bool TryParse(string sourceId, uint applicationProcessId, out ProcessAudioCaptureSource? source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (sourceId.Equals(ExcludeApplicationSource, StringComparison.OrdinalIgnoreCase))
        {
            ArgumentOutOfRangeException.ThrowIfZero(applicationProcessId);
            source = new ProcessAudioCaptureSource(applicationProcessId, ProcessAudioCaptureMode.ExcludeProcessTree);
            return true;
        }

        var mode = sourceId.StartsWith("exclude-process:", StringComparison.OrdinalIgnoreCase)
            ? ProcessAudioCaptureMode.ExcludeProcessTree
            : ProcessAudioCaptureMode.IncludeProcessTree;
        var prefix = mode == ProcessAudioCaptureMode.ExcludeProcessTree ? "exclude-process:" : "process:";
        if (!sourceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            source = null;
            return false;
        }

        if (!uint.TryParse(sourceId[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture,
                out var processId)
            || processId == 0)
            throw new ArgumentException("A process audio source requires a positive process id.", nameof(sourceId));
        if (mode == ProcessAudioCaptureMode.IncludeProcessTree && processId == applicationProcessId)
            throw new ArgumentException("The application conversation process cannot be shared as system audio.",
                nameof(sourceId));
        source = new ProcessAudioCaptureSource(processId, mode);
        return true;
    }
}
