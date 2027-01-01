using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rokat.PortableUpdate;

/// <summary>Terminates only the launcher-owned trial if its supervisor exits before confirmation.</summary>
internal sealed partial class PortableTrialJob : IDisposable
{
    private const uint KillOnClose = 0x2000;
    private const uint SilentBreakaway = 0x1000;
    private readonly SafeFileHandle _job;
    private readonly SafeProcessHandle _processHandle;
    public Process Process { get; }

    private PortableTrialJob(SafeFileHandle job, SafeProcessHandle processHandle, Process process)
    { _job = job; _processHandle = processHandle; Process = process; }

    public static PortableTrialJob Start(string executable, IReadOnlyList<string> arguments, string root, string token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        PortableUpdateStore.RejectLinks(executable);
        if (!File.Exists(executable)) throw new FileNotFoundException("Portable executable not found.", executable);
        var job = CreateJobObject(0, 0);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
        nint attributes = 0, jobList = 0, application = 0, command = 0, environment = 0, working = 0;
        var attributesInitialized = false;
        try
        {
            SetLimits(job, KillOnClose | SilentBreakaway);
            nuint size = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(checked((nint)size));
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            attributesInitialized = true;
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            // Assign the job at process creation, so a supervisor crash cannot orphan the trial.
            if (!UpdateProcThreadAttribute(attributes, 0, 0x2000D, jobList, (nuint)IntPtr.Size, 0, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.Environment.Remove(PortableUpdateEnvironment.SkipVariable);
            start.Environment[PortableUpdateEnvironment.RootVariable] = root;
            start.Environment[PortableUpdateEnvironment.TokenVariable] = token;
            var variables = string.Join('\0', start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
            var commandLine = string.Join(" ", new[] { executable }.Concat(arguments).Select(QuoteArgument));
            application = Marshal.StringToHGlobalUni(executable);
            command = Marshal.StringToHGlobalUni(commandLine);
            environment = Marshal.StringToHGlobalUni(variables);
            working = Marshal.StringToHGlobalUni(Environment.CurrentDirectory);
            var startup = new StartupInfoEx { Startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfoEx>() }, Attributes = attributes };
            if (!CreateProcess(application, command, 0, 0, false, 0x80400, environment, working, ref startup, out var created))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var processHandle = new SafeProcessHandle(created.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(created.Thread, ownsHandle: true);
            try
            {
                var process = Process.GetProcessById(checked((int)created.ProcessId));
                _ = process.SafeHandle; // Pin this specific process until the trial is resolved.
                return new PortableTrialJob(job, processHandle, process);
            }
            catch { processHandle.Dispose(); throw; }
        }
        catch { job.Dispose(); throw; }
        finally
        {
            if (attributesInitialized) DeleteProcThreadAttributeList(attributes);
            foreach (var pointer in new[] { attributes, jobList, application, command, environment, working })
                if (pointer != 0) Marshal.FreeHGlobal(pointer);
            GC.KeepAlive(job);
        }
    }

    public void Disarm() => SetLimits(_job, SilentBreakaway);

    public void Stop()
    {
        // The native handle comes directly from CreateProcess and cannot refer to a reused PID.
        if (!Process.HasExited && !TerminateProcess(_processHandle, 1) && !Process.HasExited)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!Process.WaitForExit(10_000)) throw new IOException("The owned update trial did not stop.");
    }

    public void Dispose()
    {
        _job.Dispose();
        _processHandle.Dispose();
        Process.Dispose();
    }

    private static string QuoteArgument(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    slashes++; continue;
                case '"':
                    result.Append('\\', slashes * 2 + 1);
                    break;
                default:
                    result.Append('\\', slashes);
                    break;
            }
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static void SetLimits(SafeFileHandle job, uint flags)
    {
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = flags } };
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits limits, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(nint application, nint command, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, nint directory,
        ref StartupInfoEx startup, out ProcessInformation process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
