using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coordinates typed command parameters, addressed native submissions and actor-scoped resource selections.</summary>
public sealed partial class TextChatViewModel
{
    private readonly BotCommandFieldSet _botFieldSet = new();
    private BotNativeInputService NativeInputs => field ??= new BotNativeInputService(
        _apis.Bots, _fileTransfers,
        () => new BotInputAccess(SelectedSummary?.Id, UserId, CanUseBotCommands, CanAttachFiles,
            Composer.AttachmentScopeVersion),
        () => _historySelectionLifetime.Token, () => (ServerAddress, _featureAccessToken), _lifetimeToken);

    public ObservableCollection<BotInputFieldItem> BotCommandFields => _botFieldSet.Fields;
    [ObservableProperty] public partial bool BotAllowInputPublication { get; set; }
    public bool HasBotCommandFields => BotCommandFields.Count > 0;
    public bool UsesNativeBotCommandInput => HasBotCommandFields;

    private void ResetBotCommandFields() => _botFieldSet.Reset(ResetBotFieldPresentation);

    private void ResetBotFieldPresentation()
    {
        BotAllowInputPublication = false;
        OnPropertyChanged(nameof(HasBotCommandFields));
    }

    private void CreateBotCommandFields(BotCommandChoice? choice)
    {
        if (choice is null || SelectedSummary is not { } channel)
        {
            ResetBotCommandFields();
            return;
        }

        if (!_botFieldSet.Replace(choice, channel.Id, NativeInputs, ResetBotFieldPresentation,
                field => field.Changed = RefreshBotCommandPresentation)) return;
        OnPropertyChanged(nameof(HasBotCommandFields));
        RefreshBotCommandPresentation();
    }

    internal IReadOnlyList<BotInputFieldItem> CreateBotFormFields(BotInteractionDto interaction) =>
        NativeInputs.CreateFormFields(interaction);

    internal BotInputFieldItem CreateBotComponentSelection(Guid installationId, Guid sourceId,
        BotComponentDto component) =>
        NativeInputs.CreateComponentSelection(installationId, sourceId, SelectedSummary!.Id, component);

    internal bool IsBotInputCurrent(BotInputSessionItem session)
    {
        return !_lifetimeToken.IsCancellationRequested &&
               !session.Attempt.Dismissed && CanUseBotCommands &&
               SelectedSummary?.Id == session.Interaction.ChannelId &&
               session.Attempt.Interaction is { } current && current.Id == session.Interaction.Id &&
               (current.State == "WaitingForInput" ||
                session.FrozenRequest is not null && current.State == "Completed");
    }

    private bool _botPanelsDeactivated;

    private void ReactivateBotPanels()
    {
        if (!_botPanelsDeactivated) return;
        _botPanelsDeactivated = false;
        foreach (var attempt in BotAttempts.Values)
            if (attempt.Interaction is { } interaction) RefreshNativeBotInput(attempt, interaction);
    }

    private void RefreshNativeBotInput(BotChatAttempt attempt, BotInteractionDto interaction)
    {
        if (_botPanelsDeactivated || !CanUseBotCommands) return;
        var signature = JsonSerializer.Serialize(new BotInputPresentationFingerprint(interaction.Form, interaction.Prompt),
            RokatDesktopJsonContext.Default.BotInputPresentationFingerprint);
        switch (interaction.State)
        {
            case "Completed" when SelectedSummary?.Id == interaction.ChannelId &&
                                  attempt.Row.BotInputSession is { FrozenRequest: not null } submitting:
                // The parent update may beat the submit response. Keep its frozen request so a lost response can recover the child.
                submitting.RefreshAvailability();
                break;
            case "WaitingForInput" when (interaction.Form is not null || interaction.Prompt is not null) &&
                                        SelectedSummary?.Id == interaction.ChannelId:
                if (attempt.Row.BotInputSession is { } existing && existing.PresentationSignature == signature)
                {
                    existing.Update(interaction);
                }
                else
                {
                    attempt.Row.BotInputSession?.Dispose();
                    attempt.Row.SetBotInputSession(new BotInputSessionItem(this, attempt, interaction));
                }
                break;
            default:
                attempt.Row.BotInputSession?.Dispose();
                attempt.Row.SetBotInputSession(null);
                break;
        }

        if (interaction.Notice is { } notice) attempt.Row.ShowBotNotice(notice);
    }

    private void ResetNativeBotInputs()
    {
        ResetBotCommandFields();
        foreach (var attempt in BotAttempts.Values)
        {
            attempt.Row.BotInputSession?.Dispose();
            attempt.Row.SetBotInputSession(null);
        }
    }
    private void DiscardBotFileSelections()
    {
        if (Composer.TransientAttachmentChannel is { } channel) Composer.ClearTransientAttachments(channel);
        foreach (var field in BotCommandFields) ClearFiles(field);
        BotAllowSelectedFileTransfer = false;
        foreach (var session in BotAttempts.Values.Select(attempt => attempt.Row.BotInputSession).OfType<BotInputSessionItem>())
        {
            foreach (var field in session.Fields) ClearFiles(field);
            session.AllowFileTransfer = false;
        }
        static void ClearFiles(BotInputFieldItem field)
        {
            field.Files.Clear();
            field.UploadedFiles.Clear();
        }
    }

    internal async Task SubmitBotInputAsync(BotInputSessionItem session)
    {
        session.RefreshAvailability();
        if (!session.CanSubmit) return;
        if (BotAttempts.Count >= 256)
        {
            session.Error = Strings.Get("BotTemporaryLimit");
            return;
        }

        if (session.FrozenRequest is null)
        {
            if (!BotNativeInputService.TryReadValues(session.Fields, out _)) return;
            if (session.IsPrompt && string.IsNullOrWhiteSpace(session.ReplyText) && !session.HasFiles)
            {
                session.Error = Strings.Get("BotInputRequired");
                return;
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_historySelectionLifetime.Token,
            _lifetimeToken,
            session.Attempt.Lifetime.Token,
            session.LifetimeToken);
        var tracksFileTransfer = session.FrozenRequest?.AttachmentIds is { Count: > 0 } ||
                                 session.Fields.Any(field => field.Files.Count > 0);
        if (tracksFileTransfer && !CanAttachFiles) return;
        session.Sending = true;
        session.Error = string.Empty;
        if (tracksFileTransfer) BeginBotFileTransfer();
        try
        {
            if (session.FrozenRequest is null)
            {
                await NativeInputs.UploadFilesAsync(session.Fields, session.Interaction.ChannelId, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                if (!IsBotInputCurrent(session) || tracksFileTransfer && !CanAttachFiles) return;
                BotNativeInputService.TryReadValues(session.Fields, out var values);
                var attachments = BotNativeInputService.AttachmentIds(session.Fields);
                session.FrozenRequest = new BotInteractionSubmitRequest(Guid.NewGuid(), session.Interaction.Version,
                    session.IsPrompt ? null : values, session.IsPrompt ? session.ReplyText : null,
                    attachments, session.AllowFilePublication, session.AllowInputPublication);
            }

            if (tracksFileTransfer && !CanAttachFiles) return;
            var request = session.FrozenRequest;
            var child = await _apis.Bots.SubmitBotInteractionAsync(ServerAddress, _featureAccessToken,
                session.Interaction.Id, request, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            var attempt = NewBotAttempt(null, null, child.BotProfileId, child.BotDisplayName,
                session.AddressLabel, request, session.Interaction.Id, session.Attempt);
            session.Attempt.Interaction =
                (session.Attempt.Interaction ?? session.Interaction) with { State = "Completed" };
            session.Attempt.Row.SetBotInputSession(null);
            session.Dispose();
            ApplyBotInteraction(attempt, child);
            if (!attempt.Observing) _ = ObserveBotAttemptAsync(attempt);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (AppApiException exception) when (exception.StatusCode is >= 400 and < 500 and not 408 and not 429)
        {
            if (linked.IsCancellationRequested) return;
            session.FrozenRequest = null;
            session.Error = Strings.Get(exception.ServerCode is "Conflict" or "BotInteractionNotWaiting"
                ? "BotInputChanged"
                : "BotInputSubmitFailed");
            await RefreshBotAttemptAsync(session.Attempt);
        }
        catch
        {
            if (!linked.IsCancellationRequested) session.Error = Strings.Get("BotInputRetryFrozen");
        }
        finally
        {
            if (tracksFileTransfer) EndBotFileTransfer();
            session.Sending = false;
        }
    }
}
