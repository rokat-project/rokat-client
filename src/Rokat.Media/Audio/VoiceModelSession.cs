using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;

namespace Rokat.Media.Audio;

/// <summary>Verifies bundled voice models and creates single-threaded inference sessions with telemetry disabled.</summary>
internal static class VoiceModelSession
{
    public static InferenceSession Create(string path, string sha256, string modelName)
    {
        using (var file = File.OpenRead(path))
        {
            if (!Convert.ToHexStringLower(SHA256.HashData(file)).Equals(sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"The {modelName} model does not match the pinned asset.");
        }

        using var options = new SessionOptions();
        options.IntraOpNumThreads = 1;
        options.InterOpNumThreads = 1;
        options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        OrtEnv.Instance().DisableTelemetryEvents();
        return new InferenceSession(path, options);
    }
}
