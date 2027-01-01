using System.ComponentModel;
using System.Runtime.InteropServices;
using Rokat.GameActivity;
using Windows.Win32;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.Threading;

namespace Rokat.Platform.Windows.GameActivity;

/// <summary>Reads local process metadata without module enumeration and validates cached paths against kernel creation times.</summary>
public sealed class WindowsGameProcessScanner : IGameProcessScanner
{
    private const int MaximumCachedProcesses = 4096;
    private static readonly TimeSpan FailedPathRetry = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly Dictionary<uint, ProcessMetadata> _metadata = [];

    public async Task<IReadOnlyList<GameProcessSnapshot>> ScanAsync(Func<int, string, bool> needsMetadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(needsMetadata);
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Scan(needsMetadata, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private unsafe List<GameProcessSnapshot> Scan(Func<int, string, bool> needsMetadata,
        CancellationToken token)
    {
        using var snapshot =
            PInvoke.CreateToolhelp32Snapshot_SafeHandle(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS,
                0); // TH32CS_SNAPPROCESS, no modules.
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var entry = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
        if (!PInvoke.Process32FirstW(snapshot, ref entry))
        {
            var error = Marshal.GetLastPInvokeError();
            const int errorNoMoreFiles = 18;
            return error == errorNoMoreFiles ? [] : throw new Win32Exception(error);
        }

        _ = PInvoke.GetWindowThreadProcessId(PInvoke.GetForegroundWindow(), out var foregroundPid);
        var seenCandidates = new HashSet<uint>();
        var result = new List<GameProcessSnapshot>();
        var now = DateTimeOffset.UtcNow;
        do
        {
            token.ThrowIfCancellationRequested();
            var pid = entry.th32ProcessID;
            if (pid is 0 or > int.MaxValue) continue;
            var name = entry.szExeFile.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            string? path = null;
            DateTimeOffset? startedAt = null;
            if (needsMetadata((int)pid, name))
            {
                seenCandidates.Add(pid);
                using var process =
                    PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (ReadCreationTime(process) is { } creation)
                {
                    startedAt = new DateTimeOffset(DateTime.FromFileTimeUtc(creation));
                    // PID alone is never a cache hit. If identity cannot be read,
                    // discard the old entry even when the PID is still present.
                    if (_metadata.TryGetValue(pid, out var cached) && cached.Creation == creation &&
                        (cached.Path is not null || now < cached.RetryAfter))
                    {
                        path = cached.Path;
                        _metadata[pid] = cached with { LastSeen = now };
                    }
                    else
                    {
                        path = ReadPath(process);
                        if (_metadata.Count >= MaximumCachedProcesses && !_metadata.ContainsKey(pid))
                            _metadata.Remove(_metadata.MinBy(pair => pair.Value.LastSeen).Key);
                        _metadata[pid] = new ProcessMetadata(creation, path, now + FailedPathRetry, now);
                    }
                }
                else
                {
                    _metadata.Remove(pid);
                }
            }

            var executable = path is null ? name : Path.GetFileName(path);
            result.Add(new GameProcessSnapshot((int)pid, executable, path, startedAt, pid == foregroundPid));
        } while (PInvoke.Process32NextW(snapshot, ref entry));

        var lastError = Marshal.GetLastPInvokeError();
        if (lastError != 18) throw new Win32Exception(lastError);
        foreach (var pid in _metadata.Keys.Where(pid => !seenCandidates.Contains(pid)).ToArray())
            _metadata.Remove(pid);
        return result;
    }

    public bool IsCurrentProcess(int processId, DateTimeOffset startedAt)
    {
        if (processId <= 0) return false;
        using var process = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false, (uint)processId);
        return ReadCreationTime(process) is { } creation &&
               new DateTimeOffset(DateTime.FromFileTimeUtc(creation)) == startedAt;
    }

    private static long? ReadCreationTime(SafeHandle process)
    {
        if (process.IsInvalid || !PInvoke.GetProcessTimes(process, out var created, out _, out _, out _)) return null;
        return unchecked((long)(((ulong)(uint)created.dwHighDateTime << 32) | (uint)created.dwLowDateTime));
    }

    private static string? ReadPath(SafeHandle process)
    {
        Span<char> buffer = stackalloc char[1024];
        var length = (uint)buffer.Length;
        if (PInvoke.QueryFullProcessImageName(process, 0, buffer, ref length))
            return new string(buffer[..(int)length]);
        if (Marshal.GetLastPInvokeError() != 122) return null; // ERROR_INSUFFICIENT_BUFFER
        buffer = new char[32768];
        length = (uint)buffer.Length;
        return PInvoke.QueryFullProcessImageName(process, 0, buffer, ref length)
            ? new string(buffer[..(int)length])
            : null;
    }

    private sealed record ProcessMetadata(
        long Creation,
        string? Path,
        DateTimeOffset RetryAfter,
        DateTimeOffset LastSeen);
}
