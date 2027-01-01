namespace Rokat.Client.Core.Text;

/// <summary>Owns attachment submission transitions, distinguishing local upload, publication and server confirmation.</summary>
internal sealed class AttachmentSubmission
{
    public TextAttachmentSendState State { get; private set; }
    private bool IsRunning { get; set; }
    private bool CancellationRequested { get; set; }
    public bool PublicationStarted { get; private set; }
    public bool RequiresSourceCheck { get; private set; }
    public bool IsConfirmed { get; private set; }

    public bool CanCancel => State is TextAttachmentSendState.Queued or TextAttachmentSendState.Uploading
        or TextAttachmentSendState.Failed;

    public bool TryBegin()
    {
        if (IsRunning || State is TextAttachmentSendState.Sent or TextAttachmentSendState.Cancelled) return false;
        IsRunning = true;
        State = PublicationStarted && !RequiresSourceCheck
            ? TextAttachmentSendState.Publishing
            : TextAttachmentSendState.Uploading;
        return true;
    }

    public bool TryCancel()
    {
        if (!CanCancel) return false;
        CancellationRequested = true;
        State = TextAttachmentSendState.Cancelled;
        return true;
    }

    public void BeginPublication()
    {
        if (CancellationRequested) throw new OperationCanceledException();
        if (!IsRunning || IsConfirmed)
            throw new InvalidOperationException("Only an active attachment submission can be published.");
        RequiresSourceCheck = false;
        PublicationStarted = true;
        State = TextAttachmentSendState.Publishing;
    }

    public void Confirm()
    {
        if (!PublicationStarted || IsConfirmed) return;
        IsConfirmed = true;
        State = TextAttachmentSendState.Sent;
    }

    public void Fail(bool sourcesRejected)
    {
        if (sourcesRejected && !IsConfirmed) RequiresSourceCheck = true;
        State = IsConfirmed ? TextAttachmentSendState.Sent :
            CancellationRequested ? TextAttachmentSendState.Cancelled : TextAttachmentSendState.Failed;
    }

    public void FinishCancellation()
    {
        State = IsConfirmed ? TextAttachmentSendState.Sent : TextAttachmentSendState.Cancelled;
    }

    public void FinishRun()
    {
        IsRunning = false;
    }
}
