namespace Rokat.Desktop.Models.Chat;

/// <summary>Identifies a localized poll form validation failure.</summary>
internal sealed class PollDraftValidationException(string resourceKey) : Exception(resourceKey)
{
    public string ResourceKey { get; } = resourceKey;
}
