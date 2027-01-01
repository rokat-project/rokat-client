using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Hosts server setup in place of the selected server workspace until the creator completes it.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<ServerContextEntry, (ServerContext Context, ServerSetupViewModel Model)>
        _serverSetups = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerSetup), nameof(ShowServerSetup), nameof(ShowNewsWorkspace))]
    public partial ServerSetupViewModel? ServerSetup { get; private set; }

    public bool HasServerSetup => ServerSetup is not null;
    public bool ShowServerSetup => HasServerSetup && !IsHeaderWorkspaceOpen;

    private void RefreshServerSetup()
    {
        if (_lifetime.IsCancellationRequested ||
            ActiveContext is not { IsConnected: true, SetupRequired: true } entry ||
            _apis.ServerSetup is not { } api)
        {
            ServerSetup = null;
            return;
        }

        var context = entry.Context;
        if (_serverSetups.TryGetValue(entry, out var existing))
        {
            if (ReferenceEquals(existing.Context, context))
            {
                ServerSetup = existing.Model;
                return;
            }

            RetireServerSetup(entry);
        }

        var address = context.ServerAddress;

        var model = new ServerSetupViewModel(
            async cancellationToken =>
            {
                try
                {
                    return await api.GetServerSetupAsync(address, Token(), cancellationToken);
                }
                catch (AppApiException exception) when (exception.ServerCode == "ServerSetupAlreadyCompleted")
                {
                    var info = await _apis.Application.GetServerInfoAsync(address, cancellationToken);
                    await ApplyCompletedServerSetupAsync(entry, context, info, null);
                    throw;
                }
            },
            (draft, cancellationToken) => api.SaveServerSetupAsync(address, Token(), draft, cancellationToken),
            async (revision, cancellationToken) =>
            {
                var result = await api.CompleteServerSetupAsync(address, Token(), revision, cancellationToken);
                await ApplyCompletedServerSetupAsync(entry, context, result.ServerInfo, result.FirstTextChannelId);
            },
            (kind, path, revision, cancellationToken) =>
                api.UploadServerSetupImageAsync(address, Token(), kind, path, revision, cancellationToken),
            (kind, revision, cancellationToken) =>
                api.RemoveServerSetupImageAsync(address, Token(), kind, revision, cancellationToken),
            (path, cancellationToken) => api.GetServerSetupImageAsync(address, Token(), path, cancellationToken),
            (kind, cancellationToken) => api.GetServerSetupImageCropAsync(address, Token(), kind, cancellationToken),
            (kind, crop, revision, cancellationToken) =>
                api.SaveServerSetupImageCropAsync(address, Token(), kind, crop, revision, cancellationToken));
        _serverSetups.Add(entry, (context, model));
        ServerSetup = model;
        _ = model.InitializeAsync(_lifetime.Token);
        return;

        string Token() =>
            context.SessionToken ?? throw new AppApiException(AppApiError.RequestFailed, "SessionExpired");
    }

    private async Task ApplyCompletedServerSetupAsync(ServerContextEntry entry, ServerContext context,
        ServerInfoResponse info, Guid? firstTextChannelId)
    {
        if (info.InstanceId != entry.InstanceId || info.SetupRequired)
            throw new AppApiException(AppApiError.InvalidResponse);
        if (_lifetime.IsCancellationRequested || !ReferenceEquals(entry.Context, context) ||
            !Contexts.Contains(entry) || _contextManager is null) return;

        try
        {
            if (!await _contextManager.SaveCompletedServerSetupAsync(entry.Key, info.Name, _lifetime.Token)) return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !entry.SetupRequired)
        {
            _logger.WriteSafeFailure(exception, "SaveCompletedServerSetup");
        }

        PresentServerInfo(entry, info);

        await StartContextSessionAsync(context);
        await StartChatAsync(context, activate: false);
        if (ReferenceEquals(entry, ActiveContext) && entry.IsConnected)
        {
            SelectContext(entry);
            IsNewsOpen = false;
            if (firstTextChannelId is { } channelId) Chat?.SelectChannel(channelId);
        }

        // The current wizard callback must finish before its own cancellation source is disposed.
        Dispatcher.UIThread.Post(() =>
        {
            if (!entry.SetupRequired) RetireServerSetup(entry);
        }, DispatcherPriority.Background);
    }

    private void RetireServerSetup(ServerContextEntry entry)
    {
        if (!_serverSetups.Remove(entry, out var setup)) return;
        if (ReferenceEquals(ServerSetup, setup.Model)) ServerSetup = null;
        _ = DisposeOwnedAsync(setup.Model, "ServerSetupCleanup");
    }

    private async Task FlushServerSetupsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await Task.WhenAll(_serverSetups.Values.Select(setup => setup.Model.FlushPendingAsync(timeout.Token))
                .ToArray());
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ServerSetupExitSave");
        }
    }

}
