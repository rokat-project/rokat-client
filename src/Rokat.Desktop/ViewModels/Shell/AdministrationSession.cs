using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Connections;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the active administrator's access refreshes, subscription and cancellation lifetime.</summary>
internal sealed class AdministrationSession : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly ILogger _logger;
    private readonly EventHandler _accessChanged;
    private SessionTokenResponse? _credentials;

    public AdministrationSession(ServerContextEntry owner, AdministrationClient client, ILogger logger,
        EventHandler accessChanged, CancellationToken lifetime)
    {
        Owner = owner;
        Client = client;
        ProfileId = owner.UserId;
        _credentials = owner.Context.Session;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Token = _lifetime.Token;
        _logger = logger;
        _accessChanged = accessChanged;
        Client.StateChanged += _accessChanged;
    }

    public ServerContextEntry Owner { get; }
    public AdministrationClient Client { get; }
    public Guid ProfileId { get; }
    public CancellationToken Token { get; }
    public bool IsCancellationRequested => Token.IsCancellationRequested;

    public void RefreshCredentials()
    {
        if (ReferenceEquals(_credentials, Owner.Context.Session)) return;
        _credentials = Owner.Context.Session;
        _ = RefreshAccessAsync();
    }

    public async Task RefreshAccessAsync()
    {
        try { await Client.RefreshAccessAsync(Token); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception exception) { _logger.WriteSafeFailure(exception, "RestoreAdministration"); }
    }

    public void Dispose()
    {
        Client.StateChanged -= _accessChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
