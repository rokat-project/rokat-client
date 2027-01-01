using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Refreshes the bot catalogue while attached controls need its availability data.</summary>
public sealed partial class TextChatViewModel
{
    private CancellationTokenSource? _botAvailabilityRequest;
    private readonly BotAvailabilityDemand _botAvailabilityDemand = new();
    [ObservableProperty] public partial long BotControlsGeneration { get; private set; }
    public bool IsBotSurfaceReadable => SelectedSummary is { } channel && _coordinator.IsChannelReadable(channel.Id);

    public bool CanUseBotComponent(Guid installationId)
    {
        return IsBotSurfaceReadable && installationId != Guid.Empty;
    }

    internal void SetBotAvailabilityDemand(Guid channelId, bool enabled)
    {
        _botAvailabilityDemand.Change(channelId, enabled);
        RefreshBotAvailabilityDemand();
    }

    private void RefreshBotAvailabilityDemand()
    {
        if (_lifetimeToken.IsCancellationRequested || !IsBotSurfaceReadable ||
            SelectedSummary is not { } channel ||
            (!(_viewActive && IsBotCommandOpen) && !_botAvailabilityDemand.Contains(channel.Id)))
        {
            _botAvailabilityRequest?.Cancel();
            return;
        }

        if (_botAvailabilityRequest is { IsCancellationRequested: false }) return;
        StartBackgroundOperation(() =>
        {
            var request =
                CancellationTokenSource.CreateLinkedTokenSource(_historySelectionLifetime.Token, _lifetimeToken);
            _botAvailabilityRequest = request;
            return RefreshBotAvailabilityAsync(channel.Id, UserId, request);
        });
    }

    private async Task RefreshBotAvailabilityAsync(Guid channelId, Guid userId, CancellationTokenSource request)
    {
        var ct = request.Token;
        IReadOnlyList<BotCommandCatalogEntryDto>? lastCatalog = null;
        string? lastFingerprint = null;
        var failureReported = false;
        try
        {
            // Opening the command picker already starts an immediate catalogue read.
            if (IsBotCommandOpen) await Task.Delay(TimeSpan.FromSeconds(5), ct);
            while (!ct.IsCancellationRequested && SelectedSummary?.Id == channelId && UserId == userId)
            {
                try
                {
                    var commandScope = _botCommandLifetime;
                    var catalog =
                        await _apis.Bots.GetBotCommandsAsync(ServerAddress, _featureAccessToken, channelId, ct);
                    if (SelectedSummary?.Id != channelId || UserId != userId || ct.IsCancellationRequested) return;
                    var fingerprint = System.Text.Json.JsonSerializer.Serialize([.. catalog],
                        RokatDesktopJsonContext.Default.BotCommandCatalogEntryDtoArray);
                    if (!IsBotCommandBusy && ReferenceEquals(commandScope, _botCommandLifetime) &&
                        (!ReferenceEquals(lastCatalog, _botCommandCatalog) || fingerprint != lastFingerprint))
                    {
                        lastFingerprint = fingerprint;
                        lastCatalog = _botCommandCatalog = catalog;
                        BotControlsGeneration++;
                        if (IsBotCommandOpen)
                        {
                            FilterBotCommands();
                            UpdateBotDraft(Draft);
                        }
                    }

                    failureReported = false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested ||
                                                         _lifetimeToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (!failureReported) _logger.WriteSafeFailure(exception, "BotAvailabilityRefresh");
                    failureReported = true;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_botAvailabilityRequest, request)) _botAvailabilityRequest = null;
            request.Dispose();
        }
    }
}
