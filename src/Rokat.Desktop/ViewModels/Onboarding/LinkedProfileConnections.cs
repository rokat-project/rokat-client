using System.Collections.ObjectModel;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.ViewModels.Onboarding;

/// <summary>Tracks imported profile connections and retries for the linking session.</summary>
internal sealed class LinkedProfileConnections(
    Func<StoredServerContext, string?, CancellationToken, Task<ServerContext>>? connectExisting,
    ObservableCollection<ImportedProfileConnection> existingProfiles, CancellationToken token)
{
    private readonly HashSet<(Guid InstanceId, Guid UserId)> _linkedProfiles = [];
    internal bool IsFinished { get; private set; }
    internal event Action? Changed;
    internal event Action<ServerContext>? Connected;

    internal async Task ConnectLinkedProfilesAsync(IReadOnlyList<StoredServerContext> profiles)
    {
        if (connectExisting is null || IsFinished || token.IsCancellationRequested) return;
        var pending = new List<Task>();
        foreach (var profile in profiles)
        {
            if (!_linkedProfiles.Add((profile.InstanceId, profile.UserId))) continue;
            var item = new ImportedProfileConnection(profile) { Status = Strings.Get("OnboardingExistingProfileConnecting") };
            existingProfiles.Add(item);
            pending.Add(ConnectAsync(item, initial: true));
        }
        await Task.WhenAll(pending);
        IsFinished = true;
        Changed?.Invoke();
    }

    private async Task ConnectAsync(ImportedProfileConnection item, bool initial)
    {
        try
        {
            var context = await connectExisting!(item.Profile, item.Password, token);
            item.IsConnected = true;
            item.NeedsRetry = false;
            item.Password = string.Empty;
            item.Status = Strings.Get("UiConnected");
            Connected?.Invoke(context);
            if (initial)
            {
                IsFinished = true;
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            item.Status = Strings.Get("OnboardingExistingProfileWaiting");
            item.NeedsRetry = true;
        }
        catch (AppApiException error) when (error.ServerCode is ApiErrorCodes.ServerPasswordRequired or
                                               ApiErrorCodes.InvalidServerPassword)
        {
            item.Status = Strings.Get("OnboardingExistingProfilePasswordRequired");
            item.NeedsRetry = true;
        }
        catch
        {
            item.Status = Strings.Get("OnboardingExistingProfileWaiting");
            item.NeedsRetry = true;
        }
    }

    internal async Task RetryExistingProfileAsync(ImportedProfileConnection? item)
    {
        if (item is null || item.IsConnected || connectExisting is null || !item.TryBeginConnect()) return;
        item.Status = Strings.Get("OnboardingExistingProfileConnecting");
        try { await ConnectAsync(item, initial: false); }
        finally { item.EndConnect(); }
    }
}
