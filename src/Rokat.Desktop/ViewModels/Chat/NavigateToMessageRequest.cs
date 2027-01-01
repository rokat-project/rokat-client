namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Requests that the active timeline locate one message in its current channel.</summary>
internal sealed record NavigateToMessageRequest(Guid MessageId);
