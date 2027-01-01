using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists wizard progress without passwords and distinguishes unfinished setup from an existing installation.</summary>
internal sealed class OnboardingState
{
    internal const int WelcomeStep = 0;
    internal const int ConnectionStep = 5;
    internal const int ProtectionStep = 6;
    internal const int ProfileStep = 7;

    private static string FilePath => DesktopDataDirectory.File("onboarding.json");
    public int Step { get; set; }
    public bool Completed { get; set; }
    public string? ConnectionLink { get; set; }
    public Guid? InstallationCompletionNonce { get; set; }
    [JsonIgnore] public bool Resumed { get; private set; }

    public static OnboardingState Load()
    {
        try
        {
            var state = JsonSerializer.Deserialize(DesktopProfileFiles.Read(FilePath),
                            RokatDesktopJsonContext.Default.OnboardingState) ??
                        new OnboardingState();
            state.Step = NormalizeStep(state.Step);
            state.Resumed = true;
            return state;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new OnboardingState { Completed = File.Exists(DesktopDataDirectory.File("contexts.dat")) };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingStateRead");
            return new OnboardingState { Completed = File.Exists(DesktopDataDirectory.File("contexts.dat")) };
        }
    }

    internal static int NormalizeStep(int step) => step switch
    {
        ConnectionStep => ConnectionStep,
        ProfileStep => ProfileStep,
        ProtectionStep => ProtectionStep,
        _ => WelcomeStep
    };

    /// <summary>Durably records the completion and its local installation correlation together.</summary>
    internal async Task SaveCompletionAsync()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, RokatDesktopJsonContext.Default.OnboardingState);
        try
        {
            await DesktopProfileFiles.WriteAsync(FilePath, bytes, replace: true, CancellationToken.None);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void Save()
    {
        DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.OnboardingState);
    }
}
