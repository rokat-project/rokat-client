namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the active window's file dialogs and rejects results from retired windows.</summary>
internal sealed class DirectFilePickerSession
{
    private object? _owner;
    public CancellationToken Lifetime { get; private set; }
    public Func<CancellationToken, Task<string[]>>? Offer { get; private set; }
    public Func<CancellationToken, Task<string?>>? Save { get; private set; }

    public void Attach(object owner, Func<CancellationToken, Task<string[]>> offer,
        Func<CancellationToken, Task<string?>> save, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(save);
        _owner = owner;
        Lifetime = lifetime;
        Offer = offer;
        Save = save;
    }

    public void Detach(object owner)
    {
        if (ReferenceEquals(_owner, owner)) Clear();
    }

    public void Clear()
    {
        _owner = null;
        Offer = null;
        Save = null;
        Lifetime = CancellationToken.None;
    }
}
