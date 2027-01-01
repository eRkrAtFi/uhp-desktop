using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UHP.Core.Services;

namespace UHP.SelfTest;

/// <summary>Test-only support for issue #72's CREATE_BREAKAWAY_FROM_JOB
/// coverage (see BreakawayProcessLauncher's own remarks for the feature
/// itself). Mirrors ProcessJobIsolation's own P/Invoke style/conventions,
/// but for a different, narrower purpose: ProcessJobIsolation wraps THIS
/// SelfTest.exe process itself in an orphan-preventing job that
/// deliberately never permits breakaway (see its own remarks on why).
/// This class does the opposite on purpose - puts a FRESH, otherwise-
/// unwrapped process into a job with a CHOSEN breakaway permission, then
/// runs BreakawayProcessLauncher.Start from inside it, proving the real
/// fix actually escapes (or, when denied, correctly reports the fallback)
/// rather than just compiling.
///
/// Must run as its own, separate OS process - Program.cs's own
/// "--job-breakaway-helper" mode, invoked via a fresh "dotnet
/// UHP.SelfTest.dll --job-breakaway-helper ..." (see its own call site),
/// never in-process as part of the main SelfTest run. Once the MAIN
/// SelfTest.exe process is wrapped in ProcessJobIsolation's own ambient
/// job (which it always is, very early in Program.cs), it can never leave
/// that job to join a different, unrelated one of its own - Windows has
/// no "remove from job" API at all, AssignProcessToJobObject only ever
/// adds a process to a job, never moves or removes one.</summary>
public static class JobBreakawayTestHelper
{
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInformationClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    /// <summary>Entry point for "--job-breakaway-helper &lt;true|false&gt;
    /// &lt;targetExe&gt; &lt;targetArgs...&gt;" - args[0] ("--job-breakaway-helper")
    /// already matched by Program.cs's own dispatch, not re-checked here.
    /// Deliberately never closes the job handle or kills the target itself:
    /// this process exiting (its own normal return from Main) closes the
    /// job's only handle, which is exactly what is under test - whether
    /// the target survives that or not.</summary>
    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.WriteLine("HELPER_ERROR=usage: --job-breakaway-helper <true|false> <targetExe> [targetArgs...]");
            return 1;
        }

        var allowBreakaway = args[1] == "true";
        var targetExe = args[2];
        var targetArgs = args.Skip(3).ToArray();

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            Console.WriteLine($"HELPER_ERROR=CreateJobObjectW failed (0x{Marshal.GetLastWin32Error():X})");
            return 1;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | (allowBreakaway ? JOB_OBJECT_LIMIT_BREAKAWAY_OK : 0),
            },
        };
        var infoSize = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, infoSize))
        {
            Console.WriteLine($"HELPER_ERROR=SetInformationJobObject failed (0x{Marshal.GetLastWin32Error():X})");
            return 1;
        }

        using (var currentProcess = Process.GetCurrentProcess())
        {
            if (!AssignProcessToJobObject(job, currentProcess.Handle))
            {
                Console.WriteLine($"HELPER_ERROR=AssignProcessToJobObject failed (0x{Marshal.GetLastWin32Error():X})");
                return 1;
            }
        }

        BreakawayProcessLauncher.StartedProcess started;
        try
        {
            started = BreakawayProcessLauncher.Start(targetExe, targetArgs, Path.GetDirectoryName(Path.GetFullPath(targetExe)) ?? Directory.GetCurrentDirectory());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"HELPER_ERROR=BreakawayProcessLauncher.Start threw: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"BREAKAWAY_SUCCEEDED={started.BreakawaySucceeded}");
        Console.WriteLine($"TARGET_PID={started.Process.Id}");
        Console.Out.Flush();
        return 0;
    }
}
