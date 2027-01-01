using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the ordinary message editor's text, reply target and channel-scoped attachment draft.</summary>
public sealed partial class MessageComposerViewModel : ObservableObject
{
    private readonly TextContextKey _context;
    private readonly TextAttachmentDraftStore _attachmentDrafts = new();
    private readonly Func<FileTransferLimits?> _fileLimits;
    private Guid? _activeChannel;
    private bool _restoringAttachments;

    public MessageComposerViewModel(TextContextKey context, Func<FileTransferLimits?> fileLimits)
    {
        _context = context;
        _fileLimits = fileLimits;
        DraftAttachments.CollectionChanged += OnDraftAttachmentsChanged;
    }


    public string Draft
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) DraftChanged?.Invoke(value);
        }
    } = string.Empty;

    public Models.Chat.ChatMessageItem? ReplyTarget
    {
        get;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(HasReplyTarget));
            OnPropertyChanged(nameof(ReplyTargetText));
            ReplyTargetChanged?.Invoke(value);
        }
    }

    public ObservableCollection<FileAttachmentDraft> DraftAttachments { get; } = [];
    internal Guid? TransientAttachmentChannel { get; private set; }
    internal long AttachmentScopeVersion { get; private set; }
    internal void InvalidateAttachmentScope() => AttachmentScopeVersion++;

    internal void BeginTransientAttachments(Guid channel)
    {
        if (_activeChannel != channel || TransientAttachmentChannel == channel) return;
        TransientAttachmentChannel = channel;
        ClearTransientAttachments(channel);
    }

    internal void ClearTransientAttachments(Guid channel)
    {
        if (TransientAttachmentChannel != channel || _activeChannel != channel) return;
        AttachmentScopeVersion++;
        _restoringAttachments = true;
        try { DraftAttachments.Clear(); }
        finally { _restoringAttachments = false; }
        AttachmentsChanged?.Invoke();
    }

    internal void EndTransientAttachments(Guid channel, bool restore)
    {
        if (TransientAttachmentChannel != channel) return;
        TransientAttachmentChannel = null;
        AttachmentScopeVersion++;
        if (_activeChannel != channel) return;
        _restoringAttachments = true;
        try
        {
            DraftAttachments.Clear();
            if (restore)
                foreach (var attachment in _attachmentDrafts.Get(_context, channel))
                    DraftAttachments.Add(attachment);
        }
        finally { _restoringAttachments = false; }
        AttachmentsChanged?.Invoke();
    }

    public AttachmentSelectionResult? AttachmentSelection
    {
        get;
        internal set
        {
            if (!SetProperty(ref field, value)) return;

            OnPropertyChanged(nameof(AttachmentSelectionHasErrors));
        }
    }

    public bool AttachmentSelectionHasErrors => AttachmentSelection?.Rejections.Count > 0;

    [RelayCommand]
    private void DismissAttachmentSelection() => AttachmentSelection = null;
    public bool HasReplyTarget => ReplyTarget is not null;

    public TextValue ReplyTargetText => ReplyTarget is not { } target
        ? string.Empty
        : TextValue.Format(TextValue.Resource("ReplySummary"),
            target.Message.IsBot
                ? TextValue.Raw("{0} {1}", target.AuthorDisplayName, TextValue.Resource("BotBadge"))
                : target.AuthorDisplayName,
            target.IsDeleted
                ? TextValue.Resource("MessageDeleted")
                : target.Message.Content is { Length: > 0 } content
                    ? target.Message.UseMarkdown ? SafeMarkdownRenderer.ToPlainText(content) : content
                    : string.Join(", ", target.Attachments.Select(file => file.FileName)));

    public event Action<string>? DraftChanged;
    public event Action<Models.Chat.ChatMessageItem?>? ReplyTargetChanged;
    public event Action? AttachmentsChanged;

    public void SetReplyTarget(Models.Chat.ChatMessageItem? value)
    {
        ReplyTarget = value;
    }

    public void SetChannel(Guid? channel)
    {
        if (_activeChannel == channel) return;
        TransientAttachmentChannel = null;
        AttachmentScopeVersion++;
        _restoringAttachments = true;
        try
        {
            _activeChannel = channel;
            AttachmentSelection = null;
            DraftAttachments.Clear();
            if (channel is { } id)
                foreach (var attachment in _attachmentDrafts.Get(_context, id))
                    DraftAttachments.Add(attachment);
        }
        finally
        {
            _restoringAttachments = false;
        }

        AttachmentsChanged?.Invoke();
    }

    private bool CanAddAttachment(FileAttachmentDraft attachment)
    {
        return TextCompositionPolicy.CanAddAttachment(DraftAttachments, attachment, _fileLimits());
    }

    public bool AddAttachment(FileAttachmentDraft attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (!CanAddAttachment(attachment)) return false;
        DraftAttachments.Add(attachment);
        return true;
    }

    public void RemoveAttachment(Guid draftId)
    {
        var item = DraftAttachments.FirstOrDefault(candidate => candidate.DraftId == draftId);
        if (item is null) return;
        DraftAttachments.Remove(item);
    }

    public bool CanSubmit(bool canCompose, bool canAttachFiles, bool attachmentSubmissionPending)
    {
        return (!attachmentSubmissionPending || DraftAttachments.Count == 0) && canCompose &&
               TextCompositionPolicy.CanSubmit(Draft, DraftAttachments) &&
               (DraftAttachments.Count == 0 || canAttachFiles) &&
               (_fileLimits() is not { } limits || TextCompositionPolicy.AttachmentsFit(DraftAttachments, limits));
    }

    public void ForgetChannel(Guid channel)
    {
        _attachmentDrafts.Clear(_context, channel);
        if (_activeChannel != channel) return;
        TransientAttachmentChannel = null;
        AttachmentScopeVersion++;
        _restoringAttachments = true;
        try
        {
            _activeChannel = null;
            AttachmentSelection = null;
            DraftAttachments.Clear();
        }
        finally
        {
            _restoringAttachments = false;
        }

        AttachmentsChanged?.Invoke();
    }

    private void OnDraftAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (!_restoringAttachments && _activeChannel is { } channel && TransientAttachmentChannel != channel)
            _attachmentDrafts.Set(_context, channel, DraftAttachments);
        if (!_restoringAttachments) AttachmentsChanged?.Invoke();
    }
}
