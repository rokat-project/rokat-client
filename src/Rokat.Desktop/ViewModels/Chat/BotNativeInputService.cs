using System.Text.Json;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Identifies the currently selected actor and the operations available in that channel.</summary>
internal readonly record struct BotInputAccess(Guid? ChannelId, Guid UserId, bool CanUseCommands, bool CanAttachFiles,
    long FileScopeVersion = 0)
{
    public bool Matches(Guid channelId, Guid userId) => ChannelId == channelId && UserId == userId;
}

/// <summary>Creates scoped native bot inputs and validates and uploads their selected files.</summary>
internal sealed class BotNativeInputService(
    IBotApi botApi,
    FileTransferCoordinator fileTransfers,
    Func<BotInputAccess> access,
    Func<CancellationToken> getSelectionToken,
    Func<(Uri Address, string Token)> credentials,
    CancellationToken lifetimeToken)
{
    public BotInputFieldItem CreateField(BotFormFieldDto field, Guid installationId, Guid channelId,
        string? commandKey = null, Guid? interactionId = null, Guid? sourceId = null,
        bool parameter = false, IReadOnlyList<BotCommandChoiceDto>? choices = null)
    {
        var userId = access().UserId;
        var scope = getSelectionToken();

        var item = new BotInputFieldItem(field, parameter, choices,
            field.Type is "user" or "role" or "channel" ? Query : null);
        item.SelectFiles = async (target, paths) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(scope, lifetimeToken);
            var current = access();
            if (!target.Enabled || !current.CanAttachFiles || !current.Matches(channelId, userId))
                throw new OperationCanceledException();
            var limits = await fileTransfers.RefreshPolicyAsync(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            var refreshed = access();
            if (!target.Enabled || !refreshed.CanAttachFiles || !refreshed.Matches(channelId, userId) ||
                refreshed.FileScopeVersion != current.FileScopeVersion)
                throw new OperationCanceledException();
            foreach (var path in paths)
            {
                if (target.Files.Count >= target.MaximumValues)
                {
                    target.SetError(Strings.Get("BotInputSelectionLimit"));
                    break;
                }

                var file = new FileInfo(path);
                var candidate = new FileAttachmentDraft(Guid.NewGuid(), file.Name, file.Length, file.FullName,
                    file.LastWriteTimeUtc);
                if (!file.Exists || !TextCompositionPolicy.CanAddAttachment(target.Files, candidate, limits))
                {
                    target.SetError(Strings.Get("UiMessageAttachmentSizeOrCountLimitExceeded"));
                    break;
                }

                target.Files.Add(candidate);
            }
        };
        return item;

        bool CanQuery()
        {
            var current = access();
            return current.Matches(channelId, userId) && current.CanUseCommands;
        }

        async Task<BotSelectionPageDto> Query(string text, int offset, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, scope, lifetimeToken);
            if (!CanQuery())
                throw new OperationCanceledException();
            var (address, token) = credentials();
            var page = await botApi.QueryBotSelectionsAsync(address, token,
                new BotSelectionQueryRequest(installationId, channelId, field.Type, field.Key, commandKey,
                    interactionId, sourceId, text, offset), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return !CanQuery() ? throw new OperationCanceledException() : page;
        }
    }

    public IReadOnlyList<BotInputFieldItem> CreateFormFields(BotInteractionDto interaction)
    {
        var definitions = interaction.Form?.Fields ?? (interaction.Prompt?.AllowAttachments == true
            ? [new BotFormFieldDto("attachments", Strings.Get("AttachFiles"), "attachment", MaxValues: 10)]
            : []);
        return (BotInputFieldItem[])[.. definitions.Select(field => CreateField(field, interaction.InstallationId, interaction.ChannelId,
            interactionId: interaction.Id))];
    }

    public BotInputFieldItem CreateComponentSelection(Guid installationId, Guid sourceId, Guid channelId,
        BotComponentDto component)
    {
        var type = component.Type.Replace("_select", string.Empty, StringComparison.Ordinal);
        return CreateField(new BotFormFieldDto(component.ComponentKey, component.Label, type, component.MinValues > 0,
                MinValues: component.MinValues, MaxValues: component.MaxValues, SelectionFilter: component.SelectionFilter),
            installationId, channelId, sourceId: sourceId);
    }

    public static bool TryReadValues(IEnumerable<BotInputFieldItem> fields,
        out IReadOnlyDictionary<string, JsonElement> values)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var valid = true;
        foreach (var field in fields)
            if (!field.TryRead(out var value)) valid = false;
            else if (value is { } present) result[field.Key] = present;
        values = result;
        return valid;
    }

    public static Guid[] AttachmentIds(IEnumerable<BotInputFieldItem> fields)
    {
        return [.. fields.SelectMany(input =>
                input.Files.Select(file => input.UploadedFiles.GetValueOrDefault(file.DraftId)))
            .Where(id => id != Guid.Empty).Distinct()];
    }

    public async Task UploadFilesAsync(IEnumerable<BotInputFieldItem> fields, Guid channelId,
        CancellationToken ct)
    {
        var attachments = fields.SelectMany(field => field.Files.Select(file => (Field: field, File: file))).ToArray();
        if (attachments.Length == 0) return;
        var initialAccess = access();
        var userId = initialAccess.UserId;
        RequireFileAccess();
        var limits = await fileTransfers.RefreshPolicyAsync(ct);
        ct.ThrowIfCancellationRequested();
        RequireFileAccess();
        if (!TextCompositionPolicy.AttachmentsFit(attachments.Select(entry => entry.File), limits))
            throw new InvalidDataException("The combined file selection exceeds server limits.");
        foreach (var (field, file) in attachments)
        {
            RequireFileAccess();
            if (field.UploadedFiles.ContainsKey(file.DraftId)) continue;
            var source = new FileInfo(file.SourcePath);
            if (!source.Exists || source.Length != file.Size || source.LastWriteTimeUtc != file.SourceModifiedUtc)
                throw new InvalidDataException("The selected file changed.");
            var upload = await fileTransfers.UploadAsync(file.FileName, file.ContentType, file.Size,
                source.OpenRead, channelId, null, ct);
            fileTransfers.ForgetFinished(upload.TransferId);
            ct.ThrowIfCancellationRequested();
            RequireFileAccess();
            field.UploadedFiles[file.DraftId] =
                upload.UploadId ?? throw new InvalidDataException("The upload has no identity.");
        }
        return;
        void RequireFileAccess()
        {
            var current = access();
            if (!current.CanAttachFiles || !current.Matches(channelId, userId) ||
                current.FileScopeVersion != initialAccess.FileScopeVersion)
                throw new OperationCanceledException("File access changed.");
        }
    }
}
