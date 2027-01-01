using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.SingleInstance;

/// <summary>Owns the desktop process mutex and forwards later activations through a named pipe.</summary>
public sealed class SingleInstanceCoordinator : IAsyncDisposable
{
    private static string ProfileSuffix => "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(DesktopDataDirectory.Root)).ToUpperInvariant())));

    private static string MutexName => "Local\\Rokat.Desktop.SingleInstance" + ProfileSuffix;
    private static string PipeName => "Rokat.Desktop.Activation" + ProfileSuffix;
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _listener;
    private readonly ConcurrentQueue<DesktopActivation> _pendingActivations = new();
    private readonly Lock _activationGate = new();
    private EventHandler<DesktopActivation>? _activationReceived;
    private bool _dispatchingActivations;
    private bool _released;

    private SingleInstanceCoordinator(Mutex mutex, string pipeName, DesktopActivation initialActivation)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        InitialActivation = initialActivation;
        _listener = ListenAsync(_cancellation.Token);
    }

    public DesktopActivation InitialActivation { get; }

    public event EventHandler<DesktopActivation>? ActivationReceived
    {
        add
        {
            lock (_activationGate)
            {
                _activationReceived += value;
            }

            DispatchPendingActivations();
        }
        remove
        {
            lock (_activationGate)
            {
                _activationReceived -= value;
            }
        }
    }

    /// <summary>Acquires the current-user instance and starts receiving activation commands with optional links.</summary>
    public static bool TryStart(DesktopActivation initialActivation, out SingleInstanceCoordinator? coordinator)
    {
        return TryStart(initialActivation, MutexName, PipeName, out coordinator);
    }

    internal static bool TryStart(DesktopActivation initialActivation, string mutexName, string pipeName,
        out SingleInstanceCoordinator? coordinator)
    {
        ArgumentNullException.ThrowIfNull(initialActivation);
        coordinator = null;
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(true, mutexName, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                ForwardToPrimary(initialActivation, pipeName);
                return false;
            }

            coordinator = new SingleInstanceCoordinator(mutex, pipeName, initialActivation);
            return true;
        }
        catch (AbandonedMutexException)
        {
            if (mutex is null) return false;
            coordinator = new SingleInstanceCoordinator(mutex, pipeName, initialActivation);
            return true;
        }
        catch
        {
            mutex?.Dispose();
            throw;
        }
    }

    private static void ForwardToPrimary(DesktopActivation activation, string pipeName)
    {
        ArgumentNullException.ThrowIfNull(activation);
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(750);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: false);
            writer.AutoFlush = true;
            writer.WriteLine(JsonSerializer.Serialize(activation,
                RokatDesktopJsonContext.Default.DesktopActivation));
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "ForwardDesktopActivation");
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        var listenerFailed = false;
        while (!cancellationToken.IsCancellationRequested)
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                listenerFailed = false;
                using var reader = new StreamReader(server, Encoding.UTF8, false,
                    leaveOpen: true);
                var payload = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                var activation = payload is null
                    ? null
                    : JsonSerializer.Deserialize(payload,
                        RokatDesktopJsonContext.Default.DesktopActivation);
                if (activation is null) continue;
                lock (_activationGate)
                {
                    _pendingActivations.Enqueue(activation);
                }

                DispatchPendingActivations();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (JsonException)
            {
            }
            catch (IOException error) when (!cancellationToken.IsCancellationRequested)
            {
                if (!listenerFailed)
                    Log.Logger.WriteSafeFailure(error, "ListenForDesktopActivation");
                listenerFailed = true;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
    }

    private void DispatchPendingActivations()
    {
        lock (_activationGate)
        {
            if (_dispatchingActivations || _activationReceived is null) return;
            _dispatchingActivations = true;
        }

        try
        {
            while (true)
            {
                EventHandler<DesktopActivation> handler;
                DesktopActivation activation;
                lock (_activationGate)
                {
                    if (_activationReceived is not { } current || !_pendingActivations.TryDequeue(out activation!))
                    {
                        _dispatchingActivations = false;
                        return;
                    }

                    handler = current;
                }

                handler.Invoke(this, activation);
            }
        }
        catch
        {
            lock (_activationGate)
            {
                _dispatchingActivations = false;
            }

            throw;
        }
    }

    /// <summary>Stops listening and releases the thread-affine mutex before awaiting listener shutdown.</summary>
    /// <remarks>The desktop entry point invokes this method on the same thread that acquired the mutex in <see cref="TryStart"/>.</remarks>
    public ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        if (_released) return new ValueTask(FinishShutdownAsync());
        _mutex.ReleaseMutex();
        _released = true;
        _mutex.Dispose();

        return new ValueTask(FinishShutdownAsync());
    }

    private async Task FinishShutdownAsync()
    {
        try
        {
            await _listener.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cancellation.Dispose();
        }
    }
}
