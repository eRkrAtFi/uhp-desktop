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
/// call sites need (no window, stderr redirected, stdout/stdin left alone,
/// the calling process's own environment inherited unchanged) - not a
/// general Process.Start replacement for every possible ProcessStartInfo
/// combination, which this app has no other use for.</summary>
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
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int HANDLE_FLAG_INHERIT = 1;
    private const int ERROR_ACCESS_DENIED = 5;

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
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int nStdHandle);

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

        var startupInfo = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESTDHANDLES,
            hStdError = stderrWriteHandle,
            // Not redirected - same as today's plain Process.Start(psi)
            // with RedirectStandardOutput/Input left at their own false
            // default. .NET's own Process.Start passes the CALLING
            // process's own std handles through explicitly for any stream
            // not redirected, as soon as STARTF_USESTDHANDLES is set at
            // all for even one of the three - this matches that exactly,
            // whatever GetStdHandle happens to return for a GUI-subsystem
            // caller with no console of its own (typically null, same
            // practical effect either way).
            hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE),
            hStdInput = GetStdHandle(STD_INPUT_HANDLE),
        };

        var commandLine = BuildCommandLine(fileName, arguments);
        var ok = CreateProcessW(fileName, commandLine, IntPtr.Zero, IntPtr.Zero, true,
            CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB, IntPtr.Zero, workingDirectory, ref startupInfo, out var processInfo);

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
            // rather than trusting whatever state it left behind.
            var retryCommandLine = BuildCommandLine(fileName, arguments);
            if (!CreateProcessW(fileName, retryCommandLine, IntPtr.Zero, IntPtr.Zero, true,
                    CREATE_NO_WINDOW, IntPtr.Zero, workingDirectory, ref startupInfo, out processInfo))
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
