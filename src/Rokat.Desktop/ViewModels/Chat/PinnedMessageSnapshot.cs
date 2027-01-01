namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Maintains the current pin list and its membership index together.</summary>
internal sealed class PinnedMessageSnapshot
{
    private readonly HashSet<Guid> _ids = [];
    public IReadOnlyList<PinnedMessageDto> Messages { get; private set; } = [];
    public int Count => _ids.Count;
    public bool Contains(Guid id) => _ids.Contains(id);

    public void Replace(IReadOnlyList<PinnedMessageDto> messages)
    {
        _ids.Clear();
        Messages = messages;
        foreach (var pin in messages) _ids.Add(pin.Message.MessageId);
    }

    public void Clear()
    {
        _ids.Clear();
        Messages = [];
    }
}
