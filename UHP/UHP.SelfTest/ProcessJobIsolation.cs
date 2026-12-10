using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UHP.SelfTest;

/// <summary>
/// Windows Job Object support for UHP.SelfTest's own child processes -
/// this file, only. Never UHP.Core/UHP.Desktop itself: a real VM must keep
/// running after the user closes the app window, which
/// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE would break; this harness has the
/// opposite requirement - nothing it starts should ever outlive it.
///
/// Exists because a real riscv-emu.exe process leaked past a whole
/// finish.ps1 run (fix/guest-network's own manual verification, 2026-12-09):
/// selftest-unexpected-stop (see Program.cs) killed a process by
/// Process.GetProcessesByName("riscv-emu").FirstOrDefault() - a name match,
/// not a PID match - while an unrelated riscv-emu.exe (a leftover from a
/// completely separate manual test, not started by this harness at all)
/// happened to also be running. FirstOrDefault() had no way to tell them
/// apart, most likely killed the wrong one, and left its own actual test
/// subject orphaned. That call site is now PID-targeted (IVmService.
/// GetProcessId), which fixes this one spot; this class is the general
/// backstop for every OTHER process any scenario starts and forgets to
/// stop, including ones a future scenario adds. Putting THIS test process
/// itself in a job with KILL_ON_JOB_CLOSE means every process it spawns -
/// Windows puts a child in its parent's own job automatically unless the
/// child explicitly breaks away - dies the instant this process exits, for
/// ANY reason (a crash, an unhandled exception, Ctrl+C), not just the ones
/// each scenario remembers to ForceStop/Kill itself.
///
/// Deliberately sets ONLY KILL_ON_JOB_CLOSE, no breakaway limit of either
/// kind (JOB_OBJECT_LIMIT_BREAKAWAY_OK/_SILENT_BREAKAWAY_OK) - an earlier
/// version of this file set SILENT_BREAKAWAY_OK too, specifically so an
/// in-process helper could simulate a "foreign" process via
/// CREATE_BREAKAWAY_FROM_JOB for an isolation check. verify-job-object-
/// kill.ps1's own decisive test (run directly against this class, not
/// simulated) then showed real qemu-system-x86_64.exe/riscv-emu.exe
/// scenario children - started through plain Process.Start, never
/// requesting breakaway themselves - surviving this process being force-
/// killed, which is exactly the one guarantee this class exists for. With
/// no breakaway limit permitted at all now, nothing this process spawns
/// can ever leave the job, by construction - the simplest and strongest
/// version of the guarantee, matching Microsoft's own stated way to
/// "prevent breakaways of any kind". A genuinely foreign/unrelated process
/// for an isolation check must now be started from completely outside this
/// process (see verify-job-object-kill.ps1's own Start-ForeignRiscvEmu) -
/// nothing in-process can simulate one safely any more.
/// </summary>
public static class ProcessJobIsolation
{
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectBasicProcessIdList = 3;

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
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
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
    private static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInformationClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInformation, uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, uint cbJobObjectInformationLength, out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static IntPtr _job = IntPtr.Zero;

    /// <summary>True once EnableKillOnClose has successfully created and
    /// assigned the job - GetProcessIdsInJob and the "nothing leaked"
    /// assertion in Program.cs should both be skipped (not silently
    /// treated as passing) when this is false.</summary>
    public static bool Enabled => _job != IntPtr.Zero;

    /// <summary>Call once, as early as possible - before any scenario
    /// starts a process. Puts THIS SelfTest.exe process itself in a fresh
    /// Job Object with KILL_ON_JOB_CLOSE and no breakaway limit of any
    /// kind, so every process any scenario spawns afterward inherits
    /// membership automatically and unconditionally - nothing per-scenario
    /// needs to opt in, and nothing it starts can opt out. Returns a
    /// message to print; never throws. A failure here (e.g. this process
    /// is already in a job on a host that forbids nested jobs) degrades to
    /// the old behavior - whatever Force Stop/Kill each scenario already
    /// does on its own - not a crash, since nothing in this file's actual
    /// test assertions depends on this having succeeded.</summary>
    public static string EnableKillOnClose()
    {
        _job = CreateJobObjectW(IntPtr.Zero, null);
        if (_job == IntPtr.Zero)
            return $"ProcessJobIsolation: CreateJobObjectW failed (0x{Marshal.GetLastWin32Error():X}) - continuing without it";

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(_job); _job = IntPtr.Zero;
            return $"ProcessJobIsolation: SetInformationJobObject failed (0x{err:X}) - continuing without it";
        }
        if (!AssignProcessToJobObject(_job, Process.GetCurrentProcess().Handle))
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(_job); _job = IntPtr.Zero;
            return $"ProcessJobIsolation: AssignProcessToJobObject failed (0x{err:X}) - continuing without it (this host may forbid nested jobs)";
        }
        return "ProcessJobIsolation: enabled - every process this run spawns now dies with it (KILL_ON_JOB_CLOSE)";
    }

    /// <summary>Every PID currently a member of this job, including this
    /// SelfTest.exe process's own - so "nothing leaked" is "the only PID
    /// left is ours", not "the list is empty". Null if the job was never
    /// successfully created (Enabled is false) or the query itself failed.</summary>
    public static int[]? GetProcessIdsInJob()
    {
        if (_job == IntPtr.Zero) return null;
        // Far more than any SelfTest run has ever spawned at once -
        // generous headroom, not a tight fit.
        const int maxPids = 64;
        var headerSize = sizeof(uint) * 2;
        var size = headerSize + IntPtr.Size * maxPids;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(_job, JobObjectBasicProcessIdList, buf, (uint)size, out _))
                return null;
            var numInList = Marshal.ReadInt32(buf, 4);
            var result = new int[numInList];
            for (var i = 0; i < numInList; i++)
                result[i] = (int)Marshal.ReadIntPtr(buf, headerSize + i * IntPtr.Size);
            return result;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
