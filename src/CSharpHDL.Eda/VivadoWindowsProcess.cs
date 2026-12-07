using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CSharpHDL.Eda;

[SupportedOSPlatform("windows")]
internal static class VivadoWindowsProcess
{
    private const uint KillOnClose = 0x2000;
    private const uint ActiveProcessLimit = 0x0008;
    private const uint JobMemoryLimit = 0x0200;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const int BasicAccounting = 1;
    private const int ExtendedLimits = 9;
    private const uint WaitObject = 0;
    private static readonly IntPtr JobList = new(0x0002000D);

    internal static async Task<int> RunAsync(string launcher, string work, TimeSpan timeout,
        Action inspectWorkspace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (launcher.IndexOfAny(['%', '"', '\r', '\n']) >= 0)
            throw EdaJobFiles.Error("VivadoLauncherPath");
        string shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // Only the registered batch path is variable. All switches and redirected files
        // belong to this adapter. The shell never receives an argument from HDL or a plan.
        var command = new StringBuilder($"\"{shell}\" /d /v:off /s /c \"\"{launcher}\" -mode batch -nolog -nojournal -source stage.tcl <NUL >stdout.txt 2>stderr.txt\"");
        using SafeFileHandle job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        if (job.IsInvalid) throw NativeFailure("VivadoJobCreate");
        var limits = new ExtendedLimitInformation
        {
            Basic = new BasicLimitInformation { Flags = KillOnClose | ActiveProcessLimit | JobMemoryLimit, ProcessLimit = 32 },
            Memory = new UIntPtr(8_589_934_592UL)
        };
        if (!SetInformationJobObject(job, ExtendedLimits, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            throw NativeFailure("VivadoJobLimits");

        var watch = Stopwatch.StartNew();
        using SafeFileHandle process = StartInJob(job, shell, command, work);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (watch.Elapsed >= timeout) throw EdaJobFiles.Error("VivadoStageTimeout");
                inspectWorkspace();
                if (ActiveProcesses(job) == 0 && WaitForSingleObject(process, 0) == WaitObject)
                {
                    if (!GetExitCodeProcess(process, out uint exit)) throw NativeFailure("VivadoJobExit");
                    return unchecked((int)exit);
                }
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // The live job handle is the sole termination authority. It also kills
            // its children on owner loss, and no persisted PID participates.
            if (!TerminateJobObject(job, 1)) throw NativeFailure("VivadoTerminationUnconfirmed");
            var termination = Stopwatch.StartNew();
            while (ActiveProcesses(job) != 0 || WaitForSingleObject(process, 0) != WaitObject)
            {
                if (termination.Elapsed >= TimeSpan.FromSeconds(5))
                    throw EdaJobFiles.Error("VivadoTerminationUnconfirmed");
                await Task.Delay(25).ConfigureAwait(false);
            }
            throw;
        }
    }

    private static SafeFileHandle StartInJob(SafeFileHandle job, string shell, StringBuilder line, string work)
    {
        UIntPtr size = UIntPtr.Zero;
        _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == UIntPtr.Zero) throw NativeFailure("VivadoJobAttributeSize");
        IntPtr list = Marshal.AllocHGlobal(checked((int)size.ToUInt64()));
        bool initialized = false;
        IntPtr jobList = IntPtr.Zero;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw NativeFailure("VivadoJobAttributeInit");
            initialized = true;
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(list, 0, JobList, jobList, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw NativeFailure("VivadoJobAttributeBinding");
            var startup = new StartupInfoEx { Size = (uint)Marshal.SizeOf<StartupInfoEx>(), Attributes = list };
            if (!CreateProcess(shell, line, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfo | CreateNoWindow,
                IntPtr.Zero, work, ref startup, out ProcessInformation process))
                throw NativeFailure("VivadoJobStart");
            using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
            return new SafeFileHandle(process.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(list);
        }
    }

    private static uint ActiveProcesses(SafeFileHandle job)
    {
        if (!QueryInformationJobObject(job, BasicAccounting, out Accounting accounting,
            (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero)) throw NativeFailure("VivadoJobAccounting");
        return accounting.ActiveProcesses;
    }

    private static EdaJobException NativeFailure(string code) =>
        new(code, new Win32Exception(Marshal.GetLastPInvokeError()).Message);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ProcessLimit;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public ulong Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
        public UIntPtr ProcessMemory, Memory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, Processes, ActiveProcesses, TerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr security, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation limits, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out Accounting accounting, uint size, IntPtr length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, UIntPtr size,
        IntPtr old, IntPtr oldSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string work,
        ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
}
