using System.ComponentModel;

namespace Rokat.Client.Core.Connections;

/// <summary>Represents one independently restorable server context exposed to desktop UI.</summary>
public sealed class ServerContextEntry : INotifyPropertyChanged
{
    internal ServerContextEntry(ServerContext context, bool isEnabled, string? errorCode = null)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        IsEnabled = isEnabled;
        ErrorCode = errorCode;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ServerContext Context { get; private set; }
    public ServerContextKey Key => new(Context.InstanceId, Context.ServerAddress);
    public Uri ServerAddress => Context.ServerAddress;
    public Guid InstanceId => Context.InstanceId;
    public string DisplayName => Context.DisplayName;
    public string ServerName => Context.ServerName;
    public bool SetupRequired => Context.SetupRequired;
    public Guid UserId => Context.UserId;
    public ServerContextState State => Context.State;
    public string? ErrorCode { get; private set; }
    public bool IsEnabled { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsConnected => State == ServerContextState.Connected;

    internal void Update(ServerContext context, bool isEnabled, string? errorCode)
    {
        ArgumentNullException.ThrowIfNull(context);
        // A delayed action may hold this entry and read its current session at a later time.
        // Sessions can refresh, but an entry must never become a different server or address.
        if (context.InstanceId != Context.InstanceId || context.ServerAddress != Context.ServerAddress ||
            Context.ServerIdentityKey is { } previousKey && context.ServerIdentityKey != previousKey)
            throw new InvalidOperationException("A server context entry cannot change identity.");
        Context = context;
        IsEnabled = isEnabled;
        ErrorCode = errorCode;
        OnPropertyChanged(string.Empty);
    }

    internal void SetActive(bool isActive)
    {
        if (IsActive == isActive) return;
        IsActive = isActive;
        OnPropertyChanged(nameof(IsActive));
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
