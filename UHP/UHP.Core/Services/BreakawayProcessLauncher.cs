using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UHP.Core.Services;

/// <summary>Starts a VM's own engine process (qemu-system-*.exe,
/// riscv-emu.exe) the same way Process.Start(psi) with only
/// RedirectStandardError=true does - the one shape VmProcessManager and
/// RiscvEmuProcessManager both actually use - except requesting
/// CREATE_BREAKAWAY_FROM_JOB first (vision/NEXT.md's own "Known issue: a
/// VM child process can die with whatever job object its launcher happens
/// to be in", #72): Process.Start itself has no public API for creation
/// flags at all, so escaping an ambient Job Object genuinely requires the
/// raw CreateProcessW P/Invoke below, not something Process.Start can be
/// coaxed into. Windows never lets a process already assigned to a job
/// leave it afterward (AssignProcessToJobObject only ever adds a process
/// to a job, there is no "remove" call) - breakaway is a creation-time-only
/// decision, which is why this has to happen here, at the one moment the
/// process is actually created, rather than as a later fix-up once
/// Process.Start already ran.
///
/// If the calling process's own Job Object forbids breakaway
/// (JOB_OBJECT_LIMIT_BREAKAWAY_OK/_SILENT_BREAKAWAY_OK not set on it -
/// CreateProcessW then fails with ERROR_ACCESS_DENIED specifically for
/// this flag), this falls back to starting the process exactly as before
/// this PR (no breakaway requested at all) rather than failing the whole
/// VM start outright - StartedProcess.BreakawaySucceeded tells the caller
/// which happened, so it can log a warning and surface it to the user
/// (see VmProcessManager.StartAsync/RiscvEmuProcessManager.StartAsync's
/// own remarks at their call sites) instead of the VM silently failing to
/// survive a job closing later with no explanation at all. If the calling
/// process is not in any Job Object to begin with, or is in one that does
/// permit breakaway, CREATE_BREAKAWAY_FROM_JOB is simply a no-op per its
/// own documented contract - BreakawaySucceeded is still reported true in
/// that case, since nothing was denied.
///
/// A Process object obtained via Process.Start() wires its own
/// StandardError/BeginErrorReadLine machinery during that same call -
/// Process.GetProcessById(pid), the only way to attach a managed Process
/// object to a process this class creates directly, does not (and cannot
/// retroactively - those properties check a private "was this redirected
/// by MY OWN Start() call" flag that a process obtained by PID alone never
/// has set). StartedProcess.StandardError is this class's own replacement:
/// a StreamReader wrapping the exact same pipe handle the child's own
/// stderr was pointed at, for the caller to read however it already reads
/// process.StandardError today (VmProcessManager's own ErrorDataReceived-
/// shaped loop, RiscvEmuProcessManager's own ReadStderrAsync - neither
/// actually depends on the StreamReader instance coming from
/// Process.StandardError specifically, just on getting one at all).
///
/// Deliberately narrow: this supports exactly the one process shape both
/// call sites need (no window, stderr redirected, stdout/stdin given no
/// handle at all, the calling process's own environment inherited
/// unchanged) - not a general Process.Start replacement for every
/// possible ProcessStartInfo combination, which this app has no other
/// use for.
///
/// Inheritance is restricted to exactly the stderr pipe's write handle,
/// via a PROC_THREAD_ATTRIBUTE_HANDLE_LIST (STARTUPINFOEX) - found
/// directly, 2027-01-01: an earlier version of this class passed the
/// CALLING process's own GetStdHandle(STD_OUTPUT_HANDLE)/STD_INPUT_HANDLE
/// through with bInheritHandles=true and no attribute list, matching
/// what .NET's own Process.Start does internally for a non-redirected
/// stream - but that also hands the child its own inheritable copy of
/// WHATEVER those handles happen to be. When the calling process's own
/// stdout is itself a redirected pipe (confirmed directly: UHP.SelfTest's
/// own breakaway-helper sub-process has its stdout piped back to the
/// main SelfTest run) and the child this class starts outlives that
/// calling process (exactly what CREATE_BREAKAWAY_FROM_JOB is for), the
/// child keeps that inherited pipe-write-handle open forever - so the
/// read on the OTHER end never sees EOF. Confirmed hanging a real
/// UHP.SelfTest run for over an hour before being found and killed by
/// PID. bInheritHandles stays true (still needed for the one handle that
/// IS meant to inherit), but PROC_THREAD_ATTRIBUTE_HANDLE_LIST makes that
/// explicit allow-list the only handle that Windows will actually hand to
/// the child, regardless of whatever else the calling process happens to
/// have open and marked inheritable.</summary>
public static class BreakawayProcessLauncher
{
    public readonly record struct StartedProcess(
        Process Process,
        StreamReader StandardError,
        bool BreakawaySucceeded,
        /// <summary>Null when BreakawaySucceeded - otherwise why, safe to
        /// log/show to the user as-is.</summary>
        string? BreakawayDeniedReason);

    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int HANDLE_FLAG_INHERIT = 1;
    private const int ERROR_ACCESS_DENIED = 5;
    private static readonly IntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = (IntPtr)0x00020002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern bool DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    public static StartedProcess Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var pipeSecurity = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
        if (!CreatePipe(out var stderrReadHandle, out var stderrWriteHandle, ref pipeSecurity, 0))
            throw new InvalidOperationException($"CreatePipe failed (0x{Marshal.GetLastWin32Error():X}).");
        // Only the write end is meant to be inherited into THIS child -
        // clearing inheritance on the parent's own read-end handle stops a
        // later, unrelated child (e.g. qemu-img via DiskImageService) from
        // silently inheriting it too and keeping it open after this one's
        // own child exits, which would otherwise break EOF detection here.
        SetHandleInformation(stderrReadHandle, HANDLE_FLAG_INHERIT, 0);

        // See this class's own remarks for why: an explicit allow-list of
        // exactly one handle (the stderr pipe's write end), rather than
        // bInheritHandles=true alone - which would let ANY inheritable
        // handle this process happens to have open (including, once,
        // whatever its own stdout/stdin pointed at) leak into the child.
        // Documented two-call pattern: the first call, with lpAttributeList
        // null, is EXPECTED to return false (ERROR_INSUFFICIENT_BUFFER) -
        // its only job is to write the required buffer size into
        // handleListSize, not to actually initialize anything yet.
        var handleListSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref handleListSize);
        if (handleListSize == IntPtr.Zero)
        {
            CloseHandle(stderrReadHandle); CloseHandle(stderrWriteHandle);
            throw new InvalidOperationException($"InitializeProcThreadAttributeList (size query) failed (0x{Marshal.GetLastWin32Error():X}).");
        }

        var attributeList = Marshal.AllocHGlobal(handleListSize);
        var inheritedHandles = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref handleListSize))
            {
                CloseHandle(stderrReadHandle); CloseHandle(stderrWriteHandle);
                throw new InvalidOperationException($"InitializeProcThreadAttributeList failed (0x{Marshal.GetLastWin32Error():X}).");
            }

            Marshal.WriteIntPtr(inheritedHandles, stderrWriteHandle);
            if (!UpdateProcThreadAttribute(attributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inheritedHandles, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                CloseHandle(stderrReadHandle); CloseHandle(stderrWriteHandle);
                throw new InvalidOperationException($"UpdateProcThreadAttribute failed (0x{Marshal.GetLastWin32Error():X}).");
            }

            var startupInfo = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    dwFlags = STARTF_USESTDHANDLES,
                    hStdError = stderrWriteHandle,
                    // No handle at all for stdout/stdin - this process has
                    // no use for either, and (see this class's own
                    // remarks) passing the calling process's own std
                    // handles through is exactly what leaked a redirected
                    // pipe into a long-lived child before this fix.
                    hStdOutput = IntPtr.Zero,
                    hStdInput = IntPtr.Zero,
                },
                lpAttributeList = attributeList,
            };

            var commandLine = BuildCommandLine(fileName, arguments);
            var ok = CreateProcessW(fileName, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB | EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, workingDirectory, ref startupInfo, out var processInfo);

            bool breakawaySucceeded;
            string? deniedReason = null;
            if (ok)
            {
                breakawaySucceeded = true;
            }
            else
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_ACCESS_DENIED)
                {
                    CloseHandle(stderrReadHandle); CloseHandle(stderrWriteHandle);
                    throw new InvalidOperationException($"CreateProcessW failed (0x{err:X}).");
                }

                breakawaySucceeded = false;
                deniedReason = "this process's own Job Object does not permit CREATE_BREAKAWAY_FROM_JOB " +
                    "(ERROR_ACCESS_DENIED) - this VM will be terminated if that Job Object closes, instead of surviving it";

                // CreateProcessW can have mutated the command-line buffer in
                // place even on this failed attempt (documented quirk of the
                // mutable-LPWSTR contract) - rebuilt fresh for the retry
                // rather than trusting whatever state it left behind. The
                // attribute list/STARTUPINFOEX are unaffected by a failed
                // call and are reused as-is.
                var retryCommandLine = BuildCommandLine(fileName, arguments);
                if (!CreateProcessW(fileName, retryCommandLine, IntPtr.Zero, IntPtr.Zero, true,
                        CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, workingDirectory, ref startupInfo, out processInfo))
                {
                    var err2 = Marshal.GetLastWin32Error();
                    CloseHandle(stderrReadHandle); CloseHandle(stderrWriteHandle);
                    throw new InvalidOperationException($"CreateProcessW failed (0x{err2:X}).");
                }
            }

            // The child now holds its own, inherited copy of the write end -
            // this process's own copy must close too, or the read end would
            // never see EOF once the child itself exits (a pipe is only
            // "closed" once every handle to its write end, in every process,
            // is gone).
            CloseHandle(stderrWriteHandle);
            CloseHandle(processInfo.hThread);

            var process = Process.GetProcessById(processInfo.dwProcessId);
            // Process.GetProcessById already opened its own handle with
            // whatever access it needs - the one CreateProcessW itself
            // returned is no longer needed from here.
            CloseHandle(processInfo.hProcess);

            var stream = new FileStream(new SafeFileHandle(stderrReadHandle, ownsHandle: true), FileAccess.Read);
            var reader = new StreamReader(stream);

            return new StartedProcess(process, reader, breakawaySucceeded, deniedReason);
        }
        finally
        {
            if (attributeList != IntPtr.Zero) DeleteProcThreadAttributeList(attributeList);
            Marshal.FreeHGlobal(attributeList);
            Marshal.FreeHGlobal(inheritedHandles);
        }
    }

    private static StringBuilder BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendArgument(sb, fileName);
        foreach (var a in arguments) AppendArgument(sb, a);
        return sb;
    }

    /// <summary>Microsoft's own documented argv quoting rules for a
    /// Windows command line (the same algorithm .NET's own Process.Start
    /// applies internally to ProcessStartInfo.ArgumentList) - reproduced
    /// here because CreateProcessW takes one flat command-line string,
    /// not a list, and this app's own checkout path already has both
    /// spaces and non-ASCII characters ("claude projects",
    /// "reverse engeneering qemu") that a naive join would corrupt.</summary>
    private static void AppendArgument(StringBuilder sb, string argument)
    {
        if (sb.Length != 0) sb.Append(' ');

        if (argument.Length != 0 && ContainsNoWhitespaceOrQuotes(argument))
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        var idx = 0;
        while (idx < argument.Length)
        {
            var c = argument[idx++];
            if (c == '\\')
            {
                var numBackslash = 1;
                while (idx < argument.Length && argument[idx] == '\\') { idx++; numBackslash++; }

                if (idx == argument.Length)
                    sb.Append('\\', numBackslash * 2);
                else if (argument[idx] == '"')
                {
                    sb.Append('\\', numBackslash * 2 + 1);
                    sb.Append('"');
                    idx++;
                }
                else
                    sb.Append('\\', numBackslash);
            }
            else if (c == '"')
            {
                sb.Append('\\').Append('"');
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append('"');
    }

    private static bool ContainsNoWhitespaceOrQuotes(string s)
    {
        foreach (var c in s)
            if (char.IsWhiteSpace(c) || c == '"') return false;
        return true;
    }
}
