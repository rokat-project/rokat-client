using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Serilog;

namespace Rokat.Desktop.ViewModels.Onboarding;

/// <summary>Runs onboarding actions and translates failures while exposing their idle boundary.</summary>
internal sealed class OnboardingWorkflow(Func<bool> isDisposed, Action<bool> setBusy,
    Action<TextValue?> setError, CancellationToken lifetime)
{
    public Task Idle { get; private set; } = Task.CompletedTask;

    public async Task RunAsync(Func<Task> action, string errorKey, string? stage)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Idle = idle.Task;
        setBusy(true);
        setError(null);
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (AppApiException error)
        {
            if (error.ServerCode is not (ApiErrorCodes.Banned or ApiErrorCodes.InvalidProfileCredential or
                ApiErrorCodes.ServerPasswordRequired or ApiErrorCodes.InvalidServerPassword))
                Log.Logger.WriteSafeFailure(error, "OnboardingWorkflow", stage: stage);
            var key = error.ServerCode switch
            {
                ApiErrorCodes.Banned => "ConnectionError_Banned",
                ApiErrorCodes.InvalidProfileCredential => "ConnectionError_InvalidProfileCredential",
                _ => AppApiErrorText.Key(error)
            };
            if (!isDisposed()) setError(TextValue.Resource(key));
        }
        catch (OperationCanceledException error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingWorkflow", stage: stage, failureCode: "DeadlineExceeded");
            if (!isDisposed()) setError(TextValue.Resource("ConnectionError_Timeout"));
        }
        catch (Exception error)
        {
            Log.Logger.WriteSafeFailure(error, "OnboardingWorkflow", Serilog.Events.LogEventLevel.Error, stage: stage);
            if (!isDisposed()) setError(TextValue.Resource(errorKey));
        }
        finally
        {
            setBusy(false);
            idle.TrySetResult();
        }
    }
}
