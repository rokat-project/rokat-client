using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Identifies the supported kinds of a notice sent by a bot.</summary>
public enum BotNoticeKind
{
    Information,
    Success,
    Warning,
    Error
}

/// <summary>Displays in-memory bot requests and private replies without persisted-message actions.</summary>
public sealed partial class ChatMessageItem
{
    public bool IsTransientBot { get; private set; }
    public bool IsBotPrivateMessage { get; private set; }
    public bool IsBotRequest => IsTransientBot && !IsBotPrivateMessage;
    public bool HasMessageActions => !IsTransientBot && !IsDeleted;
    public bool CanCopyMessageLink => HasMessageActions;
    public bool ShowLinkPreviews => !IsTransientBot && ShowRenderedContent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBotPending), nameof(IsBotStatusError), nameof(BotStatusTooltip))]
    public partial TextValue BotTransientStatus { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotStatusTooltip))]
    public partial string BotCommandRoute { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotStatusTooltip))]
    public partial bool CanRetryBot { get; private set; }

    [ObservableProperty] public partial bool CanCancelBot { get; private set; }
    [ObservableProperty] public partial TextValue BotProgressText { get; private set; } = string.Empty;
    [ObservableProperty] public partial double BotProgressPercent { get; private set; }
    [ObservableProperty] public partial bool HasBotProgressPercent { get; private set; }
    [ObservableProperty] public partial bool HasBotProgress { get; private set; }
    [ObservableProperty] public partial TextValue BotOperationError { get; private set; } = string.Empty;
    [ObservableProperty] public partial object BotOperationErrorEventKey { get; private set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotStatusTooltip))]
    public partial TextValue BotDiagnosticText { get; private set; } = string.Empty;

    private Func<Task>? _cancelBot;
    private Func<Task>? _retryBot;
    private Action? _dismissBot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotOperation))]
    public partial ChatMessageItem? BotOperation { get; private set; }

    public bool HasBotOperation => BotOperation is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotInputSession))]
    public partial BotInputSessionItem? BotInputSession { get; private set; }

    public bool HasBotInputSession => BotInputSession is not null;

    internal void SetBotInputSession(BotInputSessionItem? session)
    {
        BotInputSession = session;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotNotice))]
    public partial string BotNoticeText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBotNoticeError), nameof(IsBotNoticeInformational))]
    public partial BotNoticeKind NoticeKind { get; private set; }
    [ObservableProperty] public partial object? BotNoticeEvent { get; private set; }
    public bool IsBotNoticeError => NoticeKind == BotNoticeKind.Error;
    public bool IsBotNoticeInformational => NoticeKind is BotNoticeKind.Information or BotNoticeKind.Warning;
    public bool HasBotNotice => BotNoticeText.Length > 0;
    private readonly HashSet<Guid> _seenBotNotices = [];
    private readonly Queue<Guid> _botNoticeOrder = [];
    private IDisposable? _botNoticeLifetime;

    internal void ShowBotNotice(BotNoticeDto notice)
    {
        if (!_seenBotNotices.Add(notice.Id)) return;
        _botNoticeOrder.Enqueue(notice.Id);
        while (_botNoticeOrder.Count > 32) _seenBotNotices.Remove(_botNoticeOrder.Dequeue());
        ClearBotNotice();
        BotNoticeEvent = new object();
        BotNoticeText = notice.Text;
        NoticeKind = notice.Style switch
        {
            "success" => BotNoticeKind.Success,
            "warning" => BotNoticeKind.Warning,
            "error" => BotNoticeKind.Error,
            _ => BotNoticeKind.Information
        };
        _botNoticeLifetime = StatusLifetime.Track(BotNoticeEvent, ClearBotNotice, IsBotNoticeError);
    }

    internal void ClearBotNotice()
    {
        _botNoticeLifetime?.Dispose();
        _botNoticeLifetime = null;
        BotNoticeEvent = null;
        BotNoticeText = string.Empty;
    }

    public TextValue BotStatusTooltip => CanRetryBot
        ? TextValue.Join(" · ", TextValue.Raw(BotCommandRoute), BotTransientStatus,
            TextValue.Resource("UiRetrySending"), BotDiagnosticText)
        : TextValue.Join(" · ", TextValue.Raw(BotCommandRoute), BotTransientStatus, BotDiagnosticText);

    internal void SetBotOperation(ChatMessageItem? operation)
    {
        BotOperation = operation;
    }

    public bool IsBotPending => BotTransientStatus.ResourceKey is
        "BotExecuting" or "BotInteractionPending" or "BotInteractionDeferred" or "BotInteractionCancellationRequested";

    public bool IsBotStatusError => BotTransientStatus.ResourceKey is
        "BotCommandFailed" or "BotInteractionFailed" or "BotInteractionExpired" or "BotInteractionCancelled";

    internal void ConfigureBotTransient(bool privateMessage, string route, TextValue status,
        Func<Task>? retry, Action dismiss, Func<Task>? cancel = null)
    {
        IsTransientBot = true;
        IsBotPrivateMessage = privateMessage;
        BotCommandRoute = route;
        _retryBot = retry;
        _cancelBot = cancel;
        _dismissBot = dismiss;
        SetBotStatus(status, false);
    }

    internal void SetBotStatus(TextValue status, bool retry)
    {
        BotTransientStatus = status;
        CanRetryBot = retry;
    }

    internal void SetBotExecution(BotInteractionDto interaction)
    {
        BotDiagnosticText = TextValue.Join(" · ",
            interaction.OperationId == Guid.Empty
                ? string.Empty
                : TextValue.Format(TextValue.Resource("BotOperationReference"), interaction.OperationId),
            TextValue.Raw(interaction.ErrorCode ?? string.Empty));
        CanCancelBot = interaction.State is "Pending" or "WaitingForInput" && _cancelBot is not null;
        BotOperationError = string.Empty;
        HasBotProgress = interaction.Progress is not null;
        HasBotProgressPercent = interaction.Progress?.Percent is not null;
        BotProgressPercent = interaction.Progress?.Percent ?? 0;
        BotProgressText = interaction.Progress is not { } progress
            ? string.Empty
            : TextValue.Join(" · ",
                TextValue.Raw(progress.Stage), TextValue.Raw(progress.Description ?? string.Empty),
                progress is { Total: { } total, Completed: { } completed }
                    ? TextValue.Raw("{0}/{1}", completed, total)
                    : progress.Percent is { } percent
                        ? TextValue.Raw("{0:0}%", percent)
                        : string.Empty);
    }

    internal void SetBotTransportError(string? code, string? requestId)
    {
        BotDiagnosticText = TextValue.Join(" · ", TextValue.Raw(code ?? string.Empty),
            string.IsNullOrEmpty(requestId)
                ? string.Empty
                : TextValue.Format(TextValue.Resource("BotRequestReference"), requestId));
    }

    internal void SetBotCancelBusy(bool busy)
    {
        CanCancelBot = !busy && _cancelBot is not null;
    }

    internal void SetBotOperationError(TextValue error)
    {
        if (!TextValue.IsEmpty(error))
            BotOperationErrorEventKey = new object();
        BotOperationError = error;
    }

    [RelayCommand]
    private Task CancelBotAsync()
    {
        return CanCancelBot && _cancelBot is not null ? _cancelBot() : Task.CompletedTask;
    }

    [RelayCommand]
    private Task RetryBotAsync()
    {
        return CanRetryBot && _retryBot is not null ? _retryBot() : Task.CompletedTask;
    }

    [RelayCommand]
    private void DismissBot()
    {
        _dismissBot?.Invoke();
    }
}
