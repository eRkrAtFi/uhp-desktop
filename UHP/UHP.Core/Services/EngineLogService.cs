using System;
using System.IO;

namespace UHP.Core.Services;

/// <summary>Per-Environment diagnostic log under AppPaths.LogsDir -
/// `&lt;vmId&gt;.log` plus, once that grows past MaxLogFileBytes, a single
/// `&lt;vmId&gt;.log.old` backup (the previous generation is overwritten, never
/// kept further back than that - this is a diagnostic aid for "what did the
/// engine just do", not an audit trail).
///
/// Exists because VmProcessManager/RiscvEmuProcessManager's own startup/
/// shutdown timing lines used to go through Console.Error.WriteLine alone -
/// confirmed directly (2026-12-19, UHP_Desktop's own OutputType is WinExe,
/// no console ever attached when launched normally, e.g. a double-click or
/// Start Menu shortcut): the write does not throw or block, it simply has
/// nowhere to go. Every one of those lines was already being silently lost
/// in the real shipped app, for both engines, well before this existed -
/// this is the first time any of that diagnostic text is actually
/// retrievable from a normal run.
///
/// Both engines now route EVERY stderr line here (see
/// VmProcessManager/RiscvEmuProcessManager's own ReadStderrAsync-shaped
/// handling, #50) - never OutputReceived/the Console tab, which carries
/// guest console output only. A failed/premature-exit Start still
/// surfaces the real error text to the user, through its own
/// StartResult.Message/Recent Tasks path (each engine's own bounded
/// stderr tail - VmProcessManager.RunningVm.Stderr /
/// RunningRiscvEmu.Stderr) - this service has no filtering logic of its
/// own, it only ever writes what it is given.</summary>
public static class EngineLogService
{
    private const long MaxLogFileBytes = 1_000_000;
    private static readonly object Lock = new();

    public static string LogFilePathFor(string vmId) => Path.Combine(AppPaths.LogsDir, $"{vmId}.log");

    public static void AppendLine(string vmId, string line)
    {
        // Still also written to Console.Error - free (see this class's own
        // remarks: a write with nowhere to go does not throw or block) and
        // keeps today's actual debugging workflow intact: UHP.SelfTest and
        // any console-attached dev run already has these lines in its own
        // live scrollback, read directly (not by opening a file) to
        // diagnose real timing issues - see e.g. vision/NEXT.md's own
        // "sending cont" quotes. The log file is what makes the exact same
        // line retrievable in the one place that never had a console in
        // the first place - the real shipped app - not a replacement for
        // the console in a context that already has one.
        Console.Error.WriteLine(line);

        lock (Lock)
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            var path = LogFilePathFor(vmId);
            RotateIfTooLarge(path);
            try
            {
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch
            {
                // Diagnostic-only, never worth taking the engine down over -
                // same reasoning as every Console.Error.WriteLine call site
                // this replaces, which never checked for a write failure
                // either (there was no way to: Console.Error.WriteLine has
                // no return value to check).
            }
        }
    }

    /// <summary>One backup generation, not unbounded growth - a disk-full
    /// or permission failure here is swallowed the same way AppendLine's
    /// own catch is: losing the previous generation's backup is still
    /// better than throwing out of a diagnostic logging call.</summary>
    private static void RotateIfTooLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxLogFileBytes) return;
            var old = path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        catch
        {
        }
    }
}
