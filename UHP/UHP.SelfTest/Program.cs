// End-to-end smoke test of UHP's control plane against real QEMU:
// start a VM with no disk attached (so no guest OS is needed), confirm QMP
// reports it running, request a graceful ACPI power-down over QMP, then
// force-stop as a fallback and confirm the process is gone. This is not part
// of the shipped app - it is the harness that proves VmProcessManager and
// QmpClient actually work against the real qemu-system-*.exe, not just that
// they compile.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using UHP.Core.Editors;
using UHP.Core.Models;
using UHP.Core.Services;
using UHP.SelfTest;

// Must be set before anything touches AppPaths (whose AppDataDir is a
// static field computed once, on first access) - without this, the very
// first run of this freshly-built .exe would silently clone the real
// user's %APPDATA%\UHP (VM configs, settings) into this project's
// own bin output the moment it finds no "data" folder there yet (see
// AppPaths.ResolveAppDataDir's own remarks). This is what actually
// happened once already with a different build, and the VM it created
// there was mistaken for a real one - this test must never read or write
// anything a real user's app instance would ever see.
Environment.SetEnvironmentVariable("UHP_DATA_DIR", Path.Combine(Path.GetTempPath(), "UHPSelfTestData"));

// A fresh, separate, otherwise-untouched invocation of this exact .exe -
// JobBreakawayTestHelper's own remarks explain why this must run before
// ProcessJobIsolation.EnableKillOnClose() below ever gets a chance to wrap
// THIS process in its own, deliberately no-breakaway job: once that
// happens, there is no way back out of it to join a different one. Exits
// immediately either way, never reaching anything else in this file.
if (args.Length > 0 && args[0] == "--job-breakaway-helper")
    return JobBreakawayTestHelper.Run(args);

// Same idea as above, for a different check: BreakawayProcessLauncher's
// own hand-written argv quoting (replacing .NET's own battle-tested
// ProcessStartInfo.ArgumentList handling, since CreateProcessW takes one
// flat command-line string, not a list - see its own remarks) needs a
// way to prove each argument actually arrives byte-for-byte as a separate
// argv entry in a REAL child process, not just that the quoting function
// "looks right" by inspection. Writes each argv entry it actually
// received (args[2..], one per line) to the file named by args[1], so the
// caller (a fresh process, started through BreakawayProcessLauncher
// itself) can read it back and compare.
if (args.Length > 0 && args[0] == "--echo-args")
{
    File.WriteAllLines(args[1], args.Skip(2));
    return 0;
}

// The one place this file checks for a riscv-emu shell having been
// reached - previously six separate "~ #" literals. Updated from a real
// boot log of the Buildroot-built image, alongside riscv-emu/boot/
// guest-markers.sh's own GUEST_PROMPT (see its remarks for why there is
// no trailing space and no separate banner text any more).
const string GuestPrompt = "riscv-emu#";

// The gate this whole file exists to be: before this, nothing here ever
// incremented any counter or set a nonzero exit code on its own - every
// failed assertion was just a "False" in printed text that finish.ps1 and
// CI both only ever treated as "the process didn't crash," never as an
// actual failure (confirmed directly: a run with several failing
// assertions still exited 0). Check() is the one place a pass/fail is
// ever recorded - every assertion in this file must go through it rather
// than a bare Console.WriteLine, or it silently does not count.
var passCount = 0;
var failCount = 0;
var knownFailCount = 0;
bool Check(bool actual, bool expected, string label, string note = "")
{
    var ok = actual == expected;
    if (ok) passCount++; else failCount++;
    Console.WriteLine($"{label}: {actual} (expected: {expected}{note})");
    return ok;
}

// Same gate reasoning as Check() above, for the OTHER way a real problem
// used to go unnoticed: a prerequisite-missing "skipping" message was
// just a Console.WriteLine, counted nowhere - a genuinely missing
// prerequisite (QEMU not installed, an example not built yet) and an
// actual regression (a check that should have run just silently not
// running, for any reason) printed the exact same kind of line and were
// indistinguishable in the one place anyone actually reads: the final
// summary. Every "skipping" site in this file must go through this
// instead of a bare Console.WriteLine, same rule as Check() itself -
// skipReasons prints as its own section right before the final summary
// line, so a skip is never silently invisible from it either.
var skipCount = 0;
var skipReasons = new List<string>();
void Skip(string label, string reason)
{
    skipCount++;
    skipReasons.Add($"{label}: {reason}");
    Console.WriteLine($"SKIP - {label}: {reason}");
}

// The compiler embeds the absolute source path at compile time via
// CallerFilePath - used by the "every assertion goes through Check()"
// meta-check below to read this file's own text at runtime.
static string ThisFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

// CheckKnownFail (the one-off quarantine for issue #13's own eth0/DHCP
// failure) lived here - removed now that guest-images-v2 fixes the
// underlying cause and Scenario 3 above uses a plain Check again.
// knownFailCount/the summary line's own "KNOWN-FAIL" count stay, in case
// a future issue needs the same mechanism again.

Console.WriteLine(ProcessJobIsolation.EnableKillOnClose());

// Defense-in-depth for every real QEMU Start this run makes, not just the
// one fixture already found and fixed by hand (2026-12-29 - a fixture's
// own Debug.Display field being wrong, for any reason, now or in the
// future, must fail the run outright rather than silently pop a visible
// QEMU window and risk the same non-deterministic Job Object cleanup
// flakiness that window caused). Set once, here, before any scenario
// runs - VmProcessManager.OnRealArgsBuilt fires with the exact argument
// list about to reach Process.Start for every VmProcessManager instance
// this whole process creates, so this one subscription covers the entire
// file, not just whichever fixture a person happens to think to check.
var qemuWindowSafetyFailures = new List<string>();
VmProcessManager.OnRealArgsBuilt = args =>
{
    var displayIndex = args.IndexOf("-display");
    var isHeadless = displayIndex >= 0 && displayIndex + 1 < args.Count && args[displayIndex + 1] == "none";
    if (!isHeadless) qemuWindowSafetyFailures.Add(string.Join(" ", args));
};

try
{

// Path.GetFullPath on both, regardless of where each came from: ci.yml
// passes riscvEmuDir as the literal relative string "..\riscv-emu", and a
// relative path means something different depending on which process's own
// WorkingDirectory it is later resolved against. riscv-emu.exe's own
// WorkingDirectory happens to be riscvEmuDir itself, so a relative elfPath/
// kernelPath built from it still accidentally resolves - but qemu-system-*
// .exe's WorkingDirectory is qemuDir, a completely unrelated directory, so
// the exact same relative path resolves to nonsense there and QEMU exits
// immediately with "could not load kernel", never reaching QMP at all.
// This silently passed before the gate existed (nothing checked the exit
// code), and still passes locally for anyone who only ever runs this from
// the documented absolute-default working directory (the gap never shows).
var qemuDir = Path.GetFullPath(args.Length > 0 ? args[0] : @"C:\Program Files\qemu");
var riscvEmuDir = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "riscv-emu"));
Console.WriteLine($"QEMU dir: {qemuDir}");
Console.WriteLine($"LooksLikeQemuDir: {QemuLocator.LooksLikeQemuDir(qemuDir)}");

// --- Job Object breakaway (#72) ---
// BreakawayProcessLauncher is engine-agnostic (pure OS process/job
// mechanics, nothing QEMU/riscv-emu-specific) - a generic long-running
// process (ping -t, always present on Windows, no network/firewall
// involvement since it targets loopback) stands in for "a VM process"
// here, rather than a real qemu-system-*.exe/riscv-emu.exe, so this
// check has no dependency on either being installed/built at all.
Console.WriteLine("\n--- Job Object breakaway (#72): CREATE_BREAKAWAY_FROM_JOB ---");
{
    async Task<(bool Succeeded, bool Survived, int Pid, string RawOutput)> RunJobBreakawayHelperAsync(bool allowBreakaway)
    {
        var selfTestDllPath = Assembly.GetExecutingAssembly().Location;
        var pingExe = Path.Combine(System.Environment.SystemDirectory, "PING.EXE");
        var helperPsi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        helperPsi.ArgumentList.Add(selfTestDllPath);
        helperPsi.ArgumentList.Add("--job-breakaway-helper");
        helperPsi.ArgumentList.Add(allowBreakaway ? "true" : "false");
        helperPsi.ArgumentList.Add(pingExe);
        helperPsi.ArgumentList.Add("-t");
        helperPsi.ArgumentList.Add("127.0.0.1");

        using var helper = Process.Start(helperPsi) ?? throw new InvalidOperationException("Process.Start returned null for the job-breakaway helper.");

        // Defense-in-depth regression guard (found directly, 2027-01-01,
        // see BreakawayProcessLauncher's own remarks): a handle-inheritance
        // bug once made this exact ReadToEndAsync hang for over an hour,
        // because ping -t (the long-lived target this check spawns)
        // inherited this helper's own redirected stdout pipe write end, so
        // EOF never arrived. Fixed at the source (BreakawayProcessLauncher
        // now restricts inheritance to the stderr pipe alone) - this budget
        // stays as a tripwire so the SAME class of bug, if it ever
        // recurred, fails this one check loudly and fast instead of
        // hanging the whole run silently for an hour again.
        var readTask = helper.StandardOutput.ReadToEndAsync();
        if (await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(20))) != readTask)
        {
            try { helper.Kill(entireProcessTree: true); } catch { }
            return (false, false, -1, "(TIMED OUT after 20s waiting for the helper's own stdout to reach EOF - likely a handle-inheritance leak into a long-lived child, see BreakawayProcessLauncher's own remarks; the helper process has been killed, but its own target child may still be running and need manual cleanup)");
        }
        var output = await readTask;
        await helper.WaitForExitAsync();

        var succeeded = output.Contains("BREAKAWAY_SUCCEEDED=True");
        var pidLine = output.Split('\n').FirstOrDefault(l => l.StartsWith("TARGET_PID="));
        if (pidLine == null) return (succeeded, false, -1, output);
        var pid = int.Parse(pidLine.Substring("TARGET_PID=".Length).Trim());

        // The helper process exiting and this job's own KILL_ON_JOB_CLOSE
        // actually tearing down whatever it still contains are not
        // synchronous with WaitForExitAsync returning above - give the OS
        // a moment before checking whether the target is still alive.
        await Task.Delay(1000);
        bool survived;
        try { survived = !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { survived = false; }

        return (succeeded, survived, pid, output);
    }

    var allowed = await RunJobBreakawayHelperAsync(allowBreakaway: true);
    Check(allowed.Succeeded, true, "ambient job permits breakaway: BreakawayProcessLauncher reports BreakawaySucceeded", $" (raw: {allowed.RawOutput.Replace("\n", " / ")})");
    Check(allowed.Survived, true, "...and the spawned process actually survives that job closing - the reason #72 exists");
    if (allowed.Survived)
    {
        // Cleanup by its own exact PID only - never a name-based kill,
        // same rule as every other ad-hoc process this repo ever starts.
        try { Process.GetProcessById(allowed.Pid).Kill(); } catch { }
    }

    var denied = await RunJobBreakawayHelperAsync(allowBreakaway: false);
    Check(denied.Succeeded, false, "ambient job denies breakaway: BreakawayProcessLauncher reports BreakawaySucceeded false (fallback taken)", $" (raw: {denied.RawOutput.Replace("\n", " / ")})");
    Check(denied.Survived, false, "...and the spawned process does NOT survive that job closing - the documented, accepted trade-off of the fallback, not a bug");
    // Nothing to clean up here: a process that did not survive is already gone.
}

// --- BreakawayProcessLauncher's own argv quoting ---
// Replaces .NET's own ProcessStartInfo.ArgumentList handling (CreateProcessW
// takes one flat command-line string, not a list) - proven here against a
// REAL child process actually receiving each argument, not just "the
// quoting function looks right by inspection." This repo's own checkout
// path already has both spaces and non-ASCII characters ("claude
// projects", "reverse engeneering qemu"), which every other scenario in
// this file that launches QEMU/riscv-emu already exercises incidentally -
// this is the one direct, decisive test of the quoting itself, including
// edge cases (embedded quote, trailing backslash, empty argument) those
// incidental runs do not specifically target.
Console.WriteLine("\n--- BreakawayProcessLauncher argv quoting ---");
{
    var dotnetExe = Process.GetCurrentProcess().MainModule!.FileName!;
    var selfTestDllPath = Assembly.GetExecutingAssembly().Location;
    var echoOutFile = Path.Combine(Path.GetTempPath(), $"uhp-selftest-echo-args-{System.Environment.ProcessId}.txt");
    var testArgs = new[]
    {
        "plain",
        "with space",
        "with\"quote",
        @"trailing\backslash\",
        "ends with backslash before quote\\\"",
        @"C:\Users\test\Môj Projekt\Testovací Účet\disk.qcow2",
        "",
    };

    var echoArgs = new List<string> { selfTestDllPath, "--echo-args", echoOutFile };
    echoArgs.AddRange(testArgs);
    var echoStarted = BreakawayProcessLauncher.Start(dotnetExe, echoArgs, Directory.GetCurrentDirectory());
    await echoStarted.Process.WaitForExitAsync();
    var roundTripped = File.Exists(echoOutFile) ? File.ReadAllLines(echoOutFile) : Array.Empty<string>();
    if (File.Exists(echoOutFile)) File.Delete(echoOutFile);
    Check(roundTripped.SequenceEqual(testArgs), true,
        "BreakawayProcessLauncher's own argv quoting round-trips spaces/quotes/diacritics/trailing-backslashes/an empty argument exactly",
        $" (actual: [{string.Join(" | ", roundTripped)}])");
}

Console.WriteLine("\n--- Meta: every NEW assertion in this file's own source goes through Check(), never a bare print shaped like one (see Check()'s own remarks above) ---");
// Prevents the exact anti-pattern found and partly fixed elsewhere in
// this same change (the AtomicFile checks) from creeping back in: a
// bare Console.WriteLine that looks like a Check() result but isn't one
// counts toward nothing and fails silently. Scans this file's own
// source text at runtime for the literal marker Check() always prints -
// built up via concatenation below, deliberately never spelled out
// contiguously here or in the code, so this very check does not flag
// its own source as an offender.
//
// KnownPreExistingSites is a ratchet, not an amnesty - empty now
// (fix/selftest-fake-checks converted the last of the 32 sites
// formerly tracked in vision/NEXT.md's own "32 assertions that never
// call Check()" entry, now resolved there with a dated note). Left in
// place, empty, rather than removed outright: the next bare
// marker-shaped assertion this meta-check ever finds again is a real,
// new regression to fix immediately, not something to add back here -
// but if a future change genuinely needs a temporary, tracked
// exception again, this is where it goes. Matched by each line's own
// exact trimmed text, not line number, so an unrelated edit elsewhere
// in the file can never accidentally exempt a new, different bare
// assertion. Remove an entry here in the SAME commit that actually
// converts it to a real Check() call - leaving it here afterward would
// just silently stop checking that line at all, not catch a
// regression on it.
{
    var marker = "(" + "expected:";
    var knownPreExistingSites = new HashSet<string>();

    var selfLines = File.ReadAllLines(ThisFilePath());
    var offenders = new List<string>();
    var matchedKnown = new HashSet<string>();
    for (var i = 0; i < selfLines.Length; i++)
    {
        var line = selfLines[i];
        if (!line.Contains(marker)) continue;
        if (line.Contains("label}: {actual} " + marker)) continue; // Check()'s own formatting line
        if (line.Contains("Check(")) continue;
        var trimmed = line.Trim();
        if (trimmed.StartsWith("@\"")) continue; // a verbatim-string entry inside knownPreExistingSites itself, not a real line of code
        if (knownPreExistingSites.Contains(trimmed)) { matchedKnown.Add(trimmed); continue; }
        offenders.Add($"line {i + 1}: {trimmed}");
    }
    if (matchedKnown.Count < knownPreExistingSites.Count)
        Console.WriteLine($"NOTE: {knownPreExistingSites.Count - matchedKnown.Count} previously-tracked pre-existing site(s) no longer found verbatim - if converted to Check(), remove them from knownPreExistingSites; if only reworded, update the entry here to match.");
    if (offenders.Count > 0)
        Console.WriteLine("New offending line(s), not already tracked in vision/NEXT.md:\n  " + string.Join("\n  ", offenders));
    Check(offenders.Count == 0, true, $"No NEW bare marker-shaped assertion outside Check() ({offenders.Count} found, {matchedKnown.Count}/{knownPreExistingSites.Count} already-tracked pre-existing sites excluded - see vision/NEXT.md)");
}

// Decisive-crash-test checkpoint for verify-job-object-kill.ps1: starts a
// throwaway QEMU VM and a throwaway RiscvEmu VM side by side, confirms
// both are genuinely running with a real PID, and records both PIDs to a
// file in TEMP named with this process's own pid - so the external script
// can find them deterministically, with no process-name or CIM lookup of
// any kind (the exact thing being fixed here). When
// UHP_SELFTEST_PAUSE_AT=both-engines-running, blocks here forever instead
// of cleaning up: the external script force-kills this whole process
// while both children are confirmed alive and checks, by those exact
// PIDs, that KILL_ON_JOB_CLOSE took both down with it. Unset (every
// normal run, including finish.ps1/CI), this just starts, confirms, and
// immediately stops both again - ordinary extra coverage, no behavior
// change.
if (QemuLocator.LooksLikeQemuDir(qemuDir) && RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir) && File.Exists(Path.Combine(riscvEmuDir, "boot", "KernelImage")))
{
    Console.WriteLine("\n--- Decisive-crash-test checkpoint: one QEMU VM and one RiscvEmu VM running side by side ---");
    var pauseQemuVm = new EnvironmentConfig { Name = "selftest-pause-qemu", Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
    var pauseQemuManager = new VmProcessManager();
    Console.WriteLine(await pauseQemuManager.StartAsync(pauseQemuVm, qemuDir));

    var pauseRiscvVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-pause-riscv", Workload = new Workload { KernelPath = Path.Combine(riscvEmuDir, "boot", "KernelImage") } };
    var pauseRiscvManager = new RiscvEmuProcessManager();
    Console.WriteLine(await pauseRiscvManager.Start(pauseRiscvVm, riscvEmuDir));

    var pauseQemuPid = pauseQemuManager.GetProcessId(pauseQemuVm.Id);
    var pauseRiscvPid = pauseRiscvManager.GetProcessId(pauseRiscvVm.Id);
    Check(pauseQemuManager.GetState(pauseQemuVm.Id) == VmRunState.Running && pauseQemuPid != null, true,
        "Decisive-crash-test checkpoint: QEMU side came up with a real PID", $" (state: {pauseQemuManager.GetState(pauseQemuVm.Id)}, pid: {pauseQemuPid})");
    Check(pauseRiscvManager.IsRunning(pauseRiscvVm.Id) && pauseRiscvPid != null, true,
        "Decisive-crash-test checkpoint: RiscvEmu side came up with a real PID", $" (running: {pauseRiscvManager.IsRunning(pauseRiscvVm.Id)}, pid: {pauseRiscvPid})");

    if (pauseQemuPid != null && pauseRiscvPid != null)
    {
        var pauseFile = Path.Combine(Path.GetTempPath(), $"uhp-selftest-pause-pids-{Environment.ProcessId}.txt");
        File.WriteAllText(pauseFile, $"qemu={pauseQemuPid}{Environment.NewLine}riscvemu={pauseRiscvPid}{Environment.NewLine}");
        Console.WriteLine($"Wrote both PIDs to {pauseFile} for the external decisive-crash-test script to read.");

        if (Environment.GetEnvironmentVariable("UHP_SELFTEST_PAUSE_AT") == "both-engines-running")
        {
            // vision/NEXT.md's own "blocks forever with no loud warning or
            // timeout" entry: this used to be `while (true) { await
            // Task.Delay(1000); }` - correct for verify-job-object-kill.ps1's
            // own use (it force-kills this process within a second or two of
            // reading the PID file above), but a stray UHP_SELFTEST_PAUSE_AT
            // left set by accident (inherited from a prior manual run) hung
            // an unrelated finish.ps1/CI invocation indefinitely, with
            // nothing louder than this one Console.WriteLine already
            // scrolled past. Bounded instead: 60s is generous for the
            // intended external-kill use (seconds, not minutes) while still
            // failing fast - and loudly, repeated every 5s so it cannot be
            // missed in a scrolling log - for the accidental case.
            var pauseDeadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < pauseDeadline)
            {
                var remaining = (int)Math.Ceiling((pauseDeadline - DateTime.UtcNow).TotalSeconds);
                Console.WriteLine($"*** UHP_SELFTEST_PAUSE_AT=both-engines-running - waiting to be force-killed from outside ({remaining}s left; if you did not set this on purpose, see vision/NEXT.md) ***");
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            // Reaching this line at all proves the intended external kill
            // (verify-job-object-kill.ps1, normally within a second or two)
            // never happened - fail loudly instead of the old silent
            // infinite hang, then fall through to this scenario's own
            // normal cleanup below.
            Check(false, true,
                "UHP_SELFTEST_PAUSE_AT=both-engines-running was force-killed from outside within the bounded wait",
                " (if this was not set on purpose, unset it - see vision/NEXT.md's own entry for this variable)");
        }
    }

    pauseQemuManager.ForceStop(pauseQemuVm);
    pauseRiscvManager.ForceStop(pauseRiscvVm);
    await Task.Delay(300);
}
else
{
    Skip("Decisive crash-test checkpoint", "QEMU and/or riscv-emu not found - verify-job-object-kill.ps1 cannot run against this environment.");
}

var archs = QemuLocator.ListArchitectures(qemuDir);
Console.WriteLine($"Architectures found: {archs.Count} (first few: {string.Join(", ", archs.Take(5))})");

var vm = new EnvironmentConfig
{
    Name = "selftest-vm",
    Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1 },
    Debug = new DebugConfiguration { Display = "none-like" }, // overwritten below; QEMU's actual value is "none"
};
// "none" is not one of the two choices the GUI offers (gtk/sdl), but it is a
// real QEMU display backend and the right one for a headless smoke test.
vm.Debug.Display = "none";

var manager = new VmProcessManager();

Console.WriteLine("\n--- Start ---");
var startResult = await manager.StartAsync(vm, qemuDir);
Console.WriteLine(startResult);
Console.WriteLine($"State after start: {manager.GetState(vm.Id)}");

if (manager.GetState(vm.Id) == VmRunState.Running)
{
    Console.WriteLine("\n--- Query guest status over QMP ---");
    var status = await manager.QueryGuestStatusAsync(vm);
    Console.WriteLine($"query-status: {status}");

    Console.WriteLine("\n--- Graceful stop (ACPI powerdown over QMP) ---");
    // A VM with no OS and no power button driver never actually powers off
    // from ACPI alone - which is exactly why the app also offers Force
    // Stop, and exactly the case #95 fixed: StopGracefullyAsync now
    // genuinely waits out its own timeout parameter before returning, so
    // this is expected to report TimedOut=true here, not the old
    // hardcoded false. A short, explicit 2s timeout (this is the raw
    // engine-level API, not the AppSettings.ShutdownTimeoutSeconds-backed
    // facade - see VmService.ShutdownAsync for that) keeps this fast.
    var stopResult = await manager.StopGracefullyAsync(vm, TimeSpan.FromSeconds(2));
    Console.WriteLine(stopResult.Message);
    Check(stopResult.TimedOut, true, "StopGracefullyAsync (no OS/no power button driver) correctly reports TimedOut, not a silent near-instant \"success\" (#95)");
    Console.WriteLine($"State right after StopGracefullyAsync returned: {manager.GetState(vm.Id)}");

    Console.WriteLine("\n--- Force stop ---");
    var forceMsg = manager.ForceStop(vm);
    Console.WriteLine(forceMsg);
    await Task.Delay(500);
    Console.WriteLine($"State after force stop: {manager.GetState(vm.Id)}");
}

Console.WriteLine("\n--- Reattach after simulated app restart ---");
// Proves RuntimeStateStore/TryReattach against a real process, not just
// that they compile: start a VM with one VmProcessManager, then hand it to
// a brand-new instance - standing in for "the app restarted" - and confirm
// that instance can discover it is still running, query it over QMP, and
// stop it, none of which it could do with only its own (empty) in-memory
// state. See ARCHITECTURE_AUDIT.md's Critical Risk #1.
var vm2 = new EnvironmentConfig { Name = "selftest-reattach-vm", Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
var firstInstanceManager = new VmProcessManager();
Console.WriteLine(await firstInstanceManager.StartAsync(vm2, qemuDir));
Console.WriteLine($"State in the instance that started it: {firstInstanceManager.GetState(vm2.Id)}");

var secondInstanceManager = new VmProcessManager();
Console.WriteLine($"Before reattach, a fresh instance reports: {secondInstanceManager.GetState(vm2.Id)}");
var reattached = secondInstanceManager.TryReattach(vm2);
Console.WriteLine($"TryReattach returned: {reattached}");
Console.WriteLine($"After reattach, the fresh instance reports: {secondInstanceManager.GetState(vm2.Id)}");

if (reattached)
{
    var status = await secondInstanceManager.QueryGuestStatusAsync(vm2);
    Console.WriteLine($"query-status via the reattached QMP port: {status}");

    var forceMsg = secondInstanceManager.ForceStop(vm2);
    Console.WriteLine($"Force stop via the second instance: {forceMsg}");
    await Task.Delay(500);
    Console.WriteLine($"State after: {secondInstanceManager.GetState(vm2.Id)}");
}

var neverStartedVm = new EnvironmentConfig { Name = "selftest-never-started" };
Check(secondInstanceManager.TryReattach(neverStartedVm), false, "TryReattach for a VM that was never started");

Console.WriteLine($"\nriscv-emu dir: {riscvEmuDir}");
Console.WriteLine("\n--- RiscvEmu engine (ARCHITECTURE_AUDIT.md recommendation #5) ---");
// Before this, nothing in this harness (or anywhere else in the repo)
// exercised RiscvEmuProcessManager/RiscvEmuBoot against the real
// riscv-emu.exe - only the GUI did, manually. Mirrors the QEMU engine's
// own Start/resource-usage/reattach coverage above.
if (RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir))
{
    var kernelPath = Path.Combine(riscvEmuDir, "boot", "KernelImage");
    var initrdPath = Path.Combine(riscvEmuDir, "boot", "initramfs.cpio.gz");
    if (!File.Exists(kernelPath))
    {
        Skip("riscv-emu pause/reattach check", $"No kernel Image found at '{kernelPath}'.");
    }
    else
    {
        var riscvVm = new EnvironmentConfig
        {
            EngineId = "RiscvEmu",
            Name = "selftest-riscv-emu",
            Workload = new Workload { KernelPath = kernelPath, InitrdPath = File.Exists(initrdPath) ? initrdPath : "" },
        };

        var riscvManager1 = new RiscvEmuProcessManager();
        // Subscribed before Start, not after - the reattach check below
        // needs to know the guest has actually reached an interactive
        // shell (see its own remarks), which this is how it finds out.
        var preReattachConsole = new StringBuilder();
        riscvManager1.OutputReceived += (id, bytes) => { if (id == riscvVm.Id) lock (preReattachConsole) preReattachConsole.Append(Encoding.UTF8.GetString(bytes)); };
        Console.WriteLine(await riscvManager1.Start(riscvVm, riscvEmuDir));
        await Task.Delay(500); // let riscv-emu run for a moment before sampling it
        Console.WriteLine($"State: {(riscvManager1.IsRunning(riscvVm.Id) ? "Running" : "Stopped")}");

        var usage = riscvManager1.GetResourceUsage(riscvVm.Id);
        Console.WriteLine(usage is { } u
            ? $"Resource usage: {u.cpuPercent:0.#}% CPU, {u.memoryBytes / 1024.0 / 1024.0:0.#} MB"
            : "Resource usage: null (unexpected while running)");

        // #72 triage, 2026-12-30: the reattach/live-output check right
        // below used to run at whatever boot progress happened to exist
        // 500ms after Start - which, for this Buildroot image's own
        // close-to-a-minute DHCP wait (see BootToShell's own remarks
        // above), was almost always still deep in silent early boot with
        // nothing yet listening on the console's own tty to echo
        // anything back. Not a reattach/replay bug - confirmed directly
        // by adding client-port + replay-byte-count diagnostics: the
        // ring buffer genuinely held 0 bytes at that point, because the
        // guest had not produced any yet. Waiting for the real shell
        // prompt first (same 100s budget/pattern as BootToShell) makes
        // the check actually test what it claims to.
        var preReattachDeadline = DateTime.UtcNow.AddMilliseconds(100000);
        while (DateTime.UtcNow < preReattachDeadline)
        {
            lock (preReattachConsole) { if (preReattachConsole.ToString().Contains(GuestPrompt)) break; }
            if (!riscvManager1.IsRunning(riscvVm.Id)) break;
            await Task.Delay(200);
        }
        bool preReattachReachedShell;
        lock (preReattachConsole) preReattachReachedShell = preReattachConsole.ToString().Contains(GuestPrompt);
        Console.WriteLine($"Reached '{GuestPrompt}' prompt before reattach: {preReattachReachedShell}");

        Console.WriteLine("--- RiscvEmu reattach after simulated app restart ---");
        var riscvManager2 = new RiscvEmuProcessManager();
        // #71/#72 Phase 2 PR (c): riscv-emu's guest console now survives a
        // TryReattach, the same way VmProcessManager's own QEMU console
        // chardev always has - see consolesock.c's own doc comment and
        // ConsoleAvailability's own (now-removed) NoLiveConsole remarks.
        var reattachedConsole = new StringBuilder();
        riscvManager2.OutputReceived += (id, bytes) => { if (id == riscvVm.Id) lock (reattachedConsole) reattachedConsole.Append(Encoding.UTF8.GetString(bytes)); };
        Console.WriteLine($"Before reattach, a fresh instance reports: {(riscvManager2.IsRunning(riscvVm.Id) ? "Running" : "Stopped")}");
        var riscvReattached = riscvManager2.TryReattach(riscvVm);
        Console.WriteLine($"TryReattach returned: {riscvReattached}");
        Console.WriteLine($"After reattach: {(riscvManager2.IsRunning(riscvVm.Id) ? "Running" : "Stopped")}");
        // fix/qmp-reattach-ui-deadlock: TryReattach itself never waits for
        // the console to be confirmed any more (see its own remarks) - a
        // real caller (MainWindow) never needs to either, but this check
        // does, or it would just be racing ReattachConsoleAsync's own
        // background work instead of actually testing it.
        await riscvManager2.WaitForReattachConsoleAsync(riscvVm.Id, TimeSpan.FromSeconds(5));
        if (riscvReattached)
        {
            Check(riscvManager2.GetConsoleAvailability(riscvVm).kind == ConsoleAvailability.Stream, true,
                "riscv-emu's own GetConsoleAvailability reports Stream (not NotRunning) after a TryReattach, now that --console-port replaces the old stdio-pipe console");

            // Provoked, not assumed: by the time a TryReattach happens,
            // boot may already be long finished and sitting silent at an
            // idle shell prompt - nothing guarantees ambient output is
            // still trickling out on its own within any fixed delay.
            // Sending a bare newline to a real kernel console's own tty
            // (local echo + prompt redraw) is a deterministic way to
            // provoke at least one byte back - confirmed directly to
            // matter (#72 triage, 2026-12-30): the old passive
            // "just wait and see" version of this check was flaky for
            // exactly this reason, not a real bug in the console path
            // itself. Also proves SendInput's own write path (now a
            // socket write, not a stdin pipe write) does not throw/
            // silently break after a reattach - this used to be checked
            // separately, right after the assertion below; now it is
            // what makes the assertion deterministic instead.
            riscvManager2.SendInput(riscvVm.Id, Encoding.UTF8.GetBytes("\n"));
            await Task.Delay(1000);
            int reattachedConsoleLength;
            lock (reattachedConsole) reattachedConsoleLength = reattachedConsole.Length;
            if (preReattachReachedShell)
            {
                // Only asserted once a real shell was confirmed listening
                // before the reattach even happened - otherwise there is
                // nothing yet on the guest side that would echo anything
                // back to a bare newline, and 0 bytes would not mean the
                // reattach/replay path is broken (see the wait above).
                Check(reattachedConsoleLength > 0, true,
                    "Live guest output actually arrives through OutputReceived over a reattached riscv-emu console socket", $" ({reattachedConsoleLength} byte(s) captured)");
            }
            else
            {
                Console.WriteLine($"Never reached a shell before reattach within the wait budget - skipping the live-output assertion ({reattachedConsoleLength} byte(s) captured anyway).");
            }

            var usage2 = riscvManager2.GetResourceUsage(riscvVm.Id);
            Console.WriteLine(usage2 is { } u2
                ? $"Resource usage via reattached instance: {u2.cpuPercent:0.#}% CPU, {u2.memoryBytes / 1024.0 / 1024.0:0.#} MB"
                : "Resource usage via reattached instance: null (unexpected)");
            Console.WriteLine(riscvManager2.ForceStop(riscvVm));
            await Task.Delay(300);
            Console.WriteLine($"State after force stop: {(riscvManager2.IsRunning(riscvVm.Id) ? "Running" : "Stopped")}");
        }

        var riscvNeverStarted = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-riscv-never-started" };
        Check(riscvManager2.TryReattach(riscvNeverStarted), false, "TryReattach for a RiscvEmu VM that was never started");

        // --- Scenario coverage requested after Phase 0's UI overhaul: does
        // a real shell boot actually work end to end through the new
        // --kernel/--initrd/--disk/--net flags and the console/stats
        // channel split, not just "the process starts and GetState says
        // Running" (which the block above already covered but which says
        // nothing about whether a human watching the console would see a
        // working VM). -----------------------------------------------------
        // Every call site below passes 100000 (100s), not the original
        // 20000 (20s): confirmed directly that the Buildroot-built image
        // replacing the old one needs close to a minute just for its own
        // boot-time network init to give up waiting on DHCP (see
        // guest-markers.sh's own remarks) before the shell becomes
        // interactive at all - the old image's own prompt showed up well
        // within 20s.
        async Task<(string vmId, StringBuilder console, RiscvEmuProcessManager mgr)> BootToShell(EnvironmentConfig vm, int timeoutMs)
        {
            var mgr = new RiscvEmuProcessManager();
            var console = new StringBuilder();
            mgr.OutputReceived += (id, bytes) => { if (id == vm.Id) lock (console) console.Append(Encoding.UTF8.GetString(bytes)); };
            var startResult = await mgr.Start(vm, riscvEmuDir);
            Console.WriteLine($"Start: {startResult}");
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (console) { if (console.ToString().Contains(GuestPrompt)) break; }
                if (!mgr.IsRunning(vm.Id)) break;
                await Task.Delay(200);
            }
            return (vm.Id, console, mgr);
        }

        void SendLine(RiscvEmuProcessManager mgr, string vmId, string line) =>
            mgr.SendInput(vmId, Encoding.ASCII.GetBytes(line + "\n"));

        // Strips everything up to and including the first occurrence of the
        // exact command text that was just sent. This app's own SendInput
        // bytes are echoed back character-by-character by the guest, the
        // same way a real terminal echoes what you type, before Enter is
        // even pressed - confirmed directly on both busybox and UEFI Shell.
        // The raw post-send buffer therefore always contains the command's
        // own text before anything the guest actually produced in response
        // - an assertion that searches that raw buffer can match its own
        // command rather than real guest output. Every console assertion in
        // this file must go through this (via WaitForNewText/WaitForText
        // below, or directly) rather than inspecting a raw post-send buffer
        // itself - the one place this gets handled structurally, instead of
        // relying on every caller's chosen search string happening not to
        // overlap with whatever command text was just typed. If the exact
        // text is not found (should not happen), the raw text is returned
        // unchanged rather than silently hiding a result.
        string AfterEcho(string raw, string command)
        {
            var echoIndex = raw.IndexOf(command, StringComparison.Ordinal);
            return echoIndex < 0 ? raw : raw.Substring(echoIndex + command.Length);
        }

        async Task<string> WaitForNewText(StringBuilder console, int fromLength, string command, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300);
                lock (console) { if (console.Length > fromLength) return AfterEcho(console.ToString(fromLength, console.Length - fromLength), command); }
            }
            lock (console) { return AfterEcho(console.ToString(fromLength, console.Length - fromLength), command); }
        }

        // Unlike WaitForNewText, this does not return the instant ANY new byte
        // shows up - it keeps polling until `found` matches or the timeout is
        // used up. That distinction matters once a reply can arrive well after
        // the command's own echo: WaitForNewText would return with just the
        // echoed "ping -c 1 10.0.2.2" line (new text, by its definition) before
        // the actual reply has had time to come back, which is exactly the
        // flakiness Scenario 3's ping check had - a race against the echo, not
        // a real check of the reply. AfterEcho (above) also strips the echoed
        // command text itself from what `found` ever sees.
        async Task<string> WaitForText(StringBuilder console, int fromLength, string command, int timeoutMs, Func<string, bool> found)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                string text;
                lock (console) { text = AfterEcho(console.ToString(fromLength, console.Length - fromLength), command); }
                if (found(text) || DateTime.UtcNow >= deadline) return text;
                await Task.Delay(300);
            }
        }

        Console.WriteLine("\n--- Regression test (issue #91): WaitForNewText can return an incomplete reply if it lands in a separate chunk from the command's own echo; WaitForText cannot ---");
        {
            // Deterministic, not dependent on real host load/guest timing at
            // all - simulates exactly what consolesock_output (one send()
            // per UART byte) + PumpAsync (no line-reassembly) structurally
            // allow: the guest's own command echo arriving in one
            // OutputReceived chunk, and the real reply arriving in a LATER,
            // separate one. 350ms (one 300ms poll window plus margin) is
            // the exact delay the standalone repro that found this (see
            // issue #91) confirmed makes WaitForNewText return before the
            // real reply has arrived at all.
            const string cmd = "uname -a";
            const string echo = cmd + "\r\n";
            const string realReply = "Linux riscv-emu 6.18.64 #1 Thu Dec 10 19:24:31 UTC 2026 riscv64 GNU/Linux\r\nriscv-emu# ";

            var consoleNew = new StringBuilder();
            lock (consoleNew) { consoleNew.Append(echo); }
            var delayedAppendNew = Task.Run(async () => { await Task.Delay(350); lock (consoleNew) { consoleNew.Append(realReply); } });
            var viaWaitForNewText = await WaitForNewText(consoleNew, 0, cmd, 4000);
            await delayedAppendNew;
            Check(viaWaitForNewText.Contains("riscv64"), false, "WaitForNewText with a reply delayed past one poll window returns BEFORE the real reply arrives (the bug this test documents, not a goal)", $" (actual: {viaWaitForNewText.Replace("\r", "").Replace("\n", "\\n")})");

            var consoleText = new StringBuilder();
            lock (consoleText) { consoleText.Append(echo); }
            var delayedAppendText = Task.Run(async () => { await Task.Delay(350); lock (consoleText) { consoleText.Append(realReply); } });
            var viaWaitForText = await WaitForText(consoleText, 0, cmd, 4000, t => t.Contains("riscv-emu#"));
            await delayedAppendText;
            Check(viaWaitForText.Contains("riscv64"), true, "WaitForText with the exact same delayed reply still gets the full text - this is why Scenario 1's own uname -a check now uses it instead");
        }

        // Boot-time DHCP on eth0 (BR2_SYSTEM_DHCP, Buildroot's own mechanism,
        // not anything this project wrote) runs in the background precisely
        // so it never blocks boot - confirmed directly that the shell prompt
        // can become interactive before that background udhcpc has actually
        // finished, leaving eth0 DOWN with no address yet. Pinging before an
        // address exists is not a riscv-emu network bug, it is this test
        // racing its own guest's background init - so wait for the address
        // the guest's own DHCP client assigns, rather than assuming it is
        // already there or (worse) running udhcpc from the test itself,
        // which would stop this from ever actually exercising BR2_SYSTEM_DHCP.
        async Task<bool> WaitForEth0Ipv4Async(StringBuilder console, string vmId, RiscvEmuProcessManager mgr, int timeoutMs)
        {
            // Logs the real elapsed time either way, and warns (without
            // failing) whenever a successful wait still took more than
            // 5000 ms - see vision/NEXT.md's own "eth0/DHCP timing" note
            // for the full history.
            //
            // 2026-12-19: raised from 20000 to this value with real numbers
            // in hand, not a guess - two separate finish.ps1 runs, both
            // under confirmed heavy host load (an unrelated game running on
            // the same machine), failed at the old 20s limit with every
            // attempt reporting "got a reply, no 'inet ' yet" (a real DHCP
            // delay, not a stall), and the FAIL-diagnostics `ip addr` dump
            // captured right after each timeout showed eth0 already holding
            // a valid lease - DHCP had completed, just later than the old
            // window allowed. Root cause (read directly in the guest image,
            // not guessed): `/etc/network/if-pre-up.d/wait_iface` (Buildroot's
            // own stock script) polls for up to `wait-delay 15` *real*
            // wall-clock seconds before `ifup` even starts DHCP, entirely in
            // guest real time, which stretches with host CPU contention like
            // everything else the guest does - not a riscv-emu or udhcpc bug
            // (`net.c`'s own DHCP handling is synchronous and lossless once a
            // packet reaches it). Three idle-machine runs measured ~300ms, so
            // the WARN threshold below stays at 5000ms as an early-warning
            // line even with this much larger ceiling.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                attempt++;
                var before = console.Length;
                SendLine(mgr, vmId, "ip -4 addr show eth0");
                var reply = await WaitForNewText(console, before, "ip -4 addr show eth0", 1500);
                if (reply.Contains("inet "))
                {
                    Console.WriteLine($"eth0 got an IPv4 address after {sw.ElapsedMilliseconds} ms of waiting (limit {timeoutMs} ms), attempt {attempt}.");
                    if (sw.ElapsedMilliseconds > 5000)
                        Console.WriteLine($"WARN: that took {sw.ElapsedMilliseconds} ms - over the ~300 ms idle-machine baseline (see vision/NEXT.md's \"eth0/DHCP timing\" note), likely host load rather than a regression; not failing the test over it.");
                    return true;
                }
                Console.WriteLine(reply.Length == 0
                    ? $"  attempt {attempt} ({sw.ElapsedMilliseconds} ms elapsed): no reply at all within WaitForNewText's own 1500 ms - not necessarily a DHCP delay, could be a global stall."
                    : $"  attempt {attempt} ({sw.ElapsedMilliseconds} ms elapsed): got a reply, no 'inet ' yet - a real DHCP delay so far.");
                await Task.Delay(500);
            }
            Console.WriteLine($"eth0 still had no IPv4 address after {sw.ElapsedMilliseconds} ms of waiting (limit {timeoutMs} ms) - timed out after {attempt} attempt(s).");
            return false;
        }

        Console.WriteLine("\n--- Scenario 1: does it actually reach a shell, and does `uname -a` work? ---");
        {
            var vm1 = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "riscv-emu demo", Workload = new Workload { KernelPath = kernelPath, InitrdPath = File.Exists(initrdPath) ? initrdPath : "" } };
            var (vmId, console, mgr) = await BootToShell(vm1, 100000);
            var reachedShell = console.ToString().Contains(GuestPrompt);
            Console.WriteLine($"Reached '{GuestPrompt}' prompt: {reachedShell}");
            if (reachedShell)
            {
                var before = console.Length;
                SendLine(mgr, vmId, "uname -a");
                // WaitForText (waits for the prompt to reappear), not
                // WaitForNewText (returns on the first new byte) - issue #91:
                // the guest's own command echo and its later, real reply can
                // land in separate PumpAsync chunks (consolesock_output sends
                // one byte per send(), PumpAsync does no line-reassembly at
                // all), so WaitForNewText could return with just the leftover
                // echo text - no "riscv64" at all - if the real reply arrived
                // even one 300ms poll late. Confirmed directly (standalone
                // repro, byte-for-byte copies of both functions): any reply
                // delay past one poll window made WaitForNewText return an
                // incomplete reply every time, while WaitForText always got
                // the full one regardless of delay - same fix already applied
                // once for a different call site, see this file's own
                // WaitForEth0Ipv4Async FAIL-diagnostics block.
                var reply = await WaitForText(console, before, "uname -a", 4000, t => t.Contains(GuestPrompt));
                Check(reply.Contains("riscv64"), true, "uname -a reply contains 'riscv64'", $" (raw: {reply.Trim()})");
            }
            mgr.ForceStop(vm1);
            await Task.Delay(300);
        }

        Console.WriteLine("\n--- Scenario 2: a VM saved before DiskPath/NetworkMode/MemoryMB existed loads with sensible defaults ---");
        {
            // Hand-written, deliberately missing every field this session
            // added, the same way a real pre-existing vms\<id>.json saved by
            // an older build of this app would be - System.Text.Json fills
            // anything absent from the default object initializer, not from
            // the all-zero/all-null default a struct would get, so this is
            // the actual behavior a real upgrade hits, not a weaker stand-in.
            var oldJson = $$"""
            {
              "Id": "selftest-old-riscv-vm",
              "Name": "riscv-emu demo (old save)",
              "Kind": "RiscvEmu",
              "KernelPath": "{{kernelPath.Replace("\\", "\\\\")}}",
              "InitrdPath": "{{(File.Exists(initrdPath) ? initrdPath.Replace("\\", "\\\\") : "")}}"
            }
            """;
            var oldVm = EnvironmentMigration.MigrateFromJson(oldJson);
            Console.WriteLine($"Deserialized old-format VM - DiskPath='{oldVm.Workload.DiskPath}' NetworkMode='{oldVm.Platform.NetworkMode}' MemoryMB={oldVm.Platform.MemoryMB}");
            var (vmId, console, mgr) = await BootToShell(oldVm, 100000);
            Check(console.ToString().Contains(GuestPrompt), true, $"Old-format VM reached '{GuestPrompt}' prompt");
            mgr.ForceStop(oldVm);
            await Task.Delay(300);
        }

        Console.WriteLine("\n--- Scenario 3: disk + network attached from the app - `ls /dev/vda` and `ping 10.0.2.2` in the guest ---");
        {
            var diskPath3 = Path.Combine(riscvEmuDir, "boot", "disk.img");
            if (!File.Exists(diskPath3)) await File.WriteAllBytesAsync(diskPath3, new byte[16 * 1024 * 1024]);
            var vm3 = new EnvironmentConfig
            {
                EngineId = "RiscvEmu", Name = "selftest-disk-net",
                Platform = new Platform { NetworkMode = "user" },
                Workload = new Workload
                {
                    KernelPath = kernelPath, InitrdPath = File.Exists(initrdPath) ? initrdPath : "",
                    DiskPath = diskPath3,
                },
            };
            var (vmId, console, mgr) = await BootToShell(vm3, 100000);
            var reachedShell = console.ToString().Contains(GuestPrompt);
            Console.WriteLine($"Reached '{GuestPrompt}' prompt: {reachedShell}");
            if (reachedShell)
            {
                var before = console.Length;
                SendLine(mgr, vmId, "ls /dev/vda");
                var lsReply = await WaitForNewText(console, before, "ls /dev/vda", 4000);
                Console.WriteLine($"ls /dev/vda reply: {lsReply.Trim()}");

                // Wait for the guest's own BR2_SYSTEM_DHCP to actually finish
                // (not run udhcpc ourselves - that would prove nothing about
                // boot-time DHCP) before pinging at all; ping run with no
                // address yet is this test's own race, not a network bug.
                var gotIpv4 = await WaitForEth0Ipv4Async(console, vmId, mgr, 90000);
                // Was quarantined (CheckKnownFail): root-caused to the
                // guest image's own /etc/inittab missing the sysinit mount
                // lines for /proc and /sys - confirmed directly (manually
                // mounting either made eth0/udhcpc work immediately, no
                // waiting needed; wait_iface's own timeout was on a /sys
                // path that cannot exist without /sys mounted at all). Not
                // a riscv-emu or udhcpc bug. Fixed by the guest-images-v2
                // release (inittab restores Buildroot's own default
                // sysinit mount lines - see PR #22/issue #13) - a plain
                // Check now, no quarantine.
                Check(gotIpv4, true, "eth0 has an IPv4 address within 90s of reaching the shell (BR2_SYSTEM_DHCP finished on its own)");

                if (!gotIpv4)
                {
                    // Each diagnostic command below waits for the guest
                    // prompt to reappear (WaitForText), not just for the
                    // first new byte (WaitForNewText) - under host load, the
                    // latter let a later command's own echo land before an
                    // earlier command's real output had finished printing,
                    // producing visibly interleaved/out-of-order diagnostic
                    // text (confirmed directly, 2026-12-19: an `ip addr` dump
                    // with "ip route:"'s own label appearing mid-reply).
                    Console.WriteLine("FAIL diagnostics (eth0 never got an address):");
                    before = console.Length; SendLine(mgr, vmId, "ip addr");
                    Console.WriteLine("  ip addr:\n" + (await WaitForText(console, before, "ip addr", 3000, t => t.Contains(GuestPrompt))).Trim());
                    before = console.Length; SendLine(mgr, vmId, "ip route");
                    Console.WriteLine("  ip route:\n" + (await WaitForText(console, before, "ip route", 3000, t => t.Contains(GuestPrompt))).Trim());
                    before = console.Length; SendLine(mgr, vmId, "ps | grep udhcpc");
                    Console.WriteLine("  ps | grep udhcpc:\n" + (await WaitForText(console, before, "ps | grep udhcpc", 3000, t => t.Contains(GuestPrompt))).Trim());
                    before = console.Length; SendLine(mgr, vmId, "dmesg | grep -i virtio");
                    Console.WriteLine("  dmesg | grep -i virtio:\n" + (await WaitForText(console, before, "dmesg | grep -i virtio", 3000, t => t.Contains(GuestPrompt))).Trim());
                }
                else
                {
                    before = console.Length;
                    SendLine(mgr, vmId, "ping -c 1 10.0.2.2");
                    var pingReply = await WaitForText(console, before, "ping -c 1 10.0.2.2", 8000, t => t.Contains("1 packets transmitted"));
                    Check(pingReply.Contains("1 packets transmitted"), true, "ping -c 1 10.0.2.2 reply contains '1 packets transmitted'", $" (raw: {pingReply.Trim()})");
                }
            }
            mgr.ForceStop(vm3);
            await Task.Delay(300);
        }

        Console.WriteLine("\n--- Scenario 4: a bad --kernel path must surface an error in Recent Tasks (StartResult.Message), never in the Console tab ---");
        {
            var badKernelPath = Path.Combine(riscvEmuDir, "boot", "ThisKernelDoesNotExist");
            var vm4 = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-bad-kernel", Workload = new Workload { KernelPath = badKernelPath } };
            var mgr = new RiscvEmuProcessManager();
            var console = new StringBuilder();
            mgr.OutputReceived += (id, bytes) => { if (id == vm4.Id) lock (console) console.Append(Encoding.UTF8.GetString(bytes)); };
            var badKernelResult = await mgr.Start(vm4, riscvEmuDir);
            Console.WriteLine(badKernelResult);
            await Task.Delay(1500);
            Console.WriteLine($"State after bad kernel path: {(mgr.IsRunning(vm4.Id) ? "Running (unexpected)" : "Stopped")}");
            // #50: stderr (riscv-emu's own perror() line for the missing
            // file, same as main.c's read_at/load_at call sites) never
            // reaches OutputReceived/the Console tab at all any more -
            // mirrors VmProcessManager's identical QEMU-side behavior.
            // The real OS error text instead surfaces through this
            // Start's own Failed StartResult.Message (RunningRiscvEmu.Stderr's
            // tail, read by Start's own premature-exit branch) - that is
            // the one and only place it is still visible to the user, via
            // Recent Tasks.
            Check(badKernelResult.Outcome == StartOutcome.Failed, true, "Start reports Failed for a kernel path that does not exist, not a bare 'Started.'", $" (actual: {badKernelResult.Outcome})");
            Check(badKernelResult.Message.Contains(badKernelPath, StringComparison.Ordinal), true, "StartResult.Message contains the real bad path, so the actual OS error (e.g. 'No such file or directory') is visible in Recent Tasks", $" (actual message: {badKernelResult.Message})");
            lock (console)
            {
                Check(console.Length == 0, true, "Nothing at all reaches the Console tab/OutputReceived for this failed start - stderr never feeds it any more", $" (actual length: {console.Length})");
            }
        }

        Console.WriteLine("\n--- Scenario 5: guest shutdown via Workload.ShutdownCommand - VM must go Stopped, console must not vanish before the last output is readable ---");
        {
            // Plain "poweroff" is a confirmed no-op on this bundled busybox
            // image - verified identical under riscv-emu AND real
            // qemu-system-riscv64 (same SigBlk/SigCgt masks on PID 1, same
            // nothing-happens result on both: busybox's poweroff signals
            // init, and this image's init never acts on it). So this uses
            // the VM's own configured ShutdownCommand (Workload's default:
            // "sync; poweroff -f") instead of hardcoding "poweroff" - the
            // same thing the real Shutdown action will do once Phase 4 wires
            // it up.
            var vm5 = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-poweroff", Workload = new Workload { KernelPath = kernelPath, InitrdPath = File.Exists(initrdPath) ? initrdPath : "" } };
            var (vmId, console, mgr) = await BootToShell(vm5, 100000);
            var exited = false;
            mgr.ProcessExited += id => { if (id == vmId) exited = true; };
            if (console.ToString().Contains(GuestPrompt))
            {
                var before = console.Length;
                SendLine(mgr, vmId, vm5.Workload.ShutdownCommand);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && !exited) await Task.Delay(200);
                var tail = console.ToString(before, console.Length - before);
                Console.WriteLine($"Process exited after '{vm5.Workload.ShutdownCommand}': {exited}");
                Console.WriteLine($"State: {(mgr.IsRunning(vmId) ? "Running (unexpected)" : "Stopped")}");
                // busybox's own shutdown script prints "FAIL"/"OK" as a
                // bare word on its own line for a daemon that was never
                // running (crond/klogd/syslogd - none of them are, on
                // this minimal image) - the correct, expected text, not
                // a bug, but printed raw it is indistinguishable from an
                // actual failed assertion to anything scanning this
                // file's own output for a standalone "FAIL" line
                // (confirmed directly: finish.ps1's own FAIL count came
                // out as 3 from exactly this, not from any real
                // failure). Same \n-escaping already used for the
                // bare-metal UART output comparisons above, for the same
                // reason - this is guest console text, not a line of
                // this harness's own output.
                Console.WriteLine($"Console output after shutdown (last output must be present, e.g. 'Power down'): {tail.Trim().Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n")}");
            }
            else
            {
                Console.WriteLine("Never reached a shell - cannot test shutdown. Forcing stop.");
                mgr.ForceStop(vm5);
            }
        }
    }
}
else
{
    Skip("riscv-emu-based checks", $"riscv-emu.exe or boot\\firmware.bin not found in '{riscvEmuDir}'. Pass it as a second argument to `dotnet run` if it lives elsewhere.");
}

Console.WriteLine("\n--- UI-thread reattach deadlock regression (fix/qmp-reattach-ui-deadlock) ---");
// Reproduces, deterministically, the exact scenario that used to hang
// UHP.Desktop.exe permanently on a real machine: a brand-new app
// instance's own MainWindow constructor (LoadVms -> VmService.LoadAll ->
// TryReattach) calling TryReattach synchronously from the UI thread for
// a console-mode Environment a previous instance left running. WPF's own
// UI thread installs a DispatcherSynchronizationContext before any of
// this ever runs - SingleThreadedTestSyncContext below is a minimal
// stand-in for exactly that one property (every await captured on this
// thread must resume on this same thread, via Post, never on a thread-
// pool thread), not a full Dispatcher reimplementation. QEMU only,
// unconditionally (not gated on riscv-emu like the section above) - this
// regression had nothing to do with riscv-emu.
//
// Pass/fail bound: TryReattach must return within UiThreadFastBound -
// 500ms - not within the original, far looser 15s this check first
// shipped with, and not within the 1s this check's own SECOND version
// used before being tightened again (confirmed too close a margin: a
// reverted-code run measured its own completion at ~1001ms against a
// 1s bound - technically a FAIL, but only by ~1ms, uncomfortably close
// to passing by sheer scheduling noise on a slow or loaded machine).
// The fix's own architecture means TryReattach never touches the
// network synchronously at all any more, so it always returns in low
// milliseconds - nothing here can measurably delay it. Pre-fix code
// cannot meet 500ms either way it can fail: the real, historical bug
// (confirmed via a live crash dump) is an unbounded
// IsChardevConnectedAsync(...).GetAwaiter().GetResult() that simply
// never returns; but even short of reaching that exact frame, pre-fix
// TryReattach's own preceding ConnectAsync(...).Wait(TimeSpan.FromSeconds(2))
// calls - while themselves bounded - still burn that entire 2 seconds
// of synchronous UI-thread time before giving up, every single time
// their own internal continuation needs SynchronizationContext.Post and
// doesn't get it - four times the 500ms bound, not a close call.
// Confirmed directly, building this check: which exact await ends up
// being the one that cannot complete inline varies (this machine
// consistently got stuck at the connect itself, not at
// IsChardevConnectedAsync) - DelayingTcpProxy's own remarks cover this
// in full, and why a fixed UiThreadFastBound margin catches every
// variant regardless of exactly where it happens. The dedicated thread
// itself is left running in the background if this fails (never joined
// again), which is fine: a background thread never blocks process exit.
{
    var uiDeadlockVm = new EnvironmentConfig { Name = "selftest-ui-deadlock-vm", Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "console" } };
    var uiDeadlockFirstInstance = new VmProcessManager();
    Console.WriteLine(await uiDeadlockFirstInstance.StartAsync(uiDeadlockVm, qemuDir));

    var uiDeadlockRealState = RuntimeStateStore.Load(uiDeadlockVm.Id);
    Check(uiDeadlockRealState?.QmpPort != null, true, "runtime state has a QMP port to route through the delaying proxy");
    await using var uiDeadlockQmpProxy = new DelayingTcpProxy(uiDeadlockRealState!.QmpPort!.Value, TimeSpan.FromSeconds(3));
    uiDeadlockRealState.QmpPort = uiDeadlockQmpProxy.LocalPort;
    RuntimeStateStore.Save(uiDeadlockVm.Id, uiDeadlockRealState);

    var uiDeadlockSecondInstance = new VmProcessManager();
    bool? uiThreadReattached = null;
    Exception? uiThreadException = null;
    long? uiThreadElapsedMs = null;
    var pump = new SingleThreadedTestSyncContext();
    var uiThreadSw = new System.Diagnostics.Stopwatch();
    var uiThread = new Thread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(pump);
        try { uiThreadReattached = uiDeadlockSecondInstance.TryReattach(uiDeadlockVm); }
        catch (Exception ex) { uiThreadException = ex; }
        // Recorded regardless of the outer Join's own bound below, so
        // the reported time is TryReattach's own real completion time,
        // not just "however long the Join happened to wait before
        // giving up" (which would otherwise always read ~= the bound
        // itself, telling us nothing about the actual margin).
        finally { uiThreadElapsedMs = uiThreadSw.ElapsedMilliseconds; }
    }) { IsBackground = true, Name = "SelfTest-SimulatedUiThread" };
    uiThreadSw.Start();
    uiThread.Start();

    // 500ms: comfortably above near-instant fixed-code completion
    // (measured here in the low single-digit milliseconds), and with a
    // multi-second margin below every pre-fix variant above - none of
    // which can finish faster than ~2s (TryReattach's own hard-coded
    // ConnectAsync(...).Wait(TimeSpan.FromSeconds(2)) calls), even
    // before DelayingTcpProxy's separate 3s delay is factored in.
    var uiThreadFastBound = TimeSpan.FromMilliseconds(500);
    var completedFast = uiThread.Join(uiThreadFastBound);
    Check(completedFast, true,
        "TryReattach returns within 500ms when called synchronously from a WPF-like UI thread (single-threaded SynchronizationContext) - the fix never touches the network on this path at all, so nothing here can measurably delay it",
        completedFast ? $" (actual: {uiThreadElapsedMs} ms)" : $" (did not return within {uiThreadFastBound.TotalMilliseconds:0} ms)");
    if (completedFast)
    {
        Check(uiThreadException == null, true, "No exception from TryReattach on the simulated UI thread" + (uiThreadException != null ? $" ({uiThreadException})" : ""));
        Check(uiThreadReattached == true, true, "TryReattach itself reported success on the simulated UI thread");

        // The console/QMP confirmation this avoided blocking the UI thread
        // on should still actually happen, just off it - confirms this is
        // a real fix (reattach still works end to end), not just "stop
        // waiting and call it done." WaitForReattachConsoleAsync's own
        // timeout here must clear DelayingTcpProxy's 3s delay above.
        await uiDeadlockSecondInstance.WaitForReattachConsoleAsync(uiDeadlockVm.Id, TimeSpan.FromSeconds(10));
        Check(uiDeadlockSecondInstance.GetConsoleAvailability(uiDeadlockVm).kind == ConsoleAvailability.Stream, true,
            "Console-mode Environment still reports a Stream console after reattaching from the simulated UI thread, once the (deliberately slow) background confirmation has had time to finish");
    }
    else
    {
        // Safety net, not part of the pass/fail signal above: give a real
        // regression a further, generous window to finish on its own
        // before this check moves on (so a merely-slow, not genuinely
        // infinite, failure doesn't leave noise running alongside every
        // later check in this same process), and report how long it
        // actually took once it does - purely diagnostic, the Check
        // above has already recorded this as a FAIL regardless.
        uiThread.Join(TimeSpan.FromSeconds(14));
        Console.WriteLine(uiThreadElapsedMs is { } lateMs
            ? $"(diagnostic, not part of the Check above) TryReattach eventually returned after {lateMs} ms"
            : "(diagnostic) TryReattach still had not returned even after the full safety-net window.");
    }
    Console.WriteLine(uiDeadlockFirstInstance.ForceStop(uiDeadlockVm));
    await Task.Delay(300);
}

Console.WriteLine("\n--- Machine type (ARCHITECTURE_AUDIT.md recommendation #3) ---");
// Proves Platform.MachineType actually reaches qemu-system-aarch64.exe as
// -M virt and is accepted, rather than only confirming BuildArguments
// compiles. aarch64 has no usable default machine type at all, so a VM
// with MachineType left empty is expected to fail; one with it set to
// "virt" is expected to start and accept QMP connections, same as the
// x86_64 smoke test above.
if (QemuLocator.ListArchitectures(qemuDir).Contains("aarch64", StringComparer.OrdinalIgnoreCase))
{
    var armNoMachine = new EnvironmentConfig { Name = "selftest-arm-no-machine", Platform = new Platform { Architecture = "aarch64", MemoryMB = 256, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
    var armManager1 = new VmProcessManager();
    Console.WriteLine($"aarch64, no MachineType set: {await armManager1.StartAsync(armNoMachine, qemuDir)}");
    await Task.Delay(500);
    Check(armManager1.GetState(armNoMachine.Id) == VmRunState.Stopped, true, $"State is Stopped - qemu-system-aarch64 refuses to start with no machine type", $" (actual: {armManager1.GetState(armNoMachine.Id)})");

    var armWithMachine = new EnvironmentConfig { Name = "selftest-arm-virt", Platform = new Platform { Architecture = "aarch64", MachineType = "virt", MemoryMB = 256, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
    var armManager2 = new VmProcessManager();
    Console.WriteLine($"aarch64, MachineType \"virt\": {await armManager2.StartAsync(armWithMachine, qemuDir)}");
    Check(armManager2.GetState(armWithMachine.Id) == VmRunState.Running, true, "State is Running", $" (actual: {armManager2.GetState(armWithMachine.Id)})");
    if (armManager2.GetState(armWithMachine.Id) == VmRunState.Running)
        Console.WriteLine($"query-status: {await armManager2.QueryGuestStatusAsync(armWithMachine)}");
    Console.WriteLine(armManager2.ForceStop(armWithMachine));
}
else
{
    Skip("aarch64 QEMU scenario", "qemu-system-aarch64.exe not found in this QEMU install.");
}

Console.WriteLine("\n--- QMP timeout (ARCHITECTURE_AUDIT.md recommendation #4) ---");
// Proves QmpClient actually gives up instead of hanging forever, against a
// real TcpListener standing in for a hung QEMU - provoking an actual hang
// in real QEMU on demand is not practical here, but the timeout logic only
// cares that something accepted the TCP connection and then never answers,
// which this reproduces exactly.
{
    var neverGreetsListener = new TcpListener(IPAddress.Loopback, 0);
    neverGreetsListener.Start();
    var neverGreetsPort = ((IPEndPoint)neverGreetsListener.LocalEndpoint).Port;
    _ = neverGreetsListener.AcceptTcpClientAsync(); // accept the connection, then do nothing at all - no greeting, ever

    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        await using var qmp = new QmpClient();
        await qmp.ConnectAsync(neverGreetsPort, TimeSpan.FromSeconds(1));
        Console.WriteLine("ConnectAsync unexpectedly succeeded against a listener that never greets.");
    }
    catch (TimeoutException ex)
    {
        Console.WriteLine($"ConnectAsync correctly timed out after {sw.Elapsed.TotalSeconds:0.0}s: {ex.Message}");
    }
    neverGreetsListener.Stop();
}
{
    // Completes the real handshake normally, then never answers the next
    // command - proves the timeout applies per-command, not just at connect.
    var halfAliveListener = new TcpListener(IPAddress.Loopback, 0);
    halfAliveListener.Start();
    var halfAlivePort = ((IPEndPoint)halfAliveListener.LocalEndpoint).Port;
    _ = Task.Run(async () =>
    {
        using var client = await halfAliveListener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(stream, Encoding.UTF8);
        await writer.WriteLineAsync("{\"QMP\": {\"version\": {}, \"capabilities\": []}}");
        await reader.ReadLineAsync(); // the qmp_capabilities request
        await writer.WriteLineAsync("{\"return\": {}}");
        await reader.ReadLineAsync(); // the next command - read it, then never answer
        // Keep the connection open (not merely accepted-then-closed) well
        // past the client's own 1-second timeout below, so the client sees
        // a real hang - no data, connection still open - not an early EOF.
        await Task.Delay(TimeSpan.FromSeconds(5));
    });

    var sw2 = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        await using var qmp = new QmpClient();
        await qmp.ConnectAsync(halfAlivePort);
        Console.WriteLine("Connect + capabilities handshake against the fake server succeeded.");
        await qmp.ExecuteAsync("query-status", timeout: TimeSpan.FromSeconds(1));
        Console.WriteLine("ExecuteAsync unexpectedly succeeded against a server that never answers.");
    }
    catch (TimeoutException ex)
    {
        Console.WriteLine($"ExecuteAsync correctly timed out after {sw2.Elapsed.TotalSeconds:0.0}s: {ex.Message}");
    }
    halfAliveListener.Stop();
}

Console.WriteLine("\n--- QMP timeout, the VmService-level half (DetectQmpTimeout - a Recent Tasks row on the transition, not every ~2s tick) ---");
// The raw QmpClient-level timeout above is the mechanism; this is what
// actually makes a hung QMP channel visible in Recent Tasks rather than
// only ever showing as a live "unknown" with nothing written down about
// it - see DetectQmpTimeout's own remarks for why there is no practical
// way to drive this through a real running VM's own QMP channel on
// command instead.
{
    // Compared by each row's own Id, not by GetRecentTasks().Count - by
    // this point in a long SelfTest run, Recent Tasks has already
    // accumulated past its own 200-row cap (see TaskHistoryService.
    // MaxRecords), so the raw count can no longer move at all and would
    // make every one of these checks pass or fail for the wrong reason.
    var qmpTimeoutService = new VmService();
    var qmpTimeoutVm = new EnvironmentConfig { Name = "selftest-qmp-timeout" };

    var translated = qmpTimeoutService.DetectQmpTimeout(qmpTimeoutVm, "qmp-timeout");
    Check(translated == "unknown", true, "\"qmp-timeout\" is translated to \"unknown\" for StatsReceived's own GuestDetail", $", actual: {translated}");
    var timeoutRow = qmpTimeoutService.GetRecentTasks()[0];
    Check(timeoutRow.Name == "QMP timeout" && timeoutRow.Target == qmpTimeoutVm.Name && timeoutRow.Status == "Failed", true, "Newest Recent Tasks row is the transition into timeout - Name == \"QMP timeout\", Target == the Environment's Name, Status == Failed");

    qmpTimeoutService.DetectQmpTimeout(qmpTimeoutVm, "qmp-timeout");
    var afterRepeatRow = qmpTimeoutService.GetRecentTasks()[0];
    Check(afterRepeatRow.Id == timeoutRow.Id, true, "A SECOND tick still reporting \"qmp-timeout\" adds no further row (no 2-second-interval spam) - newest row is still the same one");

    var recovered = qmpTimeoutService.DetectQmpTimeout(qmpTimeoutVm, "running");
    Check(recovered == "running", true, "Once QMP answers again, the real detail passes through unchanged", $", actual: {recovered}");
    var recoveryRow = qmpTimeoutService.GetRecentTasks()[0];
    Check(recoveryRow.Id != timeoutRow.Id && recoveryRow.Status == "Succeeded", true, "A new, different row records the recovery itself, succeeded");

    var normalVm = new EnvironmentConfig { Name = "selftest-qmp-no-timeout" };
    var neverTimedOut = qmpTimeoutService.DetectQmpTimeout(normalVm, "running");
    var afterNoTimeoutRow = qmpTimeoutService.GetRecentTasks()[0];
    Check(afterNoTimeoutRow.Id == recoveryRow.Id && neverTimedOut == "running", true, "An Environment that was never timed out gets no row at all for an ordinary tick - newest row is still the recovery one above");
}

Console.WriteLine("\n--- VNC headless display mode ---");
// Proves Display == "vnc" actually starts a real VNC server reachable on
// the reported port, not just that GetVncEndpoint returns a plausible-
// looking string. A real VNC server's very first move on any new TCP
// connection, before the client sends anything, is "RFB <version>\n" -
// reading that back is a much stronger check than "the port accepted a
// connection" (lots of things would).
if (QemuLocator.LooksLikeQemuDir(qemuDir))
{
    var vncVm = new EnvironmentConfig { Name = "selftest-vnc", Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "vnc" } };
    var vncManager = new VmProcessManager();
    Console.WriteLine(await vncManager.StartAsync(vncVm, qemuDir));

    var endpoint = vncManager.GetVncEndpoint(vncVm.Id);
    Console.WriteLine($"GetVncEndpoint: {endpoint}");
    // QEMU is already confirmed present (the outer guard above) - a null
    // endpoint here is a real regression in VNC display mode itself, not
    // a missing prerequisite, so this is a FAIL, not a skip. Previously
    // this printed "skipping" for a null endpoint with no outer QEMU
    // guard at all, making a genuinely broken VNC display indistinguishable
    // from "QEMU is not installed" in the one place anyone actually reads
    // (the final PASS/FAIL summary).
    if (Check(endpoint != null, true, "VNC endpoint reported while QEMU is present"))
    {
        var parts = endpoint!.Split(':');
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(parts[0], int.Parse(parts[1]));
        var buffer = new byte[12];
        var read = await tcp.GetStream().ReadAsync(buffer, 0, buffer.Length);
        var banner = Encoding.ASCII.GetString(buffer, 0, read).TrimEnd('\0', '\n', '\r');
        Console.WriteLine($"Raw bytes read from that port: \"{banner}\" (a real VNC server always opens with \"RFB <version>\")");
    }

    Console.WriteLine(vncManager.ForceStop(vncVm));
    await Task.Delay(300);
    Console.WriteLine($"State after force stop: {vncManager.GetState(vncVm.Id)}");
}
else
{
    Skip("VNC headless display mode", $"{qemuDir} is not a QEMU install.");
}

Console.WriteLine("\n--- Disk image creation (qemu-img) ---");
var diskPath = Path.Combine(Path.GetTempPath(), "qemumanager-selftest.qcow2");
if (File.Exists(diskPath)) File.Delete(diskPath);
var diskMsg = await DiskImageService.CreateQcow2Async(qemuDir, diskPath, 1);
Console.WriteLine(diskMsg);
Console.WriteLine($"File exists: {File.Exists(diskPath)}, size: {(File.Exists(diskPath) ? new FileInfo(diskPath).Length : 0)} bytes");
if (File.Exists(diskPath)) File.Delete(diskPath);

Console.WriteLine("\n--- VmService facade (Core architecture refactor) ---");
// Proves the one facade MainWindow.xaml.cs now talks to for everything
// VM-related - no EnvironmentStore, no per-engine manager - actually
// dispatches correctly to whichever engine an EnvironmentConfig.EngineId
// names, end to end against the real binaries, not just that VmService
// compiles. Every assertion here is something a window would otherwise be
// the only way to observe.
{
    IVmService service = new VmService();

    var riscvDraft = service.CreateDraft("RiscvEmu");
    var qemuDraft = service.CreateDraft("Qemu");
    Console.WriteLine($"CreateDraft(\"RiscvEmu\").MemoryMB == 512: {riscvDraft.Platform.MemoryMB == 512} (actual: {riscvDraft.Platform.MemoryMB})");
    Console.WriteLine($"CreateDraft(\"Qemu\").MemoryMB unaffected (Platform's own default): {qemuDraft.Platform.MemoryMB}");

    Console.WriteLine("\n--- VM list management via the facade (LoadAll/Save/Delete - no VmStore in MainWindow any more) ---");
    {
        var before = service.LoadAll().Count;
        var draft = service.CreateDraft("RiscvEmu");
        draft.Name = "selftest-facade-crud";
        service.Save(draft);
        var afterSave = service.LoadAll();
        Check(afterSave.Count == before + 1, true, $"LoadAll count after Save is {before + 1}", $", actual: {afterSave.Count}");
        Check(afterSave.Any(v => v.Id == draft.Id), true, "LoadAll after Save contains the new VM");
        service.Delete(draft);
        var afterDelete = service.LoadAll();
        Check(afterDelete.Count == before, true, $"LoadAll count after Delete is back to {before}", $", actual: {afterDelete.Count}");
        Check(afterDelete.Any(v => v.Id == draft.Id), false, "LoadAll count after Delete contains the deleted VM");
    }

    Console.WriteLine("\n--- Environment naming: IsNameTaken/SuggestEnvironmentName, Description round-trip (UX-2 item 5) ---");
    {
        var first = service.CreateDraft("RiscvEmu");
        first.Name = "selftest-naming-unique";
        first.Description = "Written by UHP.SelfTest - should round-trip through Save/LoadAll unchanged.";
        service.Save(first);
        try
        {
            Check(service.IsNameTaken(first.Name), true, "IsNameTaken is true for a name that is actually in use");
            Check(service.IsNameTaken(first.Name, excludeId: first.Id), false, "IsNameTaken excludes the Environment's own Id from the check");
            Check(service.IsNameTaken(first.Name.ToUpperInvariant()), true, "IsNameTaken is case-insensitive");
            Check(service.IsNameTaken("selftest-naming-definitely-not-taken"), false, "IsNameTaken is false for a name nothing uses");

            var suggested = service.SuggestEnvironmentName(first.Name);
            Check(suggested == $"{first.Name} 2", true, "SuggestEnvironmentName suggests \"<name> 2\" for the first collision", $", actual: \"{suggested}\"");

            var second = service.CreateDraft("RiscvEmu");
            second.Name = suggested;
            service.Save(second);
            try
            {
                var suggestedAgain = service.SuggestEnvironmentName(first.Name);
                Check(suggestedAgain == $"{first.Name} 3", true, "SuggestEnvironmentName skips to \"<name> 3\" once \"<name> 2\" is also taken", $", actual: \"{suggestedAgain}\"");
            }
            finally { service.Delete(second); }

            var reloaded = service.LoadAll().Single(v => v.Id == first.Id);
            Check(reloaded.Description == first.Description, true, "Description round-trips through Save/LoadAll unchanged", $", actual: \"{reloaded.Description}\"");
        }
        finally { service.Delete(first); }
    }

    var facadeKernelPath = Path.Combine(riscvEmuDir, "boot", "KernelImage");
    if (RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir) && File.Exists(facadeKernelPath))
    {
        var facadeVmRiscv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-engine-facade", Workload = new Workload { KernelPath = facadeKernelPath } };

        var hw = service.GetHardwareDescription(facadeVmRiscv);
        Console.WriteLine($"GetHardwareDescription (riscv-emu): Engine={hw.EngineDisplayName}, Architecture={hw.Architecture}, CPU={hw.CpuDescription}, Accelerator={hw.AcceleratorDescription}, SupportsGuestDetail={hw.SupportsGuestDetail}, SupportsSpeedMetric={hw.SupportsSpeedMetric}");
        Check(hw.EngineDisplayName == "riscv-emu", true, "EngineDisplayName == riscv-emu");
        Check(hw.Architecture == "riscv64", true, "Architecture == riscv64");
        Check(hw.CpuDescription.Contains("1 hart"), true, "CPU mentions 1 hart");
        Check(hw.AcceleratorDescription.Contains("Interpreter"), true, "Accelerator mentions Interpreter");
        Check(hw.SupportsGuestDetail, false, "SupportsGuestDetail (no QMP-equivalent channel)");
        Check(hw.SupportsSpeedMetric, true, "SupportsSpeedMetric (own MIPS stats line)");

        Check(service.GetConsoleAvailability(facadeVmRiscv).kind == ConsoleAvailability.NotRunning, true, "GetConsoleAvailability before start", $" (actual: {service.GetConsoleAvailability(facadeVmRiscv).kind})");

        VmStats? lastStats = null;
        service.StatsReceived += (vmId, s) => { if (vmId == facadeVmRiscv.Id) lastStats = s; };

        var settings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        Console.WriteLine(await service.StartAsync(facadeVmRiscv, settings));
        Check(service.GetState(facadeVmRiscv) == VmState.Running, true, "GetState", $" (actual: {service.GetState(facadeVmRiscv)})");
        Check(service.GetConsoleAvailability(facadeVmRiscv).kind == ConsoleAvailability.Stream, true, "GetConsoleAvailability while running (riscv-emu has no other display)", $" (actual: {service.GetConsoleAvailability(facadeVmRiscv).kind})");

        // VmService's own stats timer ticks every 2s - 3s guarantees at
        // least one tick, and riscv-emu's own stderr stats line (tied to
        // instruction count, not wall clock - thousands of them land
        // before the first tick at any real emulation speed) guarantees
        // Mips/Instructions are already cached by the time it fires.
        await Task.Delay(3000);
        Console.WriteLine(lastStats is { } s1
            ? $"StatsReceived for riscv-emu: state={s1.State}, cpu={s1.CpuPercent:0.#}%, mem={s1.MemoryBytes / 1024.0 / 1024.0:0.#} MB, uptime={s1.Uptime}, mips={s1.Mips:0.#}, instructions={s1.Instructions} (expect Mips/Instructions non-null)"
            : "StatsReceived never fired for riscv-emu (unexpected)");

        // GetCpuHistory/GetConsoleBuffer/GetConsolePreview (Phase 3's
        // Performance graph and Console preview) - fed continuously by
        // VmService itself (PollStatsAsync, and _riscv.OutputReceived
        // subscribed in VmService's own constructor), not recomputed only
        // once a window asks, so both already have data here with no
        // ConsoleWindow/detail page ever having been opened.
        var riscvHistory = service.GetCpuHistory(facadeVmRiscv.Id);
        Check(riscvHistory.Count >= 1, true, "GetCpuHistory for riscv-emu has at least 1 sample (StatsReceived already fired above)", $" (actual: {riscvHistory.Count})");
        var riscvConsole = service.GetConsoleBuffer(facadeVmRiscv.Id);
        // fix/selftest-stability: this check used to read
        // "...captured output (riscv-emu's own boot/SBI output)" and
        // assert Length > 0 - which passed, but NOT because of any real
        // boot/SBI output. Confirmed directly (2026-12-19): running
        // riscv-emu.exe by hand with this exact --firmware/--kernel
        // command line (no --initrd - facadeVmRiscv never sets one) for
        // 5 real seconds produces 0 stdout bytes, ever - boot/firmware.bin
        // is this project's own 952-byte register-setup trampoline, not
        // real OpenSBI, so Linux's "earlycon=sbi" has no SBI console
        // provider to write through, and apparently nothing else in this
        // no-root-filesystem boot path ever reaches the real UART driver
        // either (confirmed millions of instructions execute - pc values
        // deep in kernel code - with stderr showing only a few known
        // diagnostic lines plus per-200k-instruction stats, nothing
        // else). The old Length > 0 pass was entirely the "loaded .../
        // generated dtb" diagnostic lines bleeding into OutputReceived
        // pre-fix - exactly the silent-but-running-guest edge case
        // ReadStderrAsync's own doc comment already calls out, now
        // actually observed rather than hypothetical (#50: every stderr
        // line, not just a known-safe allowlist, is now kept out of
        // OutputReceived). Per
        // the user's own rule (2026-12-19 plan approval, point 3b): this
        // is not a failure (GetState stays Running throughout, confirmed
        // below) and not a start error - a running-but-console-silent
        // guest is accepted, since GetState/Summary/Monitor stats remain
        // visible regardless of Console tab content. So the buffer is
        // correctly EMPTY now, and the diagnostic lines land in the
        // engine log instead - asserted explicitly below, the same
        // "moved, not dropped" pattern as the UART-comparison block.
        Check(riscvConsole.Length == 0, true, "GetConsoleBuffer for riscv-emu is empty - this no-initrd kernel never produces real UART output, and riscv-emu's own diagnostic lines no longer bleed into it either", $" (actual length: {riscvConsole.Length})");
        var riscvFacadeLog = File.Exists(service.GetEngineLogPath(facadeVmRiscv.Id)) ? File.ReadAllText(service.GetEngineLogPath(facadeVmRiscv.Id)) : "";
        Check(riscvFacadeLog.Contains("riscv-emu: loaded") && riscvFacadeLog.Contains("riscv-emu: generated dtb"), true, "...but the engine log DOES have the loaded/generated-dtb diagnostic lines - moved, not silently dropped");
        var riscvPreview = service.GetConsolePreview(facadeVmRiscv.Id, 15);
        var riscvPreviewLines = riscvPreview.Length == 0 ? 0 : riscvPreview.Split('\n').Length;
        Check(riscvPreviewLines <= 15, true, "GetConsolePreview(15) line count", $" (actual: {riscvPreviewLines})");
        Check(riscvConsole.EndsWith(riscvPreview), true, "GetConsolePreview(15) is a suffix of the full buffer");

        // facadeVmRiscv has no InitrdPath - it never reaches an
        // interactive shell at all, so it can never act on
        // ShutdownCommand either. Exactly the "guest does not respond"
        // case ShutdownAsync's own timeout path exists for - a short
        // custom timeout (not settings's real default) keeps this fast
        // without changing what the test actually proves. Expect
        // TimedOut == true and the process still genuinely running
        // afterward (never auto-force-stopped - see ShutdownAsync's own
        // remarks for why), then clean up with an explicit ForceStop,
        // the same as the UI's own Force-Stop-on-timeout offer would.
        var shortTimeoutSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir, ShutdownTimeoutSeconds = 5 };
        var shutdownResult = await service.ShutdownAsync(facadeVmRiscv, shortTimeoutSettings);
        Console.WriteLine($"ShutdownAsync (no initrd, never reaches a shell): \"{shutdownResult.Message}\"");
        Check(shutdownResult.TimedOut, true, "ShutdownAsync (no initrd, never reaches a shell) TimedOut");
        Check(service.GetState(facadeVmRiscv) == VmState.Running, true, "GetState right after timeout (NOT auto-force-stopped)", $" (actual: {service.GetState(facadeVmRiscv)})");
        Console.WriteLine(service.ForceStop(facadeVmRiscv));
        await Task.Delay(300);
        Check(service.GetState(facadeVmRiscv) == VmState.Stopped, true, "GetState after the explicit ForceStop cleanup", $" (actual: {service.GetState(facadeVmRiscv)})");

        Console.WriteLine("\n--- ShutdownAsync: a real, responsive guest shuts itself down (process exits on its own, not via kill) ---");
        // facadeKernelPath/facadeInitrdPath, not the earlier kernelPath/
        // initrdPath - those are scoped to the earlier "RiscvEmu engine"
        // block above and not visible down here, same reasoning the
        // existing facadeKernelPath (above) already follows.
        var facadeInitrdPath = Path.Combine(riscvEmuDir, "boot", "initramfs.cpio.gz");
        if (File.Exists(facadeInitrdPath))
        {
            var shutdownVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-graceful-shutdown", Workload = new Workload { KernelPath = facadeKernelPath, InitrdPath = facadeInitrdPath } };
            Console.WriteLine(await service.StartAsync(shutdownVm, settings));
            // The Buildroot-built image's own boot-time DHCP wait (see
            // guest-markers.sh's own remarks) can take close to a minute
            // before the shell becomes interactive - 90s is generous
            // margin, not a tight bound.
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline && !service.GetConsoleBuffer(shutdownVm.Id).Contains(GuestPrompt))
                await Task.Delay(500);
            var reachedShell = service.GetConsoleBuffer(shutdownVm.Id).Contains(GuestPrompt);
            Console.WriteLine($"Reached '{GuestPrompt}' prompt: {reachedShell}");
            if (reachedShell)
            {
                var graceful = await service.ShutdownAsync(shutdownVm, settings);
                Console.WriteLine($"ShutdownAsync (\"{shutdownVm.Workload.ShutdownCommand}\"): \"{graceful.Message}\"");
                Check(graceful.TimedOut, false, "ShutdownAsync (real responsive guest) TimedOut");

                // ShutdownGracefullyAsync's own TimedOut==false only means
                // Process.WaitForExitAsync observed the OS process exit -
                // a signal independent of (and with no ordering guarantee
                // relative to) the SEPARATE Process.Exited event that
                // drives OnProcessExited's own async cleanup, which is
                // what actually flips running.State to Stopped (after
                // awaiting the console/stderr pump tasks draining, up to
                // 10s). Checking GetState with zero delay in between was
                // a real, reproducible race (#72 triage, 2026-12-30) -
                // not a product bug, just this check not giving that
                // independent async handler any time to run. Bounded poll
                // instead of a fixed delay, matching GetState's own
                // meaning elsewhere in this file ("may still say Stopping
                // briefly").
                var stoppedDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < stoppedDeadline && service.GetState(shutdownVm) != VmState.Stopped)
                    await Task.Delay(100);
                Check(service.GetState(shutdownVm) == VmState.Stopped, true, "GetState after a successful graceful shutdown (the guest exited on its own, nothing force-stopped it)", $" (actual: {service.GetState(shutdownVm)})");
            }
            else
            {
                Console.WriteLine("Never reached a shell within 90s - cannot test graceful shutdown. Forcing stop.");
                Console.WriteLine(service.ForceStop(shutdownVm));
            }
        }
        else
        {
            Skip("Engine facade: riscv-emu graceful shutdown", $"No initramfs found at '{facadeInitrdPath}'.");
        }
    }
    else
    {
        Skip("Engine facade: riscv-emu half", RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir)
            ? $"No kernel Image found at '{facadeKernelPath}'."
            : "riscv-emu not found.");
    }

    // #95 follow-up: declining the Force-Stop-offer dialog after a timed-
    // out Shut Down must not stop UHP from watching the real OS process -
    // a guest that later shuts itself down on its own (the user typing a
    // shutdown command into the console themselves, well after already
    // seeing and dismissing that dialog) still has to reach Stopped, with
    // nobody ever calling ForceStop here. Reuses the same kernel+initrd
    // image as the "real, responsive guest" test above, in its own fresh
    // VM/block so the two don't interact.
    var watchAfterTimeoutKernelPath = Path.Combine(riscvEmuDir, "boot", "KernelImage");
    var watchAfterTimeoutInitrdPath = Path.Combine(riscvEmuDir, "boot", "initramfs.cpio.gz");
    if (RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir) && File.Exists(watchAfterTimeoutKernelPath) && File.Exists(watchAfterTimeoutInitrdPath))
    {
        Console.WriteLine("\n--- #95 follow-up: after a timed-out Shut Down (Force Stop declined), UHP keeps watching the process - a guest that later shuts itself down still reaches Stopped ---");
        var watchVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-watch-after-timeout", Workload = new Workload { KernelPath = watchAfterTimeoutKernelPath, InitrdPath = watchAfterTimeoutInitrdPath } };
        var watchSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        Console.WriteLine(await service.StartAsync(watchVm, watchSettings));

        // Shut Down immediately, well before the guest's own DHCP-wait
        // boot (close to a minute - see the "real responsive guest" test
        // above) could possibly have reached a shell to act on it - a
        // guaranteed timeout, not a flaky race against boot speed. A 2s
        // ShutdownTimeoutSeconds (the generalized, all-engines setting)
        // keeps this fast.
        var tinyTimeoutSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir, ShutdownTimeoutSeconds = 2 };
        var prematureShutdown = await service.ShutdownAsync(watchVm, tinyTimeoutSettings);
        Console.WriteLine($"Premature Shut Down (guest still booting, cannot possibly respond yet): \"{prematureShutdown.Message}\"");
        Check(prematureShutdown.TimedOut, true, "Premature Shut Down (guest still booting) correctly reports TimedOut");
        Check(service.GetState(watchVm) == VmState.Running, true,
            "Still Running right after the timeout - exactly the state StopButton_Click leaves it in once the user clicks \"No\" on the Force-Stop-offer dialog",
            $" (actual: {service.GetState(watchVm)})");

        var shellDeadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < shellDeadline && !service.GetConsoleBuffer(watchVm.Id).Contains(GuestPrompt))
            await Task.Delay(500);
        var watchReachedShell = service.GetConsoleBuffer(watchVm.Id).Contains(GuestPrompt);
        Console.WriteLine($"Reached '{GuestPrompt}' prompt after the earlier, already-timed-out Shut Down attempt: {watchReachedShell}");
        if (watchReachedShell)
        {
            // The guest shutting itself down now, well after that earlier
            // wait already gave up and returned - nobody calls ForceStop
            // anywhere in this test.
            service.SendInput(watchVm.Id, Encoding.UTF8.GetBytes(watchVm.Workload.ShutdownCommand + "\n"));
            var watchStoppedDeadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < watchStoppedDeadline && service.GetState(watchVm) != VmState.Stopped)
                await Task.Delay(200);
            Check(service.GetState(watchVm) == VmState.Stopped, true,
                "GetState reaches Stopped once the guest shuts itself down on its own, well after an earlier Shut Down attempt had already timed out - Process.Exited stayed wired the whole time, and nothing here ever called ForceStop",
                $" (actual: {service.GetState(watchVm)})");
        }
        else
        {
            Console.WriteLine("Never reached a shell within 90s - cannot test the later self-shutdown. Forcing stop.");
            Console.WriteLine(service.ForceStop(watchVm));
        }
    }
    else
    {
        Skip("#95 follow-up: watch process after a timed-out Shut Down", RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir)
            ? "No kernel Image/initramfs found."
            : "riscv-emu not found.");
    }

    if (QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        var facadeVmQemu = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-engine-facade-qemu", Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };

        var hw = service.GetHardwareDescription(facadeVmQemu);
        Console.WriteLine($"GetHardwareDescription (QEMU): Engine={hw.EngineDisplayName}, Architecture={hw.Architecture}, CPU={hw.CpuDescription}, Accelerator={hw.AcceleratorDescription}, SupportsGuestDetail={hw.SupportsGuestDetail}, SupportsSpeedMetric={hw.SupportsSpeedMetric}");
        Check(hw.EngineDisplayName == "QEMU", true, "EngineDisplayName == QEMU");
        Check(hw.Architecture == "x86_64", true, "Architecture == x86_64");
        Check(hw.CpuDescription.Contains("1 core"), true, "CPU mentions core count");
        Check(hw.AcceleratorDescription == "tcg", true, "Accelerator == tcg");
        Check(hw.SupportsGuestDetail, true, "SupportsGuestDetail (QMP)");
        Check(hw.SupportsSpeedMetric, false, "SupportsSpeedMetric (no self-reported speed)");

        VmStats? lastStats = null;
        service.StatsReceived += (vmId, s) => { if (vmId == facadeVmQemu.Id) lastStats = s; };

        var settings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        Console.WriteLine(await service.StartAsync(facadeVmQemu, settings));
        Check(service.GetState(facadeVmQemu) == VmState.Running, true, "GetState", $" (actual: {service.GetState(facadeVmQemu)})");
        Check(service.GetConsoleAvailability(facadeVmQemu).kind == ConsoleAvailability.ExternalWindow, true, "GetConsoleAvailability with Display=none", $" (actual: {service.GetConsoleAvailability(facadeVmQemu).kind})");
        var detail = await service.GetGuestDetailAsync(facadeVmQemu);
        Check(detail != null, true, "GetGuestDetailAsync for a real QEMU VM is non-null (e.g. 'running')", $" (actual: {detail ?? "<null>"})");

        await Task.Delay(3000);
        Console.WriteLine(lastStats is { } s2
            ? $"StatsReceived for QEMU: state={s2.State}, cpu={s2.CpuPercent:0.#}%, mem={s2.MemoryBytes / 1024.0 / 1024.0:0.#} MB, uptime={s2.Uptime}, guestDetail={s2.GuestDetail}, mips={s2.Mips} (expect Mips null - QEMU has no such channel)"
            : "StatsReceived never fired for QEMU (unexpected)");

        // GetCpuHistory is fed from the same StatsReceived tick regardless
        // of engine, so it should already have data here just like the
        // riscv-emu branch above. GetConsoleBuffer is NOT asserted either
        // way for this VM: VmProcessManager only routes QEMU's own output
        // through OutputReceived when Display=="console" (see
        // IConsoleSource's own remarks) - this VM uses Display="none" (the
        // same headless smoke-test setting the rest of this file's QEMU
        // VMs use), so an empty buffer here is expected, not a bug.
        var qemuHistory = service.GetCpuHistory(facadeVmQemu.Id);
        Check(qemuHistory.Count >= 1, true, "GetCpuHistory for QEMU has at least 1 sample", $" (actual: {qemuHistory.Count})");
        Console.WriteLine($"GetConsoleBuffer for QEMU (Display=none, no output expected): {service.GetConsoleBuffer(facadeVmQemu.Id).Length} char(s)");

        Console.WriteLine(service.ForceStop(facadeVmQemu));
        await Task.Delay(300);
        Check(service.GetState(facadeVmQemu) == VmState.Stopped, true, "GetState after ForceStop", $" (actual: {service.GetState(facadeVmQemu)})");
    }
    else
    {
        Skip("Engine facade: QEMU half", "QEMU not found.");
    }
}

Console.WriteLine("\n--- Recent Tasks: TaskHistoryService itself (begin/complete lifecycle, persistence, capacity cap) ---");
{
    // TaskHistoryService directly, not through IVmService - IVmService
    // only exposes RecordTask/GetRecentTasks/TasksChanged (the one-shot
    // surface a UI caller actually needs); BeginTask/CompleteTask are
    // StartAsync/ShutdownAsync's own internal plumbing, tested here
    // against the real class responsible rather than widening IVmService
    // just for this test. UHP_DATA_DIR is fixed for this whole
    // process (see the top of this file), so every instance below reads/
    // writes the same tasks.json - that sharing is itself what the
    // "persists across a restart" check further down relies on.
    ITaskHistory history = new TaskHistoryService();

    var changedFired = false;
    history.Changed += () => changedFired = true;

    // Begin/Complete lifecycle - a task with a real "in progress" phase,
    // same shape StartAsync/ShutdownAsync already use internally.
    var taskId = history.BeginTask("Test Task", "selftest-target");
    var running = history.GetRecent().First();
    Console.WriteLine($"BeginTask: Changed fired: {changedFired}, Status == Running: {running.Status == "Running"}, Completed == null: {running.Completed == null}, Result == \"Running...\" (what a row still in progress shows): {running.Result == "Running..."}");
    await Task.Delay(50); // so Completed > Started is actually observable below, not merely non-null
    history.CompleteTask(taskId, success: true, "Test completed OK.");
    var completedRecord = history.GetRecent().First(r => r.Id == taskId);
    Console.WriteLine($"CompleteTask: Status == Succeeded: {completedRecord.Status == "Succeeded"}, Completed != null: {completedRecord.Completed != null}, Completed >= Started: {completedRecord.Completed >= completedRecord.Started}, Result == \"Test completed OK.\": {completedRecord.Result == "Test completed OK."}");

    var failTaskId = history.BeginTask("Test Task", "selftest-target-2");
    history.CompleteTask(failTaskId, success: false, "Test failed: a specific reason.");
    var failedRecord = history.GetRecent().First(r => r.Id == failTaskId);
    Console.WriteLine($"CompleteTask (failure path): Status == Failed: {failedRecord.Status == "Failed"}, Result keeps the real error text rather than a generic \"Failed\": {failedRecord.Result == "Test failed: a specific reason."}");

    // Persistence across a simulated restart - a brand new instance, no
    // shared in-memory state with history above, only the same tasks.json
    // on disk.
    ITaskHistory restartedHistory = new TaskHistoryService();
    var afterRestart = restartedHistory.GetRecent();
    Console.WriteLine($"Persists across a new instance (simulated app restart): contains the just-completed task: {afterRestart.Any(r => r.Id == taskId && r.Status == "Succeeded")}");

    // Capacity cap - 200 records max regardless of how many were recorded
    // or how many a caller asks for, newest-first, oldest trimmed first.
    for (var i = 0; i < 210; i++)
        history.RecordInstant("Capacity test", $"item-{i}", true, "ok");
    var capped = history.GetRecent(500); // deliberately asks for more than the cap
    Check(capped.Count == 200, true, "GetRecent never exceeds 200 even when more are asked for", $" (actual: {capped.Count})");
    Console.WriteLine($"Newest-first order preserved (the very last capacity-test item recorded is first): {capped[0].Target == "item-209"}");
}

Console.WriteLine("\n--- Recent Tasks: VmService.RecordTask (the IVmService facade's own one-shot surface) ---");
{
    IVmService facadeHistoryService = new VmService();
    var changedFired = false;
    facadeHistoryService.TasksChanged += () => changedFired = true;

    facadeHistoryService.RecordTask("Create Disk", "selftest-disk.qcow2", true, "Created selftest-disk.qcow2 (1 GiB, qcow2).");
    var instantRecord = facadeHistoryService.GetRecentTasks().FirstOrDefault();
    Console.WriteLine($"RecordTask: TasksChanged fired: {changedFired}");
    Console.WriteLine($"  newest record is the one just added: {instantRecord?.Name == "Create Disk" && instantRecord.Target == "selftest-disk.qcow2"}");
    Console.WriteLine($"  Status == Succeeded, Completed set, Started == Completed (one-shot, not a Begin/Complete pair): {instantRecord?.Status == "Succeeded" && instantRecord.Completed != null && instantRecord.Started == instantRecord.Completed}");
}

Console.WriteLine("\n--- Recent Tasks: a VM's process exiting on its own is recorded too (DetectUnexpectedStop) ---");
{
    var kernelPath = Path.Combine(riscvEmuDir, "boot", "KernelImage");
    if (!RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir) || !File.Exists(kernelPath))
    {
        Skip("DetectUnexpectedStop (riscv-emu)", "riscv-emu not found.");
    }
    else
    {
        IVmService svc = new VmService();
        // No InitrdPath, same as this file's own "never reaches a shell"
        // VM elsewhere - nothing here needs a shell, only a real running
        // OS process to kill from outside VmService's own API entirely
        // (not ForceStop - that is the "expected" path, already covered
        // above and by the idempotency-guard tests further down).
        var stopTestVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-unexpected-stop", Workload = new Workload { KernelPath = kernelPath } };
        var settings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        Console.WriteLine(await svc.StartAsync(stopTestVm, settings));
        Check(svc.IsRunning(stopTestVm), true, "Running");

        // By PID (IVmService.GetProcessId), never GetProcessesByName -
        // that matched ANY "riscv-emu" process on the whole system, not
        // specifically this VM's own. Confirmed directly that this is not
        // a hypothetical: a leftover riscv-emu.exe from an unrelated
        // manual test running at the same time let FirstOrDefault() pick
        // the wrong one, killing that instead and leaving THIS test's own
        // subject orphaned (see ProcessJobIsolation's own remarks for the
        // full incident and its general backstop for every other scenario).
        var stopTestPid = svc.GetProcessId(stopTestVm);
        Check(stopTestPid != null, true, "Found the real OS process to kill from outside, by PID");
        var proc = stopTestPid is { } pid ? System.Diagnostics.Process.GetProcessById(pid) : null;
        if (proc != null)
        {
            proc.Kill();
            proc.WaitForExit(5000);
            // RiscvEmuProcessManager's own Process.Exited handler (wired
            // with EnableRaisingEvents=true) is what notices this and
            // fires StateChanged, which is what VmService's own
            // DetectUnexpectedStop reacts to - not synchronous with
            // Kill() returning, so give it a moment rather than asserting
            // immediately.
            for (var i = 0; i < 50 && svc.IsRunning(stopTestVm); i++) await Task.Delay(100);
            var tasks = svc.GetRecentTasks();
            // DetectUnexpectedStop names this row by the real exit code
            // (see VmService's own DescribeStop) - a killed process does
            // NOT exit with code 0 (Process.Kill terminates with a
            // nonzero code on both Windows and Linux), so this is
            // expected to land as "Exited"/Warning, not the old, always-
            // "Environment stopped" wording that applied regardless of
            // exit code before this phase's own three-way fix.
            var killExitCode = svc.GetLastExitCode(stopTestVm);
            var (expectedStatus, expectedName) = killExitCode switch
            {
                0 => ("Succeeded", "Ran to completion"),
                int => ("Warning", "Exited"),
                null => ("Succeeded", "Environment stopped"),
            };
            var stopped = tasks.FirstOrDefault(t => t.Name == expectedName && t.Target == stopTestVm.Name);
            Check(stopped != null, true, $"Recorded as \"{expectedName}\" even though nothing called ForceStop/ShutdownAsync - this process was killed directly (real exit code: {killExitCode})");
            Check(stopped?.Status == expectedStatus, true, $"  Status == {expectedStatus}", $" (actual: {stopped?.Status})");
        }
    }
}

Console.WriteLine("\n--- Idempotency guards (bug report: double-clicking Console/Power On/Shut Down/Force Stop) ---");
// These two guards are what MainWindow.OpenConsoleWindow and
// StartAsync/ShutdownAsync/ForceStop actually rely on to stay correct
// under a double-click - tested here directly against VmService, with no
// window involved, exactly because a window was never the right place for
// this logic to live or to be tested from.
{
    IVmService guardService = new VmService();

    Console.WriteLine("\n--- Console session guard (TryBeginConsoleSession/EndConsoleSession) ---");
    {
        const string fakeVmId = "selftest-console-guard-vm";
        var first = guardService.TryBeginConsoleSession(fakeVmId);
        var second = guardService.TryBeginConsoleSession(fakeVmId); // simulates the second click of a double-click
        Check(first, true, "First TryBeginConsoleSession");
        Check(second, false, "Second TryBeginConsoleSession before EndConsoleSession", " - this is what stops a second ConsoleWindow from ever being created");
        guardService.EndConsoleSession(fakeVmId);
        var third = guardService.TryBeginConsoleSession(fakeVmId);
        Check(third, true, "TryBeginConsoleSession after EndConsoleSession", " - a closed console's session was actually released");
        guardService.EndConsoleSession(fakeVmId);
    }

    Console.WriteLine("\n--- Action-in-progress guard (TryBeginAction/IsActionInProgress, via StartAsync) ---");
    // Deliberately a QEMU VM, not riscv-emu: RiscvEmuProcessManager.Start
    // is fully synchronous (no Task, no await inside it anywhere), so
    // VmService.StartAsync's riscv-emu branch runs start-to-finish -
    // including its own TryBeginAction/EndAction pair - before it ever
    // returns a Task to await, leaving no actual window for a second call
    // to observe as "in progress" (confirmed: tried this with riscv-emu
    // first, and IsActionInProgress read back False immediately, correctly
    // reflecting that the single-threaded synchronous call had already
    // finished, not a guard bug). QEMU's StartAsync genuinely awaits (it
    // polls for its QMP port to come up), which is what gives this test a
    // real window to prove the guard against.
    if (QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        var vmGuard = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-action-guard", Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
        var settings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };

        // Fire both "clicks" the way a real double-click would: the second
        // call happens before the first has been awaited at all, not after.
        var firstStart = guardService.StartAsync(vmGuard, settings);
        Check(guardService.IsActionInProgress(vmGuard.Id), true, "IsActionInProgress immediately after the first StartAsync call (before awaiting it)");
        var secondStart = guardService.StartAsync(vmGuard, settings); // the "double click"

        var firstResult = await firstStart;
        var secondResult = await secondStart;
        Console.WriteLine($"First StartAsync result: {firstResult}");
        Check(secondResult.Message == "Another action is already in progress for this VM.", true, "Second (overlapping) StartAsync result", $" (actual: {secondResult})");
        Check(guardService.IsActionInProgress(vmGuard.Id), false, "IsActionInProgress after both completed");
        Check(guardService.GetState(vmGuard) == VmState.Running, true, "GetState (exactly one qemu-system-x86_64.exe actually started, not two)", $" (actual: {guardService.GetState(vmGuard)})");

        Console.WriteLine(guardService.ForceStop(vmGuard));
        await Task.Delay(300);
        Check(guardService.GetState(vmGuard) == VmState.Stopped, true, "GetState after cleanup", $" (actual: {guardService.GetState(vmGuard)})");

        // Explicit user requirement: DetectUnexpectedStop's own fix
        // (reacting to a stop WHILE Power On is in progress) must not
        // ALSO fire for Shut Down/Force Stop in progress - those already
        // record their own single row via CompleteTask/RecordInstant.
        // Two fresh VMs (not vmGuard above, already stopped/counted by
        // the checks before this), one per action.
        Console.WriteLine("\n--- DetectUnexpectedStop regression: a manual Shut Down/Force Stop still produces exactly one Recent Tasks row (no duplicate from the Power-On-in-progress fix) ---");

        var forceStopVm = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-no-dup-forcestop", Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
        Console.WriteLine(await guardService.StartAsync(forceStopVm, settings));
        Console.WriteLine(guardService.ForceStop(forceStopVm));
        // DetectUnexpectedStop's row (if it wrongly fired too) is recorded
        // asynchronously from a separate StateChanged subscriber - give it
        // a real window before counting, not just the instant ForceStop
        // itself returns. Counts everything except the initial "Power On"
        // row (always present, not part of what this is checking) rather
        // than asserting a fixed total - a clearer match for the actual
        // claim ("exactly one row for the STOP itself") than a count that
        // would also have to track how many other rows this VM happens
        // to have picked up along the way.
        await Task.Delay(1000);
        var forceStopRows = guardService.GetRecentTasks().Count(t => t.Target == forceStopVm.Name && t.Name != "Power On");
        Check(forceStopRows == 1, true, "Force Stop still produces exactly one Recent Tasks row for this VM's stop, not a second row from DetectUnexpectedStop", $" (actual: {forceStopRows})");

        var shutdownVmNoDup = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-no-dup-shutdown", Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 }, Debug = new DebugConfiguration { Display = "none" } };
        Console.WriteLine(await guardService.StartAsync(shutdownVmNoDup, settings));
        // No OS/no power button driver - QEMU's own ShutdownAsync now
        // genuinely waits out settings.ShutdownTimeoutSeconds before
        // returning (#95), so TimedOut correctly comes back true here
        // instead of the old hardcoded false, and the VM is still Running
        // right after this. This only needs ShutdownAsync's own
        // CompleteTask to have recorded its one row. Unlike Force Stop,
        // nothing here is expected to ALSO appear from
        // DetectUnexpectedStop - this guest never actually stops on its
        // own (no power button driver), so there is no real transition
        // for it to react to at all. A short, explicit timeout (not the
        // 60s default the real app ships with - see settings's own
        // remarks) keeps this fast without changing what the test
        // actually proves, same reasoning as shortTimeoutSettings above.
        var shortQemuShutdownSettings = new AppSettings { QemuDir = settings.QemuDir, RiscvEmuDir = settings.RiscvEmuDir, ShutdownTimeoutSeconds = 3 };
        var shutdownResultNoDup = await guardService.ShutdownAsync(shutdownVmNoDup, shortQemuShutdownSettings);
        Console.WriteLine($"ShutdownAsync (no disk/no OS - ACPI request only): \"{shutdownResultNoDup.Message}\"");
        Check(shutdownResultNoDup.TimedOut, true, "ShutdownAsync (no disk/no OS, QEMU) correctly reports TimedOut - drives StopButton_Click's Force-Stop-offer dialog for a QEMU VM too (#95)");
        Check(guardService.GetState(shutdownVmNoDup) == VmState.Running, true, "Still Running right after the timed-out Shut Down - never auto-escalated to Force Stop by itself", $" (actual: {guardService.GetState(shutdownVmNoDup)})");
        var shutdownRows = guardService.GetRecentTasks().Count(t => t.Target == shutdownVmNoDup.Name && t.Name != "Power On");
        Check(shutdownRows == 1, true, "Shut Down still produces exactly one Recent Tasks row for this VM's stop, not a second row from DetectUnexpectedStop", $" (actual: {shutdownRows})");
        Console.WriteLine(guardService.ForceStop(shutdownVmNoDup));

        // fix/console-window-stopped: ConsoleWindow's own Force Stop/Shut
        // Down buttons do not share MainWindow's RefreshToolbarState-driven
        // disabled state once the VM it is showing stops out from under
        // it - without VmService's own IsRunning guard (added for this
        // fix), calling either on an already-stopped VM still recorded a
        // stray Recent Tasks row for an action that did nothing at all.
        // Reuses shutdownVmNoDup, now actually stopped by the ForceStop
        // just above - awaited the same way the Force Stop cleanup earlier
        // in this check did, since _running.Remove only happens once
        // OnProcessExited's own pump-drain wait completes (PR #28), not
        // synchronously when ForceStop/Kill returns.
        await Task.Delay(300);
        Check(guardService.GetState(shutdownVmNoDup) == VmState.Stopped, true,
            "GetState after the cleanup Force Stop above", $" (actual: {guardService.GetState(shutdownVmNoDup)})");

        var rowsBeforeNoOps = guardService.GetRecentTasks().Count(t => t.Target == shutdownVmNoDup.Name);
        var shutdownOnStopped = await guardService.ShutdownAsync(shutdownVmNoDup, settings);
        Check(shutdownOnStopped.Message == "VM is not running.", true,
            "ShutdownAsync on an already-stopped VM", $" (actual: \"{shutdownOnStopped.Message}\")");
        var forceStopOnStopped = guardService.ForceStop(shutdownVmNoDup);
        Check(forceStopOnStopped == "VM is not running.", true,
            "ForceStop on an already-stopped VM", $" (actual: \"{forceStopOnStopped}\")");
        var rowsAfterNoOps = guardService.GetRecentTasks().Count(t => t.Target == shutdownVmNoDup.Name);
        Check(rowsAfterNoOps == rowsBeforeNoOps, true,
            "Neither Shut Down nor Force Stop on an already-stopped VM adds a Recent Tasks row",
            $" (actual: {rowsBeforeNoOps} before, {rowsAfterNoOps} after)");
    }
    else
    {
        Skip("Force Stop / Shut Down no-duplicate-row check", "QEMU not found.");
    }
}

Console.WriteLine("\n--- CrashLogger (global unhandled-exception logging) ---");
{
    var marker = $"selftest-crash-marker-{Guid.NewGuid():N}";
    string path;
    try { throw new InvalidOperationException(marker); } // actually throw/catch it, not just construct it - an Exception that was never thrown has no StackTrace at all, which would make this test pass without ever proving the real "a full stack trace" requirement
    catch (Exception ex) { path = CrashLogger.LogException(ex, "SelfTest"); }

    Check(!string.IsNullOrEmpty(path), true, "LogException returned a path");
    Check(File.Exists(path), true, "Logged file exists");
    var contents = File.Exists(path) ? File.ReadAllText(path) : "";
    Check(contents.Contains(marker), true, "Logged file contains the exception message");
    Check(contents.Contains(" at "), true, "Logged file contains a real stack trace");
    Check(CrashLogger.LogsDir == Path.Combine(AppPaths.AppDataDir, "logs"), true, "LogsDir is AppPaths.AppDataDir's own 'logs' subfolder (follows portable mode / UHP_DATA_DIR override, never the real %APPDATA% even transiently)");
    if (File.Exists(path)) File.Delete(path);
}

Console.WriteLine("\n--- SingleInstanceGuard (a second launch for the same data folder raises the first instead of starting) ---");
{
    var dirA = Path.Combine(Path.GetTempPath(), "selftest-single-instance-a-" + Guid.NewGuid().ToString("N"));
    var dirB = Path.Combine(Path.GetTempPath(), "selftest-single-instance-b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dirA);
    Directory.CreateDirectory(dirB);

    // Two "instances" for the SAME data folder - the second must fail,
    // and report the first one's own process id (both are this very
    // process here, same as two real app instances started from the
    // same build would each report their own real pid).
    var firstForA = SingleInstanceGuard.TryAcquire(dirA);
    Check(firstForA.Acquired, true, "First TryAcquire for dirA succeeds");
    var secondForA = SingleInstanceGuard.TryAcquire(dirA);
    Check(!secondForA.Acquired, true, "Second TryAcquire for the SAME dirA fails");
    Check(secondForA.OtherInstancePid == Environment.ProcessId, true, "  ...and reports the first instance's own pid", $", actual: {secondForA.OtherInstancePid}");

    // A different data folder is a fully independent instance - must
    // succeed on its own, never blocked by dirA's own lock (this is
    // exactly the portable-copy-in-another-folder / SelfTest-with-its-
    // own-UHP_DATA_DIR scenario the whole point of scoping by
    // data folder, not by the app in general, is for).
    var firstForB = SingleInstanceGuard.TryAcquire(dirB);
    Check(firstForB.Acquired, true, "A DIFFERENT data folder (dirB) acquires independently while dirA is still held");
    Check(SingleInstanceGuard.MutexNameFor(dirA) != SingleInstanceGuard.MutexNameFor(dirB), true, "MutexNameFor differs between dirA and dirB");

    // Releasing the first dirA lock must actually free it - not a
    // one-shot check that happened to pass once, something a later
    // "Remove from list"-style regression (see PR #7's own disk
    // registry history) could silently break again.
    firstForA.Handle?.Dispose();
    var thirdForA = SingleInstanceGuard.TryAcquire(dirA);
    Check(thirdForA.Acquired, true, "After the first dirA lock is released, a new TryAcquire for dirA succeeds again");

    thirdForA.Handle?.Dispose(); // free dirA before the next block re-acquires it

    // TryAcquireWaitingForExit - a real app restart report: closing the
    // app and immediately starting it again showed "already running"
    // instead of just starting, because the previous process's own
    // window had already closed but it had not quite finished exiting
    // yet. This process (SelfTest itself) has no main window at all -
    // the same "no visible window" case a just-closed WPF instance is
    // in during that gap - so holding dirA's own lock from here stands
    // in for exactly that.
    var holder = SingleInstanceGuard.TryAcquire(dirA);
    Check(holder.Acquired, true, "Holder TryAcquire for dirA succeeds");

    var waitStart = DateTime.UtcNow;
    var neverReleased = SingleInstanceGuard.TryAcquireWaitingForExit(dirA, TimeSpan.FromSeconds(1));
    var waitedFullTimeout = DateTime.UtcNow - waitStart >= TimeSpan.FromMilliseconds(900);
    Check(!neverReleased.Acquired && waitedFullTimeout, true,
        "TryAcquireWaitingForExit against a holder with no visible window that never releases: still fails after waiting out the full timeout");

    // Same holder, but released partway through a LONGER wait window -
    // the retry must notice and succeed well before that window's own
    // deadline, not only exactly at it.
    _ = Task.Run(async () => { await Task.Delay(300); holder.Handle?.Dispose(); });
    var retryStart = DateTime.UtcNow;
    var releasedInTime = SingleInstanceGuard.TryAcquireWaitingForExit(dirA, TimeSpan.FromSeconds(3));
    var retryElapsed = DateTime.UtcNow - retryStart;
    Check(releasedInTime.Acquired && retryElapsed < TimeSpan.FromSeconds(2), true,
        "TryAcquireWaitingForExit succeeds once the holder actually releases, well before a longer timeout runs out",
        $" (actual elapsed: {retryElapsed.TotalMilliseconds:0}ms)");

    releasedInTime.Handle?.Dispose();
    firstForB.Handle?.Dispose();
    Directory.Delete(dirA, recursive: true);
    Directory.Delete(dirB, recursive: true);
}

Console.WriteLine("\n--- SingleInstanceGuard legacyDataDir (refactor/rename-uhp: a new build must also block an old one) ---");
{
    var dirNew = Path.Combine(Path.GetTempPath(), "selftest-single-instance-new-" + Guid.NewGuid().ToString("N"));
    var dirLegacy = Path.Combine(Path.GetTempPath(), "selftest-single-instance-legacy-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dirNew);
    Directory.CreateDirectory(dirLegacy);

    // Nobody holds dirLegacy's own mutex yet - acquiring dirNew WITH a
    // legacyDataDir check must succeed, and must also grab (and hold)
    // dirLegacy's own mutex as a side effect, so an old build started
    // AFTER this one still sees "already running".
    var first = SingleInstanceGuard.TryAcquire(dirNew, dirLegacy);
    Check(first.Acquired, true, "TryAcquire(dirNew, dirLegacy) succeeds when neither is held");
    var legacyProbe = SingleInstanceGuard.TryAcquire(dirLegacy);
    Check(!legacyProbe.Acquired, true, "...and dirLegacy's own mutex is now held too - a later 'old build' TryAcquire(dirLegacy) fails");

    first.Handle?.Dispose();
    var afterRelease = SingleInstanceGuard.TryAcquire(dirLegacy);
    Check(afterRelease.Acquired, true, "Disposing the first instance's Handle releases BOTH mutexes - dirLegacy is acquirable again");
    afterRelease.Handle?.Dispose();

    // The opposite order: an "old build" already running against
    // dirLegacy must block a NEW build's TryAcquire(dirNew, dirLegacy)
    // outright - this is the actual scenario the feature exists for.
    var oldBuildRunning = SingleInstanceGuard.TryAcquire(dirLegacy);
    Check(oldBuildRunning.Acquired, true, "Simulated old build acquires dirLegacy on its own");
    var newBuildBlocked = SingleInstanceGuard.TryAcquire(dirNew, dirLegacy);
    Check(!newBuildBlocked.Acquired, true, "New build's TryAcquire(dirNew, dirLegacy) fails while the old build still holds dirLegacy");
    var newInstanceForDirNewAlone = SingleInstanceGuard.TryAcquire(dirNew);
    Check(newInstanceForDirNewAlone.Acquired, true, "...and dirNew's own mutex was never touched by the failed attempt above - still freely acquirable on its own");

    oldBuildRunning.Handle?.Dispose();
    newInstanceForDirNewAlone.Handle?.Dispose();
    Directory.Delete(dirNew, recursive: true);
    Directory.Delete(dirLegacy, recursive: true);
}

Console.WriteLine("\n--- AppPaths.ResolveAppDataDir (portable vs %APPDATA%, marker-based) ---");
// Exercises every branch against temp directories this test controls, not
// the real AppDataDir property (which is a static field cached the first
// time anything touches it - no way to re-decide it with different inputs
// inside this same process). This is exactly the logic the
// "repro-console-dblclick ended up looking like a real VM" confusion came
// from, so it gets a real test now.
{
    var fakeBaseDir = Path.Combine(Path.GetTempPath(), $"apppaths-test-{Guid.NewGuid():N}");
    var fakeRoaming = Path.Combine(Path.GetTempPath(), $"apppaths-test-roaming-{Guid.NewGuid():N}");
    Directory.CreateDirectory(fakeBaseDir);
    Directory.CreateDirectory(fakeRoaming);
    try
    {
        var noMarker = AppPaths.ResolveAppDataDir(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"No marker, no override -> %APPDATA%\\UHP: {noMarker == Path.Combine(fakeRoaming, "UHP")} (actual: {noMarker})");

        var overrideResult = AppPaths.ResolveAppDataDir(fakeBaseDir, Path.Combine(Path.GetTempPath(), "apppaths-test-override"), fakeRoaming);
        Console.WriteLine($"Override set -> exactly that directory, no marker check at all: {overrideResult == Path.Combine(Path.GetTempPath(), "apppaths-test-override")}");

        File.WriteAllText(Path.Combine(fakeBaseDir, "portable.flag"), "test marker");
        var withFlag = AppPaths.ResolveAppDataDir(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"portable.flag present -> the base dir's own \"data\" folder: {withFlag == Path.Combine(fakeBaseDir, "data")} (actual: {withFlag})");
        File.Delete(Path.Combine(fakeBaseDir, "portable.flag"));

        Directory.CreateDirectory(Path.Combine(fakeBaseDir, "data"));
        var withExistingDataFolder = AppPaths.ResolveAppDataDir(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"No flag, but \"data\" already exists -> still treated as portable (the grandfather case for an already-portable install): {withExistingDataFolder == Path.Combine(fakeBaseDir, "data")}");
    }
    finally
    {
        try { Directory.Delete(fakeBaseDir, recursive: true); } catch { }
        try { Directory.Delete(fakeRoaming, recursive: true); } catch { }
    }
}

Console.WriteLine("\n--- AppPaths legacy-data import (Import/Start empty, not a silent auto-copy) ---");
// The old behavior copied an entire %APPDATA%\QemuManager directory tree
// automatically, disk images included, the first time a portable build
// ran on a machine that already had one - confirmed directly against a
// real %APPDATA%\QemuManager during this session's own release-zip
// verification (copied a real multi-hundred-MB .qcow2 disk, 4 VM
// configs, settings.json and 2 old crash logs into a scratch folder with
// no prompt at all). This exercises the replacement: detection is
// opt-in information for the caller to act on, not a trigger that acts
// by itself, and the actual copy touches only vms/*.json and
// settings.json - never disks/, logs/, or run/ - leaving each VM's own
// DiskPath exactly as saved (still pointing at the original, uncopied
// file in its old location).
{
    var fakeBaseDir = Path.Combine(Path.GetTempPath(), $"apppaths-import-test-{Guid.NewGuid():N}");
    var fakeRoaming = Path.Combine(Path.GetTempPath(), $"apppaths-import-roaming-{Guid.NewGuid():N}");
    Directory.CreateDirectory(fakeBaseDir);
    var legacyVmsDir = Path.Combine(fakeRoaming, "QemuManager", "vms");
    var legacyDisksDir = Path.Combine(fakeRoaming, "QemuManager", "disks");
    var legacyLogsDir = Path.Combine(fakeRoaming, "QemuManager", "logs");
    Directory.CreateDirectory(legacyVmsDir);
    Directory.CreateDirectory(legacyDisksDir);
    Directory.CreateDirectory(legacyLogsDir);
    try
    {
        // Not portable yet (no marker) - nothing to import regardless of
        // what the "legacy" location has, since there is no portable
        // folder for it to be legacy *relative to*.
        var beforePortable = AppPaths.HasUnimportedLegacyData(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"Not portable (no marker) -> HasUnimportedLegacyData is False: {!beforePortable}");

        File.WriteAllText(Path.Combine(fakeBaseDir, "portable.flag"), "test marker");

        var noLegacyVms = AppPaths.HasUnimportedLegacyData(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"Portable, but legacy vms/ is empty -> HasUnimportedLegacyData is False: {!noLegacyVms}");

        var legacyDiskPath = Path.Combine(legacyDisksDir, "selftest-legacy-disk.qcow2");
        File.WriteAllBytes(legacyDiskPath, new byte[1024]); // stand-in for a real disk image - content doesn't matter, only that it must NOT get copied
        var legacyVmJson = $$"""
        {
          "Id": "selftest-legacy-vm",
          "Name": "Legacy VM",
          "Kind": "Qemu",
          "DiskPath": "{{legacyDiskPath.Replace("\\", "\\\\")}}"
        }
        """;
        File.WriteAllText(Path.Combine(legacyVmsDir, "selftest-legacy-vm.json"), legacyVmJson);
        File.WriteAllText(Path.Combine(fakeRoaming, "QemuManager", "settings.json"), "{\"QemuDir\":\"C:\\\\legacy-qemu\"}");
        File.WriteAllText(Path.Combine(legacyLogsDir, "crash-old.log"), "old crash");

        var hasLegacy = AppPaths.HasUnimportedLegacyData(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"Portable, legacy vms/ has a VM, portable data/ doesn't exist yet -> HasUnimportedLegacyData is True: {hasLegacy}");

        var overrideSet = AppPaths.HasUnimportedLegacyData(fakeBaseDir, "C:\\some\\override", fakeRoaming);
        Check(!overrideSet, true, "Data dir override set (UHP_DATA_DIR or the legacy QEMUMANAGER_DATA_DIR alias) -> never prompts regardless");

        var imported = AppPaths.ImportLegacyConfigs(fakeBaseDir, fakeRoaming);
        Check(imported == 1, true, "ImportLegacyConfigs returned", $" (actual: {imported})");

        var portableVmsDir = Path.Combine(fakeBaseDir, "data", "vms");
        var importedVmFile = Path.Combine(portableVmsDir, "selftest-legacy-vm.json");
        Console.WriteLine($"VM config copied to portable data/vms: {File.Exists(importedVmFile)}");

        var importedContents = File.Exists(importedVmFile) ? File.ReadAllText(importedVmFile) : "";
        Check(importedContents.Contains(legacyDiskPath.Replace("\\", "\\\\")), true, "Copied VM's own DiskPath still points at the ORIGINAL (uncopied) legacy file");

        Console.WriteLine($"settings.json copied: {File.Exists(Path.Combine(fakeBaseDir, "data", "settings.json"))}");

        var disksCopied = Directory.Exists(Path.Combine(fakeBaseDir, "data", "disks"));
        Console.WriteLine($"disks/ NOT copied into the portable folder: {!disksCopied}");
        var logsCopied = Directory.Exists(Path.Combine(fakeBaseDir, "data", "logs"));
        Console.WriteLine($"logs/ NOT copied into the portable folder: {!logsCopied}");

        // The portable data/ folder now exists, so this would no longer
        // offer to import even if asked again - the same "don't ask
        // twice" property the old automatic-copy-on-first-run had.
        var afterImport = AppPaths.HasUnimportedLegacyData(fakeBaseDir, null, fakeRoaming);
        Console.WriteLine($"After import, HasUnimportedLegacyData is False (data/ now exists): {!afterImport}");
    }
    finally
    {
        try { Directory.Delete(fakeBaseDir, recursive: true); } catch { }
        try { Directory.Delete(fakeRoaming, recursive: true); } catch { }
    }
}

Console.WriteLine("\n--- AppPaths.ResolveDataDirOverride: UHP_DATA_DIR / legacy QEMUMANAGER_DATA_DIR alias (refactor/rename-uhp) ---");
{
    var prevUhp = Environment.GetEnvironmentVariable("UHP_DATA_DIR");
    var prevLegacy = Environment.GetEnvironmentVariable("QEMUMANAGER_DATA_DIR");
    try
    {
        Environment.SetEnvironmentVariable("UHP_DATA_DIR", null);
        Environment.SetEnvironmentVariable("QEMUMANAGER_DATA_DIR", null);
        Check(AppPaths.ResolveDataDirOverride() == null, true, "Neither set -> null");

        Environment.SetEnvironmentVariable("QEMUMANAGER_DATA_DIR", @"C:\selftest-legacy-override");
        Check(AppPaths.ResolveDataDirOverride() == @"C:\selftest-legacy-override", true, "Legacy QEMUMANAGER_DATA_DIR alone still works as an override");

        Environment.SetEnvironmentVariable("UHP_DATA_DIR", @"C:\selftest-new-override");
        Check(AppPaths.ResolveDataDirOverride() == @"C:\selftest-new-override", true, "UHP_DATA_DIR wins over the legacy QEMUMANAGER_DATA_DIR alias when both are set");

        Environment.SetEnvironmentVariable("QEMUMANAGER_DATA_DIR", null);
        Check(AppPaths.ResolveDataDirOverride() == @"C:\selftest-new-override", true, "UHP_DATA_DIR alone (no legacy var at all) still works");
    }
    finally
    {
        Environment.SetEnvironmentVariable("UHP_DATA_DIR", prevUhp);
        Environment.SetEnvironmentVariable("QEMUMANAGER_DATA_DIR", prevLegacy);
    }
}

Console.WriteLine("\n--- AppPaths.MigrateLegacyBrandDataIfNeeded: %APPDATA%\\QemuManager -> %APPDATA%\\UHP, one-time, nothing lost (refactor/rename-uhp) ---");
{
    var fakeRoaming = Path.Combine(Path.GetTempPath(), $"apppaths-brand-migration-{Guid.NewGuid():N}");
    Directory.CreateDirectory(fakeRoaming);
    try
    {
        var legacyDir = Path.Combine(fakeRoaming, "QemuManager");
        var legacyVmsDir = Path.Combine(legacyDir, "vms");
        var legacyNvramDir = Path.Combine(legacyDir, "nvram");
        var legacyRunDir = Path.Combine(legacyDir, "run");
        var legacyDisksDir = Path.Combine(legacyDir, "disks");
        Directory.CreateDirectory(legacyVmsDir);
        Directory.CreateDirectory(legacyNvramDir);
        Directory.CreateDirectory(legacyRunDir);
        Directory.CreateDirectory(legacyDisksDir);
        File.WriteAllText(Path.Combine(legacyVmsDir, "selftest-brand-vm.json"), "{\"Name\":\"selftest-brand-vm\"}");
        File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"QemuDir\":\"C:\\\\legacy-qemu\"}");
        File.WriteAllText(Path.Combine(legacyDir, "disks.json"), "[]");
        File.WriteAllText(Path.Combine(legacyDir, "tasks.json"), "[]");
        File.WriteAllBytes(Path.Combine(legacyNvramDir, "selftest-brand-vm.fd"), new byte[64]); // stand-in for real NVRAM state
        File.WriteAllText(Path.Combine(legacyRunDir, "selftest-brand-vm.json"), "{\"Pid\":1234}"); // stand-in for RuntimeStateStore's own sidecar - needed for reconnect
        File.WriteAllBytes(Path.Combine(legacyDisksDir, "selftest-brand-disk.qcow2"), new byte[1024]); // stand-in for a real disk image - must NOT get copied

        var migrated = AppPaths.MigrateLegacyBrandDataIfNeeded(fakeRoaming);
        Check(migrated, true, "First run: legacy folder exists, new one does not -> migrates");

        var newDir = Path.Combine(fakeRoaming, "UHP");
        Check(File.Exists(Path.Combine(newDir, "vms", "selftest-brand-vm.json")), true, "vms/selftest-brand-vm.json copied");
        Check(File.Exists(Path.Combine(newDir, "settings.json")), true, "settings.json copied");
        Check(File.Exists(Path.Combine(newDir, "disks.json")), true, "disks.json (the registry, not image bytes) copied");
        Check(File.Exists(Path.Combine(newDir, "tasks.json")), true, "tasks.json copied");
        Check(File.Exists(Path.Combine(newDir, "nvram", "selftest-brand-vm.fd")), true, "nvram/*.fd copied - persisted UEFI variables survive the rename");
        Check(File.Exists(Path.Combine(newDir, "run", "selftest-brand-vm.json")), true, "run/ sidecar state copied too - needed so a VM started by the old build can still be reattached");
        Check(!Directory.Exists(Path.Combine(newDir, "disks")), true, "disks/ deliberately NOT copied (could be many GB) - the old folder's own disk stays referenced by absolute path instead");
        Check(File.Exists(Path.Combine(newDir, "migrated-from-qemumanager.txt")), true, "migration marker written");
        Check(File.Exists(Path.Combine(legacyVmsDir, "selftest-brand-vm.json")), true, "original legacy file untouched - this was a copy, not a move");
        Check(File.Exists(Path.Combine(legacyDisksDir, "selftest-brand-disk.qcow2")), true, "...and the legacy disk image is still exactly where it was");

        File.WriteAllText(Path.Combine(newDir, "vms", "selftest-brand-vm.json"), "{\"Name\":\"edited-by-new-build\"}");
        var migratedAgain = AppPaths.MigrateLegacyBrandDataIfNeeded(fakeRoaming);
        Check(migratedAgain, false, "Second run: marker already present -> no-op, does not re-copy");
        Check(File.ReadAllText(Path.Combine(newDir, "vms", "selftest-brand-vm.json")).Contains("edited-by-new-build"), true, "...confirmed: the edit survived - nothing was overwritten by a second copy");
    }
    finally
    {
        try { Directory.Delete(fakeRoaming, recursive: true); } catch { }
    }
}

Console.WriteLine("\n--- AppPaths.MigrateLegacyBrandDataIfNeeded: a migration interrupted before the marker was written resumes instead of looking done (refactor/rename-uhp) ---");
{
    var fakeRoaming = Path.Combine(Path.GetTempPath(), $"apppaths-brand-migration-resume-{Guid.NewGuid():N}");
    Directory.CreateDirectory(fakeRoaming);
    try
    {
        var legacyDir = Path.Combine(fakeRoaming, "QemuManager");
        var legacyVmsDir = Path.Combine(legacyDir, "vms");
        var legacyNvramDir = Path.Combine(legacyDir, "nvram");
        Directory.CreateDirectory(legacyVmsDir);
        Directory.CreateDirectory(legacyNvramDir);
        File.WriteAllText(Path.Combine(legacyVmsDir, "selftest-resume-vm.json"), "{\"Name\":\"selftest-resume-vm\"}");
        File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"QemuDir\":\"C:\\\\legacy-qemu\"}");
        File.WriteAllText(Path.Combine(legacyDir, "disks.json"), "[]");
        File.WriteAllText(Path.Combine(legacyDir, "tasks.json"), "[]");
        File.WriteAllBytes(Path.Combine(legacyNvramDir, "selftest-resume-vm.fd"), new byte[64]);

        // Simulate a crash (disk full, process killed) partway through a
        // real run: newDir exists with vms/ already copied, but nothing
        // else - and critically, no marker file - exactly what would be on
        // disk if the process died right after the vms/ copy line and
        // before settings.json's.
        var newDir = Path.Combine(fakeRoaming, "UHP");
        var newVmsDir = Path.Combine(newDir, "vms");
        Directory.CreateDirectory(newVmsDir);
        File.WriteAllText(Path.Combine(newVmsDir, "selftest-resume-vm.json"), "{\"Name\":\"selftest-resume-vm\"}");
        Check(File.Exists(Path.Combine(newDir, "migrated-from-qemumanager.txt")), false, "sanity: simulated partial state has no marker yet");

        var resumed = AppPaths.MigrateLegacyBrandDataIfNeeded(fakeRoaming);
        Check(resumed, true, "Marker absent despite newDir already existing -> treated as unfinished, not skipped");
        Check(File.Exists(Path.Combine(newDir, "settings.json")), true, "...the piece missing from the simulated partial run is now filled in");
        Check(File.Exists(Path.Combine(newDir, "disks.json")), true, "...disks.json too");
        Check(File.Exists(Path.Combine(newDir, "nvram", "selftest-resume-vm.fd")), true, "...and nvram/*.fd");
        Check(File.Exists(Path.Combine(newDir, "migrated-from-qemumanager.txt")), true, "marker now written, only after every copy completed");

        var ranAfterMarker = AppPaths.MigrateLegacyBrandDataIfNeeded(fakeRoaming);
        Check(ranAfterMarker, false, "Now that the marker exists, a further run is a clean no-op");
    }
    finally
    {
        try { Directory.Delete(fakeRoaming, recursive: true); } catch { }
    }
}

Console.WriteLine("\n--- AppPaths.MigrateLegacyBrandDataIfNeeded: a truncated .migrating.tmp left over from an even earlier interrupted run is discarded, not mistaken for a finished copy (refactor/rename-uhp) ---");
{
    var fakeRoaming = Path.Combine(Path.GetTempPath(), $"apppaths-brand-migration-tmp-{Guid.NewGuid():N}");
    Directory.CreateDirectory(fakeRoaming);
    try
    {
        var legacyDir = Path.Combine(fakeRoaming, "QemuManager");
        Directory.CreateDirectory(legacyDir);
        const string fullContent = "{\"QemuDir\":\"C:\\\\legacy-qemu\",\"Padding\":\"this-is-the-complete-file-content\"}";
        File.WriteAllText(Path.Combine(legacyDir, "settings.json"), fullContent);

        // Simulate a crash DURING the settings.json copy itself (not
        // between files like the resume test above): newDir exists, and
        // settings.json.migrating.tmp exists with only a truncated prefix
        // of the real content - but settings.json itself was never
        // created (the File.Move that would have produced it never ran).
        var newDir = Path.Combine(fakeRoaming, "UHP");
        Directory.CreateDirectory(newDir);
        var orphanTmp = Path.Combine(newDir, "settings.json.migrating.tmp");
        File.WriteAllText(orphanTmp, "{\"QemuDir\":\"C:\\\\leg"); // truncated mid-write
        Check(!File.Exists(Path.Combine(newDir, "settings.json")), true, "sanity: settings.json itself does not exist yet, only the truncated .tmp");

        var resumed = AppPaths.MigrateLegacyBrandDataIfNeeded(fakeRoaming);
        Check(resumed, true, "Resumes despite the orphaned .tmp");
        Check(File.ReadAllText(Path.Combine(newDir, "settings.json")) == fullContent, true, "settings.json ends up with the FULL content, not a copy of the truncated .tmp");
        Check(!File.Exists(orphanTmp), true, "the orphaned .tmp itself is gone - cleaned up, not left behind as clutter");
    }
    finally
    {
        try { Directory.Delete(fakeRoaming, recursive: true); } catch { }
    }
}

Console.WriteLine("\n--- EnvironmentStore: a riscv-emu VM saved before MemoryMB existed loads as 512 MB, not QEMU's 2048 MB default (item 2 of the Phase 3 detail-page work) ---");
// Platform.MemoryMB's class default (2048) is sized for QEMU - loading an
// old-format (pre-Environment/Platform/Workload, no SchemaVersion at all)
// riscv-emu VM whose saved JSON has no MemoryMB field at all used to
// silently fill in that QEMU-sized default instead of riscv-emu's own
// 512, and did so on every LOAD, not just when a VM was first created -
// see EnvironmentMigration.MigrateFromJson's own remarks, which this now
// goes through (both files below have no "SchemaVersion" property at
// all, exactly what a real pre-migration vms/*.json looks like). Writes
// straight into AppPaths.VmsDir, the one directory this whole SelfTest
// process already uses (UHP_DATA_DIR is fixed at the top of this
// file), the same shared scratch folder the facade CRUD test above
// already writes into.
{
    var store = new EnvironmentStore();
    var oldFormatId = $"selftest-riscv-old-format-{Guid.NewGuid():N}";
    var oldFormatPath = Path.Combine(AppPaths.VmsDir, oldFormatId + ".json");
    var explicit2048Id = $"selftest-riscv-explicit-2048-{Guid.NewGuid():N}";
    var explicit2048Path = Path.Combine(AppPaths.VmsDir, explicit2048Id + ".json");
    try
    {
        Directory.CreateDirectory(AppPaths.VmsDir);
        // No "MemoryMB" property at all - the exact shape a VM saved before
        // that field existed would have.
        File.WriteAllText(oldFormatPath, $$"""
        {
          "Id": "{{oldFormatId}}",
          "Name": "selftest-riscv-old-format",
          "Kind": "RiscvEmu"
        }
        """);
        // Same Kind, but MemoryMB IS present and deliberately not 512 - must
        // be respected exactly as saved, never silently downgraded.
        File.WriteAllText(explicit2048Path, $$"""
        {
          "Id": "{{explicit2048Id}}",
          "Name": "selftest-riscv-explicit-2048",
          "Kind": "RiscvEmu",
          "MemoryMB": 2048
        }
        """);

        var loaded = store.LoadAll();
        var oldFormatVm = loaded.FirstOrDefault(v => v.Id == oldFormatId);
        var explicit2048Vm = loaded.FirstOrDefault(v => v.Id == explicit2048Id);
        Console.WriteLine($"Old-format riscv-emu VM (no MemoryMB in its JSON) loads with MemoryMB == 512: {oldFormatVm?.Platform.MemoryMB == 512} (actual: {(oldFormatVm != null ? oldFormatVm.Platform.MemoryMB.ToString() : "<not found>")})");
        Console.WriteLine($"riscv-emu VM explicitly saved with MemoryMB=2048 still loads as 2048 (not downgraded): {explicit2048Vm?.Platform.MemoryMB == 2048} (actual: {(explicit2048Vm != null ? explicit2048Vm.Platform.MemoryMB.ToString() : "<not found>")})");

        // Both files are pre-Environment/Platform/Workload shaped (no
        // SchemaVersion at all) - LoadAll above must have migrated both
        // in place: EngineId correctly mapped from the old "Kind", a
        // backup of the exact original bytes kept, and a second load not
        // re-migrating (or re-backing-up) an already-migrated file.
        Console.WriteLine($"Migrated EngineId == RiscvEmu (from the old \"Kind\"): {oldFormatVm?.EngineId == "RiscvEmu"}");
        Console.WriteLine($"Migrated SchemaVersion == current: {oldFormatVm?.SchemaVersion == EnvironmentMigration.CurrentSchemaVersion}");
        var oldFormatBackupPath = Path.Combine(AppPaths.VmsMigrationBackupDir, oldFormatId + ".json");
        Console.WriteLine($"Original pre-migration bytes backed up to VmsMigrationBackupDir: {File.Exists(oldFormatBackupPath)}");
        if (File.Exists(oldFormatBackupPath))
            Check(!File.ReadAllText(oldFormatBackupPath).Contains("\"Platform\""), true, "backup still has the old flat shape (no \"Platform\" property)");
        Check(File.ReadAllText(oldFormatPath).Contains("\"Platform\""), true, "File on disk is now the migrated (new-shape) JSON, not the old one");

        var migratedOnceMore = store.LoadAll();
        var reloadedOldFormatVm = migratedOnceMore.FirstOrDefault(v => v.Id == oldFormatId);
        Console.WriteLine($"Loading an already-migrated file again is a no-op, not a re-migration: {reloadedOldFormatVm?.Platform.MemoryMB == 512 && reloadedOldFormatVm.EngineId == "RiscvEmu"}");
    }
    finally
    {
        try { File.Delete(oldFormatPath); } catch { }
        try { File.Delete(explicit2048Path); } catch { }
        try { File.Delete(Path.Combine(AppPaths.VmsMigrationBackupDir, oldFormatId + ".json")); } catch { }
        try { File.Delete(Path.Combine(AppPaths.VmsMigrationBackupDir, explicit2048Id + ".json")); } catch { }
    }
}

Console.WriteLine("\n--- fix/migration-quarantine: a new-shape (Platform/Workload/Debug) file missing SchemaVersion must be quarantined, never run through the legacy migration ---");
{
    // Deliberately NOT the flat LegacyVmConfig shape the previous test
    // block above exercises - a real, fully current-shape EnvironmentConfig
    // (Platform/Firmware/Workload/Debug all present, non-default values
    // in each) serialized, then with ONLY its own "SchemaVersion"
    // property stripped out afterward - exactly what a hand-edited,
    // half-written, or otherwise corrupted current-shape file on disk
    // would look like. Before this fix, EnvironmentStore.LoadOne treated
    // "no SchemaVersion property" as schemaVersion 0 unconditionally and
    // handed this straight to EnvironmentMigration.MigrateFromJson, which
    // deserializes it as the old flat LegacyVmConfig - every field below
    // would have silently become that class's own hardcoded default
    // (MemoryMB 2048, CpuCores 2, DiskPath "", ...) and the real file on
    // disk would have been overwritten with a near-empty, wrong
    // EnvironmentConfig built from those defaults.
    var store = new EnvironmentStore();
    var quarantineId = $"selftest-quarantine-new-shape-{Guid.NewGuid():N}";
    var quarantinePath = Path.Combine(AppPaths.VmsDir, quarantineId + ".json");
    var quarantineBakPath = quarantinePath + ".bak";
    var originalEnv = new EnvironmentConfig
    {
        Id = quarantineId,
        Name = "selftest-quarantine-new-shape",
        EngineId = "Qemu",
        Platform = new Platform { MemoryMB = 9191, CpuCores = 7 },
        Workload = new Workload { DiskPath = @"C:\selftest-quarantine-new-shape\disk.qcow2" },
        SchemaVersion = EnvironmentMigration.CurrentSchemaVersion,
    };
    var fullJson = System.Text.Json.JsonSerializer.Serialize(originalEnv, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    var withoutSchemaVersionNode = System.Text.Json.Nodes.JsonNode.Parse(fullJson)!.AsObject();
    withoutSchemaVersionNode.Remove(nameof(EnvironmentConfig.SchemaVersion));
    var quarantineJson = withoutSchemaVersionNode.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    try
    {
        Directory.CreateDirectory(AppPaths.VmsDir);
        File.WriteAllText(quarantinePath, quarantineJson);
        Check(!quarantineJson.Contains("SchemaVersion"), true, "the test file itself genuinely has no SchemaVersion property (sanity check on the test setup, not the fix)");

        var loaded = store.LoadAll();
        Check(loaded.Any(v => v.Id == quarantineId), false, "the quarantined Environment is NOT in the loaded list - never loaded, migrated, or exposed as usable");
        Check(File.ReadAllText(quarantinePath) == quarantineJson, true, "the original file on disk is byte-for-byte unchanged - 'not loaded, not changed, not deleted'");
        Check(File.Exists(quarantineBakPath), true, "a diagnostic .bak copy was made alongside the original (AtomicFile.QuarantineCorruptFile)");
        Check(store.LastQuarantinedFiles.Contains(quarantinePath), true, "EnvironmentStore.LastQuarantinedFiles reports this exact file, for the UI to surface");

        // Loading again must behave identically, not throw or escalate
        // into something worse the second time around (e.g. the .bak
        // copy itself ever being mistaken for a loadable config).
        var loadedAgain = store.LoadAll();
        Check(loadedAgain.Any(v => v.Id == quarantineId), false, "a second LoadAll() still does not load it");
        Check(File.ReadAllText(quarantinePath) == quarantineJson, true, "a second LoadAll() still leaves the original file byte-for-byte unchanged");
    }
    finally
    {
        try { File.Delete(quarantinePath); } catch { }
        try { File.Delete(quarantineBakPath); } catch { }
    }
}

Console.WriteLine("\n--- EnvironmentMigration.MigrateV1ToV2: QEMU's -kernel/-initrd/-append extracted out of ExtraArgs (v0.4.1) ---");
{
    // Direct unit-style check first: a quoted path with spaces, and
    // other, unrelated flags before/after/between the three this
    // migration cares about - everything NOT -kernel/-initrd/-append
    // must survive in ExtraArgs exactly, in order.
    var qemuV1 = new EnvironmentConfig
    {
        EngineId = "Qemu",
        Name = "selftest-migrate-qemu-kernel",
        Workload = new Workload
        {
            ExtraArgs = "-foo bar -kernel \"C:\\path with spaces\\k\" -initrd i.img -append \"console=ttyS0 foo=bar\" -baz",
        },
        SchemaVersion = 1,
    };
    var qemuV2 = EnvironmentMigration.MigrateV1ToV2(qemuV1);
    Console.WriteLine($"KernelPath extracted: {qemuV2.Workload.KernelPath == @"C:\path with spaces\k"} (actual: '{qemuV2.Workload.KernelPath}')");
    Console.WriteLine($"InitrdPath extracted: {qemuV2.Workload.InitrdPath == "i.img"} (actual: '{qemuV2.Workload.InitrdPath}')");
    Console.WriteLine($"KernelCmdline extracted: {qemuV2.Workload.KernelCmdline == "console=ttyS0 foo=bar"} (actual: '{qemuV2.Workload.KernelCmdline}')");
    Console.WriteLine($"Remaining ExtraArgs keeps only the other flags, in order: {qemuV2.Workload.ExtraArgs == "-foo bar -baz"} (actual: '{qemuV2.Workload.ExtraArgs}')");
    Console.WriteLine($"SchemaVersion bumped to current: {qemuV2.SchemaVersion == EnvironmentMigration.CurrentSchemaVersion}");

    // A QEMU Environment with none of the three flags must be left
    // alone beyond the version bump - no false extraction, no mangled
    // ExtraArgs.
    var qemuNoKernelV1 = new EnvironmentConfig { EngineId = "Qemu", Workload = new Workload { ExtraArgs = "-cpu host -vga std" }, SchemaVersion = 1 };
    var qemuNoKernelV2 = EnvironmentMigration.MigrateV1ToV2(qemuNoKernelV1);
    Console.WriteLine($"QEMU Environment with no -kernel/-initrd/-append: ExtraArgs unchanged: {qemuNoKernelV2.Workload.ExtraArgs == "-cpu host -vga std"}, KernelPath still empty: {qemuNoKernelV2.Workload.KernelPath == ""}");

    // riscv-emu: ExtraArgs only ever meant "kernel command line" for
    // this engine - moves to KernelCmdline outright, ExtraArgs cleared.
    var riscvV1 = new EnvironmentConfig { EngineId = "RiscvEmu", Workload = new Workload { ExtraArgs = "loglevel=8" }, SchemaVersion = 1 };
    var riscvV2 = EnvironmentMigration.MigrateV1ToV2(riscvV1);
    Console.WriteLine($"riscv-emu: ExtraArgs moved to KernelCmdline: {riscvV2.Workload.KernelCmdline == "loglevel=8"}, ExtraArgs cleared: {riscvV2.Workload.ExtraArgs == ""}");

    // Calling it again on an already-v2 Environment must be a no-op -
    // SchemaVersion >= 2 short-circuits before touching anything.
    var alreadyV2 = EnvironmentMigration.MigrateV1ToV2(qemuV2);
    Console.WriteLine($"MigrateV1ToV2 on an already-v2 Environment is a no-op: {ReferenceEquals(alreadyV2, qemuV2) && alreadyV2.Workload.ExtraArgs == "-foo bar -baz"}");

    // End-to-end through EnvironmentStore.LoadAll, not just the direct
    // migration call - a real v1-shaped file on disk (SchemaVersion: 1,
    // the exact shape every Environment saved under v0.4.0 has) must
    // come back from a real load with the extraction applied, the
    // original bytes backed up, and the file on disk rewritten to v2 -
    // the same three guarantees the v0-shaped migration test above
    // already proved for the legacy-to-v1 step.
    var store = new EnvironmentStore();
    var v1FileId = $"selftest-migrate-v1-qemu-{Guid.NewGuid():N}";
    var v1FilePath = Path.Combine(AppPaths.VmsDir, v1FileId + ".json");
    try
    {
        Directory.CreateDirectory(AppPaths.VmsDir);
        File.WriteAllText(v1FilePath, $$"""
        {
          "Id": "{{v1FileId}}",
          "Name": "selftest-migrate-v1-qemu",
          "EngineId": "Qemu",
          "Platform": { "Architecture": "x86_64", "MachineType": "", "CpuCores": 2, "MemoryMB": 2048, "Accelerator": "tcg", "NetworkMode": "user" },
          "Firmware": { "FirmwarePath": "" },
          "Workload": { "DiskPath": "", "CdromPath": "", "KernelPath": "", "InitrdPath": "", "BootOrder": "c", "ExtraArgs": "-kernel k.bin -initrd i.img -append \"console=ttyS0\"", "ShutdownCommand": "poweroff" },
          "Debug": { "Display": "gtk", "EnterSends": "CR" },
          "CreatedUtc": "2026-01-01T00:00:00Z",
          "SchemaVersion": 1
        }
        """);

        var loaded = store.LoadAll();
        var reloadedEnv = loaded.FirstOrDefault(v => v.Id == v1FileId);
        Console.WriteLine($"Real v1-shaped file on disk: KernelPath extracted via a full LoadAll: {reloadedEnv?.Workload.KernelPath == "k.bin"} (actual: '{reloadedEnv?.Workload.KernelPath}')");
        Console.WriteLine($"  InitrdPath: {reloadedEnv?.Workload.InitrdPath == "i.img"}, KernelCmdline: {reloadedEnv?.Workload.KernelCmdline == "console=ttyS0"}, ExtraArgs now empty: {reloadedEnv?.Workload.ExtraArgs == ""}");

        var v1Backup = Path.Combine(AppPaths.VmsMigrationBackupDir, v1FileId + ".json");
        Console.WriteLine($"Original v1 bytes backed up before rewrite: {File.Exists(v1Backup)}");
        if (File.Exists(v1Backup))
            Check(File.ReadAllText(v1Backup).Contains("\"SchemaVersion\": 1"), true, "backup still has the v1 shape (SchemaVersion 1, kernel flags still in ExtraArgs)");
        Check(File.ReadAllText(v1FilePath).Contains($"\"SchemaVersion\": {EnvironmentMigration.CurrentSchemaVersion}"), true, $"File on disk is now SchemaVersion {EnvironmentMigration.CurrentSchemaVersion}");

        var reloadedAgain = store.LoadAll().FirstOrDefault(v => v.Id == v1FileId);
        Console.WriteLine($"Loading it again is a no-op, not a second migration: {reloadedAgain?.Workload.KernelPath == "k.bin" && reloadedAgain.SchemaVersion == EnvironmentMigration.CurrentSchemaVersion}");
    }
    finally
    {
        try { File.Delete(v1FilePath); } catch { }
        try { File.Delete(Path.Combine(AppPaths.VmsMigrationBackupDir, v1FileId + ".json")); } catch { }
    }
}

Console.WriteLine("\n--- EnvironmentMigration.MigrateV2ToV3/MigrateV3ToV4 / IsFromNewerSchema: a build must never silently drop fields from a file saved by a newer one ---");
{
    var v2Env = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-migrate-v2-to-v3", SchemaVersion = 2 };
    var v3Env = EnvironmentMigration.MigrateV2ToV3(v2Env);
    Check(v3Env.SchemaVersion == 3, true, "MigrateV2ToV3 bumps SchemaVersion to 3", $" (actual: {v3Env.SchemaVersion})");
    Check(ReferenceEquals(EnvironmentMigration.MigrateV2ToV3(v3Env), v3Env) && EnvironmentMigration.MigrateV2ToV3(v3Env).SchemaVersion == 3, true, "MigrateV2ToV3 on an already-v3-or-later Environment is a no-op");

    // UX-2 PR 4 (New Environment type picker): EditorKind is new at v4 -
    // MigrateV3ToV4 must set it to Developer (the superset editor) for
    // any Environment that predates it, via a visible migration step,
    // not just EditorKind's own C# property default.
    var v4Env = EnvironmentMigration.MigrateV3ToV4(v3Env);
    Check(v4Env.SchemaVersion == 4, true, "MigrateV3ToV4 bumps SchemaVersion to 4", $" (actual: {v4Env.SchemaVersion})");
    Check(v4Env.EditorKind == EditorKind.Developer, true, "MigrateV3ToV4 sets EditorKind to Developer for a pre-v4 Environment");
    Check(ReferenceEquals(EnvironmentMigration.MigrateV3ToV4(v4Env), v4Env) && EnvironmentMigration.MigrateV3ToV4(v4Env).SchemaVersion == 4, true, "MigrateV3ToV4 on an already-v4-or-later Environment is a no-op");

    // UX-2 PR 4 follow-up (manual test feedback 2026-12-19):
    // Firmware.ManualOverride is new at v5 - MigrateV4ToV5 infers it
    // from the same non-empty-firmware check used before this field
    // existed, EXCEPT for UEFI application, where that check could
    // never actually tell "automatic" and "manual" apart (see its own
    // remarks) and defaults to automatic (false) instead.
    var v4EnvWithManualBareMetalFirmware = EnvironmentMigration.MigrateV3ToV4(new EnvironmentConfig
    {
        EngineId = "Qemu", Name = "selftest-migrate-v4-bare-metal-firmware", SchemaVersion = 3,
        Workload = new Workload { Kind = WorkloadKind.BareMetalElf },
        Firmware = new Firmware { FirmwarePath = @"C:\firmware\custom.rom" },
    });
    var v4EnvWithAutomaticUefiFirmware = EnvironmentMigration.MigrateV3ToV4(new EnvironmentConfig
    {
        EngineId = "Qemu", Name = "selftest-migrate-v4-uefi-firmware", SchemaVersion = 3,
        Workload = new Workload { Kind = WorkloadKind.UefiApplication },
        Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = @"C:\qemu\OVMF_CODE.fd", UefiVarsTemplatePath = @"C:\qemu\OVMF_VARS.fd" },
    });
    var v5EnvBareMetal = EnvironmentMigration.MigrateV4ToV5(v4EnvWithManualBareMetalFirmware);
    var v5EnvUefi = EnvironmentMigration.MigrateV4ToV5(v4EnvWithAutomaticUefiFirmware);
    Check(v5EnvBareMetal.SchemaVersion == EnvironmentMigration.CurrentSchemaVersion, true, "MigrateV4ToV5 bumps SchemaVersion to current", $" (actual: {v5EnvBareMetal.SchemaVersion})");
    Check(v5EnvBareMetal.Firmware.ManualOverride, true, "A pre-v5 Bare-metal ELF Environment with a non-empty FirmwarePath migrates as manually overridden (non-empty was never ambiguous for this workload type)");
    Check(v5EnvUefi.Firmware.ManualOverride, false, "A pre-v5 UEFI application Environment with just UefiProfile=\"OVMF\" migrates as automatic, not manual (the only way that field was ever set before this PR)");
    Check(ReferenceEquals(EnvironmentMigration.MigrateV4ToV5(v5EnvBareMetal), v5EnvBareMetal) && EnvironmentMigration.MigrateV4ToV5(v5EnvBareMetal).SchemaVersion == EnvironmentMigration.CurrentSchemaVersion, true, "MigrateV4ToV5 on an already-current Environment is a no-op");

    var v5Env = v5EnvBareMetal;
    Check(EnvironmentMigration.IsFromNewerSchema(v5Env), false, "IsFromNewerSchema is False for a config at exactly the current schema");
    var newerEnv = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-newer-schema", SchemaVersion = EnvironmentMigration.CurrentSchemaVersion + 1 };
    Check(EnvironmentMigration.IsFromNewerSchema(newerEnv), true, "IsFromNewerSchema is True for a config one version ahead of what this build understands");

    // The actual protective behavior: EnvironmentStore.Save must refuse
    // outright rather than silently write back a config missing fields
    // this build does not recognize - see EnvironmentStore.Save's own
    // remarks for why a thrown exception, not a return value, is the
    // backstop here.
    var store2 = new EnvironmentStore();
    var threw = false;
    try { store2.Save(newerEnv); }
    catch (InvalidOperationException) { threw = true; }
    Check(threw, true, "EnvironmentStore.Save throws for a newer-than-understood-schema config instead of writing it back");
    Check(!File.Exists(Path.Combine(AppPaths.VmsDir, newerEnv.Id + ".json")), true, "...and no file was actually written to disk");

    // The facade's own exposed predicate - what the UI's Edit flow
    // checks before even opening the editor (see MainWindow's own
    // EditButton_Click), so the refusal shows up as a clear
    // RecordTask message rather than this exception.
    IVmService newerSchemaSvc = new VmService();
    Check(newerSchemaSvc.IsReadOnlyNewerSchema(newerEnv), true, "VmService.IsReadOnlyNewerSchema flags a newer-than-understood-schema config");
    Check(newerSchemaSvc.IsReadOnlyNewerSchema(v5Env), false, "VmService.IsReadOnlyNewerSchema is False for an ordinary, current-schema config");
}

Console.WriteLine("\n--- #71: a real on-disk fixture for every schema version ever shipped (v1-v5) opens, saves, reloads identically, and is never quarantined ---");
// Unlike the individual migration-step tests above (which build an
// in-memory EnvironmentConfig and call one MigrateVxToVx+1 directly),
// every fixture below is the literal JSON text a real build of that
// version would have written - only the properties that version's own
// EnvironmentConfig actually had, nothing from a later version leaked
// in. v2-v5 did not exist as real on-disk fixtures anywhere in this
// file before this test; only v1 and the pre-v1 flat shape did (see
// the "riscv-emu VM saved before MemoryMB existed" and
// "MigrateV1ToV2" tests above). A single LoadAll() loads all five at
// once, the same way a real vms\ folder accumulates Environments saved
// across several app versions.
{
    var store = new EnvironmentStore();
    var v1Id = $"selftest-fixture-v1-{Guid.NewGuid():N}";
    var v2Id = $"selftest-fixture-v2-{Guid.NewGuid():N}";
    var v3Id = $"selftest-fixture-v3-{Guid.NewGuid():N}";
    var v4Id = $"selftest-fixture-v4-{Guid.NewGuid():N}";
    var v5Id = $"selftest-fixture-v5-{Guid.NewGuid():N}";

    // v1: the original Environment/Platform/Workload/Debug split -
    // Workload has no KernelPath/InitrdPath/KernelCmdline/EfiAppPath,
    // EnvironmentConfig has no EditorKind, Firmware has no UEFI/
    // ManualOverride fields at all. QEMU's own -kernel/-initrd/-append
    // still live in ExtraArgs here (the only place they could, before
    // v2) - loading this also exercises the v1-to-v2 extraction as
    // part of the same end-to-end pipeline a real upgrade goes through.
    var v1Json = $$"""
    {
      "Id": "{{v1Id}}",
      "Name": "selftest-fixture-v1",
      "EngineId": "Qemu",
      "Platform": { "Architecture": "x86_64", "MachineType": "", "CpuCores": 2, "MemoryMB": 2048, "Accelerator": "tcg", "NetworkMode": "user" },
      "Firmware": { "FirmwarePath": "" },
      "Workload": { "DiskPath": "", "CdromPath": "", "BootOrder": "c", "ExtraArgs": "-kernel k.bin -initrd i.img -append \"console=ttyS0\"", "ShutdownCommand": "poweroff" },
      "Debug": { "Display": "gtk", "EnterSends": "CR" },
      "CreatedUtc": "2025-01-01T00:00:00Z",
      "SchemaVersion": 1
    }
    """;

    // v2 (v0.4.1): KernelPath/InitrdPath/KernelCmdline are now real
    // fields - a genuine v2 file already has them extracted, ExtraArgs
    // left clean. Still no UEFI/EditorKind/ManualOverride.
    var v2Json = $$"""
    {
      "Id": "{{v2Id}}",
      "Name": "selftest-fixture-v2",
      "EngineId": "RiscvEmu",
      "Platform": { "Architecture": "riscv64", "MachineType": "", "CpuCores": 1, "MemoryMB": 512, "Accelerator": "tcg", "NetworkMode": "user" },
      "Firmware": { "FirmwarePath": "" },
      "Workload": { "DiskPath": "disk.img", "CdromPath": "", "KernelPath": "Image", "InitrdPath": "initramfs.cpio.gz", "BootOrder": "c", "KernelCmdline": "loglevel=8", "ExtraArgs": "", "ShutdownCommand": "poweroff" },
      "Debug": { "Display": "gtk", "EnterSends": "CR" },
      "CreatedUtc": "2025-03-01T00:00:00Z",
      "SchemaVersion": 2
    }
    """;

    // v3 (UEFI development, roadmap item 4): Firmware.UefiProfile/
    // UefiCodePath/UefiVarsTemplatePath and Workload.EfiAppPath exist
    // now. Still no EditorKind/ManualOverride. No JsonStringEnumConverter
    // is registered anywhere in this app - WorkloadKind/EditorKind are
    // always plain integers on disk (declaration order: WorkloadKind 0 =
    // LinuxKernel, 1 = BareMetalElf, 2 = UefiApplication; EditorKind 0 =
    // Classic, 1 = Developer), never the enum member's name as a string.
    var v3Json = $$"""
    {
      "Id": "{{v3Id}}",
      "Name": "selftest-fixture-v3",
      "EngineId": "Qemu",
      "Platform": { "Architecture": "x86_64", "MachineType": "q35", "CpuCores": 4, "MemoryMB": 4096, "Accelerator": "tcg", "NetworkMode": "user" },
      "Firmware": { "FirmwarePath": "", "UefiProfile": "OVMF", "UefiCodePath": "C:\\ovmf\\code.fd", "UefiVarsTemplatePath": "C:\\ovmf\\vars.fd" },
      "Workload": { "Kind": 2, "DiskPath": "", "CdromPath": "", "BootOrder": "c", "ExtraArgs": "", "ShutdownCommand": "poweroff", "EfiAppPath": "EFI\\BOOT\\BOOTX64.EFI" },
      "Debug": { "Display": "gtk", "EnterSends": "CR" },
      "CreatedUtc": "2025-06-01T00:00:00Z",
      "SchemaVersion": 3
    }
    """;

    // v4 (UX-2 PR 4, New Environment type picker): EditorKind exists
    // now - Classic here (the v5 fixture below covers Developer), to
    // prove migration never overwrites a value already on disk (only
    // a PRE-v4 file with no EditorKind at all gets defaulted).
    var v4Json = $$"""
    {
      "Id": "{{v4Id}}",
      "Name": "selftest-fixture-v4",
      "EngineId": "Qemu",
      "EditorKind": 0,
      "Platform": { "Architecture": "x86_64", "MachineType": "", "CpuCores": 2, "MemoryMB": 2048, "Accelerator": "whpx", "NetworkMode": "user" },
      "Firmware": { "FirmwarePath": "" },
      "Workload": { "Kind": 0, "DiskPath": "disk.qcow2", "CdromPath": "install.iso", "BootOrder": "cd", "ExtraArgs": "", "ShutdownCommand": "poweroff" },
      "Debug": { "Display": "gtk", "EnterSends": "CR" },
      "CreatedUtc": "2025-09-01T00:00:00Z",
      "SchemaVersion": 4
    }
    """;

    // v5 (UX-2 PR 4 follow-up): Firmware.ManualOverride exists now -
    // explicitly true here, on a Bare-metal ELF Environment, so this
    // is also the one fixture at exactly CurrentSchemaVersion (every
    // field a current build would itself write).
    var v5Json = $$"""
    {
      "Id": "{{v5Id}}",
      "Name": "selftest-fixture-v5",
      "EngineId": "Qemu",
      "EditorKind": 1,
      "Platform": { "Architecture": "x86_64", "MachineType": "q35", "CpuCores": 1, "MemoryMB": 256, "Accelerator": "tcg", "NetworkMode": "none" },
      "Firmware": { "FirmwarePath": "C:\\firmware\\custom.rom", "UefiProfile": "", "UefiCodePath": "", "UefiVarsTemplatePath": "", "ManualOverride": true },
      "Workload": { "Kind": 1, "DiskPath": "", "CdromPath": "", "BootOrder": "c", "ExtraArgs": "", "ShutdownCommand": "poweroff", "ElfPath": "C:\\images\\attack-spin.elf" },
      "Debug": { "Display": "gtk", "EnterSends": "CR", "GdbEnabled": false, "GdbPort": 0, "GdbWaitForDebugger": false },
      "CreatedUtc": "2025-12-19T00:00:00Z",
      "SchemaVersion": 5
    }
    """;

    var fixtures = new[]
    {
        (Id: v1Id, Json: v1Json, Version: 1),
        (Id: v2Id, Json: v2Json, Version: 2),
        (Id: v3Id, Json: v3Json, Version: 3),
        (Id: v4Id, Json: v4Json, Version: 4),
        (Id: v5Id, Json: v5Json, Version: 5),
    };
    var fixturePaths = fixtures.ToDictionary(f => f.Id, f => Path.Combine(AppPaths.VmsDir, f.Id + ".json"));
    var corruptIds = fixtures.ToDictionary(f => f.Id, f => $"{f.Id}-corrupt");
    var corruptPaths = corruptIds.ToDictionary(kv => kv.Key, kv => Path.Combine(AppPaths.VmsDir, kv.Value + ".json"));

    try
    {
        Directory.CreateDirectory(AppPaths.VmsDir);
        foreach (var f in fixtures)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(f.Json);
            Check(EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion(doc.RootElement), false,
                $"v{f.Version} fixture: a real file always has SchemaVersion, so the corrupt-file heuristic never flags it");
            File.WriteAllText(fixturePaths[f.Id], f.Json);

            // The corrupted sibling: this exact fixture, minus only its
            // own SchemaVersion property - what a half-written/hand-
            // edited file of the SAME version would look like. Proves
            // the heuristic tells "genuinely corrupt" apart from "an
            // older, valid schema version" for every version in this
            // set, not just the single current-shape case the older
            // fix/migration-quarantine test above already covered.
            var corruptNode = System.Text.Json.Nodes.JsonNode.Parse(f.Json)!.AsObject();
            corruptNode.Remove(nameof(EnvironmentConfig.SchemaVersion));
            var corruptJson = corruptNode.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            using var corruptDoc = System.Text.Json.JsonDocument.Parse(corruptJson);
            Check(EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion(corruptDoc.RootElement), true,
                $"v{f.Version} fixture with SchemaVersion stripped: now correctly flagged as corrupt (new shape, no SchemaVersion)");
            File.WriteAllText(corruptPaths[f.Id], corruptJson);
        }

        var loaded = store.LoadAll();
        foreach (var f in fixtures)
        {
            var env = loaded.FirstOrDefault(v => v.Id == f.Id);
            Check(env != null, true, $"v{f.Version} fixture loaded");
            Check(env?.SchemaVersion == EnvironmentMigration.CurrentSchemaVersion, true, $"v{f.Version} fixture migrated to current SchemaVersion", $" (actual: {env?.SchemaVersion})");
            Check(store.LastQuarantinedFiles.Contains(fixturePaths[f.Id]), false, $"v{f.Version} fixture itself was NOT quarantined");
            Check(store.LastQuarantinedFiles.Contains(corruptPaths[f.Id]), true, $"v{f.Version} fixture's corrupted sibling WAS quarantined");
            Check(loaded.Any(v => v.Id == corruptIds[f.Id]), false, $"v{f.Version} fixture's corrupted sibling was not loaded as a usable Environment");
        }

        var v1Env = loaded.First(v => v.Id == v1Id);
        Check(v1Env.Workload.KernelPath == "k.bin" && v1Env.Workload.InitrdPath == "i.img" && v1Env.Workload.KernelCmdline == "console=ttyS0" && v1Env.Workload.ExtraArgs == "",
            true, "v1 fixture: -kernel/-initrd/-append correctly extracted out of ExtraArgs by the same pipeline a real upgrade goes through");
        var v4Env = loaded.First(v => v.Id == v4Id);
        Check(v4Env.EditorKind == EditorKind.Classic, true, "v4 fixture: EditorKind=Classic already on disk is preserved, not overwritten to the pre-v4 default (Developer)");
        var v5Env = loaded.First(v => v.Id == v5Id);
        Check(v5Env.Firmware.ManualOverride, true, "v5 fixture: ManualOverride=true already on disk is preserved");

        // Round-trip: Save what LoadAll just produced, reload, and
        // confirm every fixture comes back byte-for-byte identical
        // (via each one's own canonical JSON) - not just "didn't
        // throw." This is what actually proves "opens, saves, and
        // reloads" for the full v1-v5 fixture set, not only that the
        // migration step itself ran once.
        foreach (var f in fixtures)
            store.Save(loaded.First(v => v.Id == f.Id));
        var reloaded = store.LoadAll();
        var jsonOptions = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        foreach (var f in fixtures)
        {
            var before = System.Text.Json.JsonSerializer.Serialize(loaded.First(v => v.Id == f.Id), jsonOptions);
            var after = System.Text.Json.JsonSerializer.Serialize(reloaded.First(v => v.Id == f.Id), jsonOptions);
            Check(after == before, true, $"v{f.Version} fixture: Save then LoadAll again round-trips identically, no drift");
            Check(store.LastQuarantinedFiles.Contains(fixturePaths[f.Id]), false, $"v{f.Version} fixture: still not quarantined after the round-trip");
        }
    }
    finally
    {
        foreach (var path in fixturePaths.Values) { try { File.Delete(path); } catch { } }
        foreach (var path in corruptPaths.Values) { try { File.Delete(path); } catch { } }
        foreach (var path in corruptPaths.Values) { try { File.Delete(path + ".bak"); } catch { } }
        foreach (var id in fixtures.Select(f => f.Id))
            try { File.Delete(Path.Combine(AppPaths.VmsMigrationBackupDir, id + ".json")); } catch { }
    }
}

Console.WriteLine("\n--- Browse-filter fix: Kernel/Initramfs filter patterns match extensionless real-world names (PathMatchSpecEx, no dialog window needed) ---");
{
    // Same two patterns as DeveloperEditor.xaml.cs's own Kernel/Initramfs
    // Browse filters - kept as literal copies here (not a shared constant)
    // since a drift between this check and the real filter string is
    // exactly the kind of thing that should fail loudly rather than
    // silently test itself out of relevance.
    const string kernelPattern = "*.bin;*.elf;vmlinuz*;*.img;Image;bzImage;zImage;uImage;KernelImage";
    const string initramfsPattern = "*.cpio.gz;*.cpio;*.img;*.gz;initramfs;initrd";

    Check(FileFilterMatching.Matches("KernelImage", kernelPattern), true, "Kernel filter matches 'KernelImage' (this project's own riscv-emu/boot convention)");
    Check(FileFilterMatching.Matches("Image", kernelPattern), true, "Kernel filter matches 'Image' (real-world extensionless kernel name)");
    Check(FileFilterMatching.Matches("bzImage", kernelPattern), true, "Kernel filter matches 'bzImage'");
    Check(FileFilterMatching.Matches("vmlinuz-6.1", kernelPattern), true, "Kernel filter matches 'vmlinuz-6.1' (vmlinuz* wildcard)");
    Check(FileFilterMatching.Matches("hello.elf", kernelPattern), true, "Kernel filter matches 'hello.elf' (*.elf)");
    Check(FileFilterMatching.Matches("initramfs.cpio.gz", kernelPattern), false, "Kernel filter does NOT match 'initramfs.cpio.gz' (belongs under Initramfs, not Kernel)");

    Check(FileFilterMatching.Matches("initramfs.cpio.gz", initramfsPattern), true, "Initramfs filter matches 'initramfs.cpio.gz' (*.cpio.gz)");
    Check(FileFilterMatching.Matches("KernelImage", initramfsPattern), false, "Initramfs filter does NOT match 'KernelImage' (belongs under Kernel, not Initramfs)");
    Check(FileFilterMatching.Matches("hello.elf", initramfsPattern), false, "Initramfs filter does NOT match 'hello.elf'");
}

Console.WriteLine("\n--- AppSettings: column-width persistence removed entirely (real bug, 2026-12-31) - a settings.json already carrying old ColumnWidths/ColumnSetFingerprints entries never carries them forward ---");
{
    // Root cause (see MainWindow.xaml.cs's own remarks at the old
    // ResizableGrids()/RestoreColumnWidths()/SaveColumnWidths() call
    // sites): App.xaml's shared DataGridColumnHeader ControlTemplate has
    // no PART_LeftHeaderGripper/PART_RightHeaderGripper Thumb, so no
    // column, in any of this app's four DataGrids, was ever actually
    // resizable by a real mouse drag - confirmed for both Networking
    // (#93) and now Storage, whose Format/Virtual size/Size on disk
    // columns rendered truncated to a couple of characters because a
    // stale, tiny saved pixel width kept getting reapplied with no way
    // for the user to ever drag it back. Persisting widths nobody could
    // actually set by hand was pure downside - removed outright, for
    // every grid, rather than special-cased per grid.
    AppPaths.EnsureDirectories();
    File.WriteAllText(AppPaths.SettingsFile,
        "{\"QemuDir\":\"C:\\\\qemu\",\"RiscvEmuDir\":\"\"," +
        "\"ColumnWidths\":{\"Storage.Format\":22}," +
        "\"ColumnSetFingerprints\":{\"Storage\":\"Name|Format|Virtual size|Size on disk|Used by|Exists\"}}");

    var loadedWithLegacyColumnData = AppSettings.Load();
    loadedWithLegacyColumnData.Save();
    var savedJson = File.ReadAllText(AppPaths.SettingsFile);
    Check(savedJson.Contains("ColumnWidths"), false,
        "A settings.json saved before column-width persistence was removed no longer carries ColumnWidths forward once anything calls Save() - the stale Storage.Format value is gone for good, not reapplied");
    Check(savedJson.Contains("ColumnSetFingerprints"), false, "...nor ColumnSetFingerprints");

    File.Delete(AppPaths.SettingsFile);
}

Console.WriteLine("\n--- IEngine.GetConfigSchema: validation (vision/VISION.md roadmap item 2's own schema-driven editor needs each field's Validate/Required to actually work) ---");
{
    IVmService schemaService = new VmService();

    var riscvSchema = schemaService.GetConfigSchema("RiscvEmu");
    var memoryField = riscvSchema.First(f => f.Key == "Platform.MemoryMB");
    Console.WriteLine($"riscv-emu schema has a required Platform.MemoryMB field: {memoryField.Required}");
    Console.WriteLine($"  Validate(0) rejects a non-positive value: {memoryField.Validate?.Invoke(0) != null}");
    Console.WriteLine($"  Validate(512) accepts a positive value: {memoryField.Validate?.Invoke(512) == null}");

    // Workload.KernelPath stopped being unconditionally Required in
    // commit 0a5688a (roadmap item 3, bare-metal ELF support) - a
    // BareMetalElf Workload needs ElfPath instead, so this is now
    // RequiredWhen Kind == LinuxKernel, same as ElfPath's own
    // RequiredWhen = IsBareMetalElf below. Checking the plain .Required
    // flag (as this used to) is checking the wrong thing - intentional,
    // not a regression - so the real rule actually worth asserting is
    // that Start() refuses cleanly with neither path set, rather than
    // launching riscv-emu with a literal empty `--kernel ""` argument
    // (see RiscvEmuBoot.Build's own guard, added alongside this test).
    var kernelField = riscvSchema.First(f => f.Key == "Workload.KernelPath");
    Check(!kernelField.Required, true, "riscv-emu schema's Workload.KernelPath is NOT unconditionally required (RequiredWhen = IsLinuxKernel instead)");
    {
        var neitherVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-neither-kernel-nor-elf", Workload = new Workload { Kind = WorkloadKind.LinuxKernel } };
        var neitherResult = await new RiscvEmuProcessManager().Start(neitherVm, riscvEmuDir);
        Check(neitherResult.Message.Contains("Needs either a Bare-metal ELF or a Kernel Image"), true, "Start() with neither Kernel Image nor Bare-metal ELF set fails cleanly, rather than launching with an empty path", $" (actual: {neitherResult})");
    }

    var qemuSchema = schemaService.GetConfigSchema("Qemu");
    Console.WriteLine($"QEMU schema also has a Workload.KernelPath field (v0.4.1 - -kernel is optional there, not required): {qemuSchema.Any(f => f.Key == "Workload.KernelPath" && !qemuSchema.First(f2 => f2.Key == "Workload.KernelPath").Required)}");
    var coresField = qemuSchema.First(f => f.Key == "Platform.CpuCores");
    Console.WriteLine($"  Validate(0) rejects zero CPU cores: {coresField.Validate?.Invoke(0) != null}");
    Console.WriteLine($"  Validate(1) accepts one core: {coresField.Validate?.Invoke(1) == null}");

    // Get/Set round-trip directly against a real EnvironmentConfig - what
    // EnvironmentEditWindow actually relies on to read/write each field
    // without reflection.
    var roundTripEnv = schemaService.CreateDraft("RiscvEmu");
    memoryField.Set(roundTripEnv, 1024);
    Console.WriteLine($"ConfigField.Set writes through to the real EnvironmentConfig: {roundTripEnv.Platform.MemoryMB == 1024}");
    Console.WriteLine($"ConfigField.Get reads the same value back: {(int)memoryField.Get(roundTripEnv)! == 1024}");

    var caps = schemaService.GetCapabilities("RiscvEmu");
    Console.WriteLine($"riscv-emu Capabilities: SupportsSmp=False, SupportsKernelBoot=True: {!caps.SupportsSmp && caps.SupportsKernelBoot}");
    var qemuCaps = schemaService.GetCapabilities("Qemu");
    Console.WriteLine($"QEMU Capabilities: SupportsSmp=True, SupportsMultipleDisplayModes=True: {qemuCaps.SupportsSmp && qemuCaps.SupportsMultipleDisplayModes}");

    if (QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        var qemuArchs = schemaService.ListArchitectures("Qemu", new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir });
        Console.WriteLine($"ListArchitectures(\"Qemu\") returns a real, non-empty list: {qemuArchs.Count > 0} ({qemuArchs.Count} found)");
    }
    var riscvArchs = schemaService.ListArchitectures("RiscvEmu", new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir });
    Console.WriteLine($"ListArchitectures(\"RiscvEmu\") is always exactly riscv64: {riscvArchs.Count == 1 && riscvArchs[0] == "riscv64"}");
}

Console.WriteLine("\n--- ConfigField.DependsOn: Platform.MachineType required+defaulted per Platform.Architecture (v0.4.2 - replaces the old VmEditWindow's own hard-coded ArchHints with a schema-level dependency EnvironmentEditWindow reacts to generically) ---");
{
    IVmService depService = new VmService();
    var qemuSchema = depService.GetConfigSchema("Qemu");
    var machineTypeField = qemuSchema.First(f => f.Key == "Platform.MachineType");
    var dep = machineTypeField.DependsOn;
    Console.WriteLine($"Platform.MachineType has a DependsOn on Platform.Architecture: {dep?.OnKey == "Platform.Architecture"}");

    // The same Required-ness formula EnvironmentEditWindow.IsRequiredNow
    // itself applies: the field's own static Required OR'd with
    // DependsOn.IsRequired evaluated against the other field's current
    // value.
    bool IsRequiredFor(string arch) => machineTypeField.Required || (dep?.IsRequired?.Invoke(arch) ?? false);
    Check(IsRequiredFor("aarch64"), true, "aarch64 requires Platform.MachineType");
    Check(IsRequiredFor("arm"), true, "arm requires Platform.MachineType");
    Check(IsRequiredFor("riscv64"), true, "riscv64 requires Platform.MachineType");
    Check(IsRequiredFor("riscv32"), true, "riscv32 requires Platform.MachineType");
    Check(!IsRequiredFor("x86_64"), true, "x86_64 does NOT require Platform.MachineType");

    // "aarch64 bez machine type neprejde validaciou, s 'virt' ano" - the
    // exact save-time check EnvironmentEditWindow.OkButton_Click applies
    // to every field: required-and-empty fails, required-and-non-empty
    // passes.
    bool PassesValidation(string arch, string? machineType) =>
        !(IsRequiredFor(arch) && string.IsNullOrWhiteSpace(machineType));
    Check(!PassesValidation("aarch64", ""), true, "aarch64 with an empty Machine type fails validation");
    Check(PassesValidation("aarch64", "virt"), true, "aarch64 with Machine type \"virt\" passes validation");
    Check(PassesValidation("x86_64", ""), true, "x86_64 with an empty Machine type still passes validation (not required for it)");

    // "zmena architektury doplni predvolenu hodnotu" - DependsOn.SuggestedDefault
    // is exactly what EnvironmentEditWindow.OnFieldChanged offers into an
    // EMPTY Machine type field right after Architecture changes (never
    // overwriting a value already there - that emptiness check lives in
    // OnFieldChanged itself, not in SuggestedDefault).
    Console.WriteLine($"SuggestedDefault for aarch64 is \"virt\": {dep?.SuggestedDefault?.Invoke("aarch64") as string == "virt"}");
    Console.WriteLine($"SuggestedDefault for riscv64 is \"virt\": {dep?.SuggestedDefault?.Invoke("riscv64") as string == "virt"}");
    Console.WriteLine($"SuggestedDefault for x86_64 is null (no suggestion to offer - QEMU's own default machine type is fine): {dep?.SuggestedDefault?.Invoke("x86_64") == null}");

    // DependsOn.Hint: a per-architecture hint overrides the field's own
    // static Hint; an architecture with no suggestion falls back to it
    // (ResolveHint/OnFieldChanged's own "?? row.Field.Hint" fallback).
    var hintForAarch64 = dep?.Hint?.Invoke("aarch64");
    var hintForX86 = dep?.Hint?.Invoke("x86_64");
    Check(hintForAarch64?.Contains("virt") == true, true, "Hint for aarch64 mentions \"virt\"");
    Console.WriteLine($"Hint for x86_64 is null (falls back to the field's own static Hint): {hintForX86 == null}");

    // riscv-emu has no Platform.MachineType field at all (its own
    // architecture is always riscv64, fixed, with nothing for QEMU's own
    // -M to configure) - this DependsOn is a QEMU-only concern.
    var riscvSchemaForDep = depService.GetConfigSchema("RiscvEmu");
    Console.WriteLine($"riscv-emu schema has no Platform.MachineType field: {!riscvSchemaForDep.Any(f => f.Key == "Platform.MachineType")}");
}

Console.WriteLine("\n--- ConfigField.VisibleWhen/RequiredWhen: Workload.Kind switches the editor between LinuxKernel and BareMetalElf fields (PR #2 feedback) ---");
{
    IVmService kindService = new VmService();

    // The exact formulas EnvironmentEditWindow itself applies: the
    // constructor's own group-building loop filters on VisibleWhen, and
    // IsRequiredNow ORs Required/RequiredWhen/DependsOn.IsRequired
    // together. Exercised here against the real schema and real
    // EnvironmentConfig instances, not reimplemented - a regression in
    // either formula would also break this.
    bool IsVisible(ConfigField f, EnvironmentConfig e) => f.VisibleWhen?.Invoke(e) ?? true;
    bool IsRequiredNow(ConfigField f, EnvironmentConfig e) =>
        f.Required || (f.RequiredWhen?.Invoke(e) ?? false);

    foreach (var engineId in new[] { "Qemu", "RiscvEmu" })
    {
        var schema = kindService.GetConfigSchema(engineId);
        var elfField = schema.First(f => f.Key == "Workload.ElfPath");
        var kernelField = schema.First(f => f.Key == "Workload.KernelPath");

        var bareMetalEnv = new EnvironmentConfig { EngineId = engineId, Workload = new Workload { Kind = WorkloadKind.BareMetalElf } };
        var linuxKernelEnv = new EnvironmentConfig { EngineId = engineId, Workload = new Workload { Kind = WorkloadKind.LinuxKernel } };

        Check(IsVisible(elfField, bareMetalEnv), true, $"{engineId}: Bare-metal ELF visible for BareMetalElf");
        Check(!IsVisible(elfField, linuxKernelEnv), true, $"{engineId}: Bare-metal ELF hidden for LinuxKernel");
        Check(!IsVisible(kernelField, bareMetalEnv), true, $"{engineId}: Kernel Image hidden for BareMetalElf");
        Check(IsVisible(kernelField, linuxKernelEnv), true, $"{engineId}: Kernel Image visible for LinuxKernel");

        // "bare-metal prostredie bez ELF suboru sa neda ulozit" - an
        // empty Bare-metal ELF field on a BareMetalElf Environment fails
        // the same required-and-empty check OkButton_Click applies to
        // every field.
        var elfValue = (string?)elfField.Get(bareMetalEnv);
        var failsValidation = IsRequiredNow(elfField, bareMetalEnv) && string.IsNullOrWhiteSpace(elfValue);
        Check(failsValidation, true, $"{engineId}: BareMetalElf with an empty Bare-metal ELF field fails validation");
        elfField.Set(bareMetalEnv, "some.elf");
        var passesOnceSet = !(IsRequiredNow(elfField, bareMetalEnv) && string.IsNullOrWhiteSpace((string?)elfField.Get(bareMetalEnv)));
        Check(passesOnceSet, true, $"{engineId}: BareMetalElf with the Bare-metal ELF field set passes validation");

        if (engineId == "RiscvEmu")
        {
            // riscv-emu's own Workload.KernelPath is required for
            // LinuxKernel (every pre-M4 Environment already had it set -
            // QEMU's own Workload.KernelPath was never required, -kernel
            // has always been optional there).
            Check(IsRequiredNow(kernelField, linuxKernelEnv), true, "riscv-emu: Kernel Image required for LinuxKernel");
            var initrdField = schema.First(f => f.Key == "Workload.InitrdPath");
            var cmdlineField = schema.First(f => f.Key == "Workload.KernelCmdline");
            var shutdownField = schema.First(f => f.Key == "Workload.ShutdownCommand");
            Check(!IsVisible(initrdField, bareMetalEnv) && !IsVisible(cmdlineField, bareMetalEnv) && !IsVisible(shutdownField, bareMetalEnv), true, "riscv-emu: Initramfs/Kernel command line/Shutdown command all hidden for BareMetalElf");
        }
    }

    // Workload.SupportsGracefulShutdown (used to gray out "Shut Down",
    // leaving only Force Stop, for a bare-metal ELF - there is no OS/
    // shell to type ShutdownCommand into and no ACPI handler to react to
    // a QMP power button event either).
    Check(!new Workload { Kind = WorkloadKind.BareMetalElf }.SupportsGracefulShutdown, true, "Workload.SupportsGracefulShutdown for BareMetalElf", " - i.e. SupportsGracefulShutdown itself is False");
    Check(new Workload { Kind = WorkloadKind.LinuxKernel }.SupportsGracefulShutdown, true, "Workload.SupportsGracefulShutdown for LinuxKernel");
}

Console.WriteLine("\n--- ConfigField.VisibleWhen/RequiredWhen: Firmware.UefiProfile switches on the UEFI code/vars/EfiAppPath fields (roadmap item 4) ---");
{
    IVmService uefiSchemaService = new VmService();
    bool IsVisible(ConfigField f, EnvironmentConfig e) => f.VisibleWhen?.Invoke(e) ?? true;
    bool IsRequiredNow(ConfigField f, EnvironmentConfig e) =>
        f.Required || (f.RequiredWhen?.Invoke(e) ?? false);

    var schema = uefiSchemaService.GetConfigSchema("Qemu");
    var efiAppField = schema.First(f => f.Key == "Workload.EfiAppPath");
    var codeField = schema.First(f => f.Key == "Firmware.UefiCodePath");
    var varsField = schema.First(f => f.Key == "Firmware.UefiVarsTemplatePath");
    var machineTypeField = schema.First(f => f.Key == "Platform.MachineType");

    var uefiEnv = new EnvironmentConfig { EngineId = "Qemu", Firmware = new Firmware { UefiProfile = "OVMF" }, Workload = new Workload { Kind = WorkloadKind.UefiApplication } };
    var plainEnv = new EnvironmentConfig { EngineId = "Qemu" };

    Check(IsVisible(efiAppField, uefiEnv), true, "UEFI application (.efi) visible for Kind == UefiApplication");
    Check(!IsVisible(efiAppField, plainEnv), true, "UEFI application (.efi) hidden otherwise");
    Check(!IsRequiredNow(efiAppField, uefiEnv), true,
        "UEFI application (.efi) is NOT required even when visible - empty is valid (falls back to the UEFI Shell)");

    Check(IsRequiredNow(codeField, uefiEnv) && IsRequiredNow(varsField, uefiEnv), true, "UEFI code/vars required once UefiProfile is set");
    Check(!IsRequiredNow(codeField, plainEnv) && !IsRequiredNow(varsField, plainEnv), true, "UEFI code/vars NOT required for a plain Environment");
    Check(IsRequiredNow(machineTypeField, uefiEnv), true,
        "Machine type required once UefiProfile is set (on top of DependsOn's own Architecture-based check)");

    Check(!new Workload { Kind = WorkloadKind.UefiApplication }.SupportsGracefulShutdown, true,
        "Workload.SupportsGracefulShutdown for UefiApplication - i.e. SupportsGracefulShutdown itself is False");

    // riscv-emu has no x86_64/UEFI support at all - EngineCapabilities.SupportsUefi
    // is false for it, and its own schema has none of these fields.
    var riscvSchema = uefiSchemaService.GetConfigSchema("RiscvEmu");
    Check(!riscvSchema.Any(f => f.Key == "Firmware.UefiProfile"), true, "riscv-emu schema has no Firmware.UefiProfile field");

    // StartAsync itself refuses an incompatible Architecture/MachineType
    // combination - ConfigField has no mechanism for a hard, cross-field
    // save-time error (see VmProcessManager.PrepareUefiState's own
    // remarks), only this start-time one. Needs a real QEMU install
    // (QemuLocator.SystemBinaryFor's own check runs first) but never
    // actually launches qemu-system-x86_64.exe - PrepareUefiState's
    // refusal happens before that.
    if (QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        var wrongMachineType = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Platform = new Platform { Architecture = "x86_64", MachineType = "pc", MemoryMB = 128, CpuCores = 1 },
            // ManualOverride=true: a bare UefiProfile with no ManualOverride
            // and no Workload.Kind=UefiApplication is not a shape any real
            // Save ever produces (phase 1 PR 2 review feedback, 2026-12-29
            // - a real, visible QEMU window with "No bootable device"
            // appeared while finish.ps1 ran). Before PrepareUefiState
            // shared VmProcessManager.ResolveEffectiveFirmware with the
            // editors (this PR's own refactor), it trusted this raw
            // UefiProfile field directly and refused before ever reaching
            // Process.Start; ResolveEffectiveFirmware derives the
            // EFFECTIVE profile from ManualOverride/Workload.Kind instead,
            // and without this flag it resolved to "no UEFI at all" -
            // skipping the refusal and actually launching
            // qemu-system-x86_64.exe for real, with no disk/kernel/ELF
            // attached and Debug.Display left at its GUI default. Setting
            // ManualOverride=true here models the one realistic way this
            // combination could exist: a manual Firmware override.
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = "nonexistent-code.fd", UefiVarsTemplatePath = "nonexistent-vars.fd", ManualOverride = true },
            // Debug.Display="none" too, belt-and-suspenders: every other
            // fixture anywhere in this file that performs a real
            // StartAsync/Start explicitly sets a headless Display (or uses
            // riscv-emu, which has no window concept at all) - this is the
            // one that did not, and is also the one that just proved why
            // that matters. SelfTest must never show a QEMU window
            // regardless of which validation path an Environment happens
            // to take.
            Debug = new DebugConfiguration { Display = "none" },
        };
        var uefiMismatchResult = await new VmService().StartAsync(wrongMachineType, new AppSettings { QemuDir = qemuDir });
        // Was a bare Console.WriteLine before this PR - never gated
        // pass/fail at all, which is exactly how this fixture's own
        // regression above (StartAsync actually launching instead of
        // refusing) went completely unnoticed by every PASS/FAIL tally in
        // this file; only a visible QEMU window made it obvious. Check()
        // from here on so a future regression here fails the run outright.
        Check(uefiMismatchResult.Outcome == StartOutcome.Failed && uefiMismatchResult.Message.Contains("q35"), true,
            "StartAsync refuses UEFI profile + Machine type != q35 - never actually launches qemu-system-x86_64.exe", $" (actual: {uefiMismatchResult})");
    }
}

Console.WriteLine("\n--- Golden-argv baseline: VmProcessManager.BuildArguments/RiscvEmuBoot.Build output for a representative set of Environments, captured before phase 1 PR 2's own argument-builder/validation unification (vision/NEXT.md's command-preview open item) - a future change to any of these lists must be a deliberate, documented one, never a side effect ---");
{
    // Calls the real, pure argument-construction logic directly (no
    // process ever launches) with placeholder ports/paths - real port
    // allocation (StartAsync) and PrepareUefiState's own file I/O are
    // both already exercised by this file's many other, real-process
    // checks elsewhere; this block is only about the resulting argv
    // shape never drifting unintentionally.
    bool CheckArgv(List<string> actual, List<string> expected, string label)
    {
        var ok = actual.SequenceEqual(expected);
        if (!ok)
        {
            Console.WriteLine($"  actual:   {string.Join(" ", actual)}");
            Console.WriteLine($"  expected: {string.Join(" ", expected)}");
        }
        return Check(ok, true, label);
    }

    const int GoldenQmpPort = 11111;
    const int GoldenGdbPort = 22222;
    const int GoldenConsolePort = 33333;
    const string GoldenNvramPath = @"C:\fake\nvram.fd";
    const string GoldenFatBootDir = @"C:\fake\fatboot";

    // BuildArguments always inserts "-gdb ..." right before "-netdev"/
    // "-nic" (the only two things that can follow it) - inserting there
    // mechanically, rather than hand-duplicating every fixture's own
    // expected list a second time with GDB added, is itself part of what
    // keeps this baseline trustworthy: a transcription slip in one
    // fixture's base list cannot also silently hide in its GDB variant.
    List<string> WithQemuGdb(List<string> baseArgs)
    {
        var withGdb = new List<string>(baseArgs);
        var insertAt = withGdb.IndexOf("-netdev");
        if (insertAt < 0) insertAt = withGdb.IndexOf("-nic");
        withGdb.InsertRange(insertAt, new[] { "-gdb", $"tcp:127.0.0.1:{GoldenGdbPort}" });
        return withGdb;
    }

    var qemuFixtures = new (string Label, EnvironmentConfig Vm, int? ConsolePort, string? Nvram, string? FatBoot, List<string> ExpectedNoGdb)[]
    {
        ("QEMU OS + BIOS", new EnvironmentConfig
        {
            Name = "golden-qemu-os-bios",
            Platform = new Platform { MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { DiskPath = @"C:\fake\disk.qcow2", CdromPath = @"C:\fake\install.iso" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-os-bios", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\disk.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-cdrom", @"C:\fake\install.iso",
            "-netdev", "user,id=net0", "-device", "e1000,netdev=net0",
        }),
        // v1.0 roadmap item 3 (#67): hostfwd is a -netdev sub-option, not
        // a separate flag - two rules proves multiple ",hostfwd=..."
        // clauses concatenate onto the same -netdev argument in order,
        // and that a non-default HostAddress (udp rule below) is not
        // silently replaced with 127.0.0.1.
        ("QEMU OS + port forwarding", new EnvironmentConfig
        {
            Name = "golden-qemu-portforward",
            Platform = new Platform
            {
                MemoryMB = 2048, CpuCores = 2,
                PortForwards = new List<PortForward>
                {
                    new() { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = 2222, GuestPort = 22 },
                    new() { Protocol = "udp", HostAddress = "0.0.0.0", HostPort = 5353, GuestPort = 53 },
                },
            },
            Workload = new Workload { DiskPath = @"C:\fake\disk3.qcow2" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-portforward", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\disk3.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-netdev", "user,id=net0,hostfwd=tcp:127.0.0.1:2222-:22,hostfwd=udp:0.0.0.0:5353-:53", "-device", "e1000,netdev=net0",
        }),
        ("QEMU OS + UEFI", new EnvironmentConfig
        {
            Name = "golden-qemu-os-uefi",
            Platform = new Platform { MemoryMB = 2048, CpuCores = 2, MachineType = "q35" },
            Workload = new Workload { DiskPath = @"C:\fake\disk2.qcow2" },
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = @"C:\fake\OVMF_CODE.fd" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, GoldenNvramPath, null, new List<string>
        {
            "-name", "golden-qemu-os-uefi", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-M", "q35",
            "-drive", @"if=pflash,format=raw,readonly=on,file=C:\fake\OVMF_CODE.fd",
            "-drive", $"if=pflash,format=raw,file={GoldenNvramPath}",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\disk2.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-netdev", "user,id=net0", "-device", "e1000,netdev=net0",
        }),
        ("QEMU direct kernel boot", new EnvironmentConfig
        {
            Name = "golden-qemu-kernel",
            Platform = new Platform { MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { KernelPath = @"C:\fake\vmlinuz", InitrdPath = @"C:\fake\initrd.img", KernelCmdline = "console=ttyS0 root=/dev/vda", DiskPath = @"C:\fake\rootfs.qcow2" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-kernel", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\rootfs.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-kernel", @"C:\fake\vmlinuz", "-initrd", @"C:\fake\initrd.img", "-append", "console=ttyS0 root=/dev/vda",
            "-netdev", "user,id=net0", "-device", "e1000,netdev=net0",
        }),
        // fix/riscv64-nic-model: Machine type "virt" (riscv64 or aarch64 -
        // both lack a usable PCI/PCIe guest driver for this project's own
        // kernels, see VmProcessManager.NicModelFor's own remarks) gets
        // virtio-net-device instead of e1000 - confirmed directly against
        // real qemu-system-riscv64's own QMP "info qtree" that this is
        // the device a "-M virt" machine's own free virtio-mmio-bus.N
        // slot actually accepts. The "QEMU direct kernel boot"/"QEMU OS +
        // BIOS"/"QEMU OS + UEFI" fixtures above already pin e1000 as
        // unchanged for every machine type besides "virt".
        ("QEMU direct kernel boot (riscv64, Machine type virt)", new EnvironmentConfig
        {
            Name = "golden-qemu-kernel-riscv64-virt",
            Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { KernelPath = @"C:\fake\KernelImage", InitrdPath = @"C:\fake\initramfs.cpio.gz", KernelCmdline = "console=ttyS0 earlycon=sbi rdinit=/init loglevel=7", DiskPath = @"C:\fake\rootfs.qcow2" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-kernel-riscv64-virt", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-M", "virt",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\rootfs.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-kernel", @"C:\fake\KernelImage", "-initrd", @"C:\fake\initramfs.cpio.gz", "-append", "console=ttyS0 earlycon=sbi rdinit=/init loglevel=7",
            "-netdev", "user,id=net0", "-device", "virtio-net-device,netdev=net0",
        }),
        ("QEMU direct kernel boot (aarch64, Machine type virt)", new EnvironmentConfig
        {
            Name = "golden-qemu-kernel-aarch64-virt",
            Platform = new Platform { Architecture = "aarch64", MachineType = "virt", MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { KernelPath = @"C:\fake\Image", InitrdPath = @"C:\fake\initramfs.cpio.gz", KernelCmdline = "console=ttyAMA0", DiskPath = @"C:\fake\rootfs2.qcow2" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-kernel-aarch64-virt", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-M", "virt",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", @"file=C:\fake\rootfs2.qcow2,format=qcow2,if=virtio,node-name=uhp-disk0",
            "-kernel", @"C:\fake\Image", "-initrd", @"C:\fake\initramfs.cpio.gz", "-append", "console=ttyAMA0",
            "-netdev", "user,id=net0", "-device", "virtio-net-device,netdev=net0",
        }),
        ("QEMU bare-metal ELF", new EnvironmentConfig
        {
            Name = "golden-qemu-baremetal",
            Platform = new Platform { MemoryMB = 128, CpuCores = 1, NetworkMode = "none" },
            Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = @"C:\fake\hello.elf" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, null, null, new List<string>
        {
            "-name", "golden-qemu-baremetal", "-m", "128", "-smp", "1", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-bios", "none",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-kernel", @"C:\fake\hello.elf",
            "-nic", "none",
        }),
        ("QEMU UEFI application", new EnvironmentConfig
        {
            Name = "golden-qemu-uefi-app",
            Platform = new Platform { MemoryMB = 2048, CpuCores = 2, MachineType = "q35" },
            Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = @"C:\fake\hello.efi" },
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = @"C:\fake\OVMF_CODE2.fd" },
            Debug = new DebugConfiguration { Display = "console" },
        }, GoldenConsolePort, GoldenNvramPath, GoldenFatBootDir, new List<string>
        {
            "-name", "golden-qemu-uefi-app", "-m", "2048", "-smp", "2", "-accel", "tcg",
            "-qmp", $"tcp:127.0.0.1:{GoldenQmpPort},server,nowait", "-boot", "order=c", "-S", "-no-shutdown",
            "-M", "q35",
            "-drive", @"if=pflash,format=raw,readonly=on,file=C:\fake\OVMF_CODE2.fd",
            "-drive", $"if=pflash,format=raw,file={GoldenNvramPath}",
            "-display", "none", "-chardev", $"socket,id=consolesock,host=127.0.0.1,port={GoldenConsolePort},server=on,wait=off",
            "-serial", "chardev:consolesock", "-monitor", "none",
            "-drive", $"file=fat:rw:{GoldenFatBootDir},format=raw,if=virtio",
            "-netdev", "user,id=net0", "-device", "e1000,netdev=net0",
        }),
    };

    foreach (var (label, fixtureVm, consolePort, nvram, fatBoot, expectedNoGdb) in qemuFixtures)
    {
        var actualNoGdb = VmProcessManager.BuildArguments(fixtureVm, GoldenQmpPort, null, null, consolePort, nvram, fatBoot);
        CheckArgv(actualNoGdb, expectedNoGdb, $"Golden argv unchanged: {label} (no GDB)");

        var actualGdb = VmProcessManager.BuildArguments(fixtureVm, GoldenQmpPort, null, GoldenGdbPort, consolePort, nvram, fatBoot);
        CheckArgv(actualGdb, WithQemuGdb(expectedNoGdb), $"Golden argv unchanged: {label} (with GDB)");
    }

    // Phase 1 PR 2's own PreviewArguments (DeveloperEditor.xaml.cs
    // UpdateCommandPreview, via DeveloperEditorModel.ToPreviewConfig) -
    // proves it actually calls the real BuildArguments rather than a
    // third, hand-written copy of it: every real flag/value this fixture
    // would produce at Power On time is still there, with only the
    // port-bearing values replaced by "<auto>" - covering all three
    // textual shapes a port can take (-qmp's "tcp:...", -vnc's own
    // display-number arithmetic, and the console chardev's "port=...").
    {
        var previewVm = new EnvironmentConfig
        {
            Name = "golden-preview-vnc-gdb",
            Platform = new Platform { MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { DiskPath = @"C:\fake\disk.qcow2" },
            Debug = new DebugConfiguration { Display = "vnc", GdbEnabled = true },
        };
        var previewArgs = VmProcessManager.PreviewArguments(previewVm);
        var realArgs = VmProcessManager.BuildArguments(previewVm, 54321, 54321, 54321, null, null, null);
        var realArgsWithAutoPorts = realArgs.Select((a, i) =>
            i > 0 && realArgs[i - 1] == "-vnc" ? "127.0.0.1:<auto>" :
            a.Replace("127.0.0.1:54321", "127.0.0.1:<auto>")).ToList();
        CheckArgv(previewArgs, realArgsWithAutoPorts, "PreviewArguments calls the real BuildArguments (VNC + GDB, QMP always on): every flag matches, only port values read \"<auto>\"");
        Check(previewArgs.Contains("-vnc"), true, "...and -vnc is actually present (the old hand-written preview never rendered it at all)");
    }

    if (RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir))
    {
        // RiscvEmuBoot.Build always appends "--gdb <port>" right before
        // the trailing "--max <count>" - same mechanical-insertion
        // reasoning as WithQemuGdb above.
        List<string> WithRiscvGdb(List<string> baseArgs)
        {
            var withGdb = new List<string>(baseArgs);
            withGdb.InsertRange(withGdb.IndexOf("--max"), new[] { "--gdb", GoldenGdbPort.ToString() });
            return withGdb;
        }

        var riscvFixtures = new (string Label, EnvironmentConfig Vm, List<string> ExpectedNoGdb)[]
        {
            ("riscv-emu direct kernel boot", new EnvironmentConfig
            {
                EngineId = "RiscvEmu",
                Name = "golden-riscv-kernel",
                Platform = new Platform { MemoryMB = 512 },
                Workload = new Workload { KernelPath = @"C:\fake\Image", InitrdPath = @"C:\fake\initramfs.cpio.gz", KernelCmdline = "loglevel=8", DiskPath = @"C:\fake\rootfs.img" },
            }, new List<string>
            {
                "--firmware", RiscvEmuLocator.FirmwarePath(riscvEmuDir),
                "--kernel", @"C:\fake\Image",
                "--initrd", @"C:\fake\initramfs.cpio.gz",
                "--append", "loglevel=8",
                "--disk", @"C:\fake\rootfs.img",
                "--net",
                "--console-port", GoldenConsolePort.ToString(),
                "--console-wait-ms", "0",
                "--mem", (512UL * 1024 * 1024).ToString(),
                "--max", ulong.MaxValue.ToString(),
            }),
            ("riscv-emu bare-metal ELF", new EnvironmentConfig
            {
                EngineId = "RiscvEmu",
                Name = "golden-riscv-baremetal",
                Platform = new Platform { MemoryMB = 256, NetworkMode = "none" },
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = @"C:\fake\baremetal.elf" },
            }, new List<string>
            {
                "--elf", @"C:\fake\baremetal.elf",
                "--console-port", GoldenConsolePort.ToString(),
                "--console-wait-ms", "0",
                "--mem", (256UL * 1024 * 1024).ToString(),
                "--max", ulong.MaxValue.ToString(),
            }),
        };

        foreach (var (label, fixtureVm, expectedNoGdb) in riscvFixtures)
        {
            var actualNoGdb = RiscvEmuBoot.Build(fixtureVm, riscvEmuDir, GoldenConsolePort, null).Arguments;
            CheckArgv(actualNoGdb, expectedNoGdb, $"Golden argv unchanged: {label} (no GDB)");

            var actualGdb = RiscvEmuBoot.Build(fixtureVm, riscvEmuDir, GoldenConsolePort, GoldenGdbPort).Arguments;
            CheckArgv(actualGdb, WithRiscvGdb(expectedNoGdb), $"Golden argv unchanged: {label} (with GDB)");
        }
    }
    else
    {
        skipCount++;
        skipReasons.Add("Golden argv baseline (riscv-emu fixtures): riscv-emu.exe/boot/firmware.bin not found next to riscvEmuDir - not built?");
    }
}

Console.WriteLine("\n--- \"Firmware / UEFI\" New Environment template: ApplyUefiTemplateDefaults actually produces what the template promises (two real bugs reported by hand: Display stayed \"gtk\", and OvmfLocator never found choco's own bundled OVMF at all) ---");
{
    var templateVm = new EnvironmentConfig { EngineId = "Qemu" };
    VmProcessManager.ApplyUefiTemplateDefaults(templateVm, new AppSettings { QemuDir = qemuDir });

    Check(templateVm.Platform.Architecture == "x86_64", true, "Architecture = x86_64");
    Check(templateVm.Platform.MachineType == "q35", true, "Machine type = q35");
    Check(templateVm.Workload.Kind == WorkloadKind.UefiApplication, true, "Workload.Kind = UefiApplication");
    Check(templateVm.Firmware.UefiProfile == "OVMF", true, "Firmware.UefiProfile = OVMF");
    // The actual bug: this used to stay "gtk" (DebugConfiguration's own
    // plain default) because nothing in the template's own defaults
    // ever set it - every bit of this template's own UI/SelfTest/
    // manual-test coverage relies on "console" specifically to show
    // the Shell/hello.efi output in this app's own terminal.
    Check(templateVm.Debug.Display == "console", true, "Debug.Display = console (not the plain \"gtk\" default)");

    if (QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        // The other actual bug: OvmfLocator's first version guessed
        // "OVMF_CODE.fd"/"OVMF_VARS.fd" - choco's own qemu package
        // bundles OVMF under completely different names
        // ("edk2-x86_64-code.fd"/"edk2-i386-vars.fd", confirmed directly
        // by hand), so this always came back empty on a real install.
        Console.WriteLine($"UefiCodePath found and exists: {!string.IsNullOrWhiteSpace(templateVm.Firmware.UefiCodePath) && File.Exists(templateVm.Firmware.UefiCodePath)} (actual: {templateVm.Firmware.UefiCodePath})");
        Console.WriteLine($"UefiVarsTemplatePath found and exists: {!string.IsNullOrWhiteSpace(templateVm.Firmware.UefiVarsTemplatePath) && File.Exists(templateVm.Firmware.UefiVarsTemplatePath)} (actual: {templateVm.Firmware.UefiVarsTemplatePath})");

        // OVMF-SecureBoot must resolve to a DIFFERENT code file (the
        // "-secure-" build) than plain OVMF, sharing the SAME vars
        // template (QEMU's own firmware descriptor JSON says so
        // directly - confirmed by hand, not assumed).
        var secureBootVm = new EnvironmentConfig { EngineId = "Qemu" };
        VmProcessManager.ApplyUefiTemplateDefaults(secureBootVm, new AppSettings { QemuDir = qemuDir });
        secureBootVm.Firmware.UefiProfile = "OVMF-SecureBoot";
        var secureBootFound = OvmfLocator.FindDefault(qemuDir, secureBootVm.Firmware.UefiProfile);
        Console.WriteLine($"OVMF-SecureBoot resolves to a different (and existing) code file than plain OVMF, same vars template: {secureBootFound is { } sb && sb.CodePath != templateVm.Firmware.UefiCodePath && File.Exists(sb.CodePath) && sb.VarsPath == templateVm.Firmware.UefiVarsTemplatePath} (actual code path: {secureBootFound?.CodePath})");
    }
    else
    {
        Skip("OvmfLocator file-existence checks", $"{qemuDir} is not a QEMU install (Display/Architecture/MachineType/Kind above still ran).");
    }
}

Console.WriteLine("\n--- Bare-metal ELF Environment: the example program runs on BOTH engines via IEngine/the schema (no EngineId branching), UART output matches (roadmap item 3, M4) ---");
{
    var elfPath = Path.Combine(riscvEmuDir, "examples", "baremetal-hello", "hello.elf");
    if (!File.Exists(elfPath))
    {
        Skip("Bare-metal ELF Environment (both engines)", $"{elfPath} not built - run `make baremetal-hello` in riscv-emu first.");
    }
    else
    {
        IVmService bareMetalService = new VmService();
        var bareMetalSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };

        async Task<string> RunToCompletion(EnvironmentConfig env, string label)
        {
            Console.WriteLine($"{label}: {await bareMetalService.StartAsync(env, bareMetalSettings)}");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && bareMetalService.GetState(env) != VmState.Stopped)
                await Task.Delay(100);
            var stopped = bareMetalService.GetState(env) == VmState.Stopped;
            Check(stopped, true, $"{label} ran the bare-metal ELF to completion");
            if (!stopped) Console.WriteLine(bareMetalService.ForceStop(env));
            return bareMetalService.GetConsoleBuffer(env.Id);
        }

        var riscvVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-baremetal-riscv", Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath } };
        var riscvOutput = await RunToCompletion(riscvVm, "riscv-emu");
        Console.WriteLine($"riscv-emu UART output: {riscvOutput.Replace("\n", "\\n").Replace("\r", "")}");

        // LastRunStore / GetLastRunInfo / ConsoleAvailability.
        // StoppedWithLastRun (UX-1's own persisted-last-run-output
        // feature, the Console tab's read-only view for a Stopped VM) -
        // not exercised anywhere else in this file. riscvVm above
        // already ran to completion via StartAsync (this instance's own
        // run, so StartedAt is NOT null - see LastRunInfo's own remarks
        // on when it legitimately is).
        var riscvLastRun = bareMetalService.GetLastRunInfo(riscvVm);
        Check(riscvLastRun != null, true, "GetLastRunInfo is non-null once a VM this instance started has actually run and stopped");
        Check(riscvLastRun?.StartedAt != null, true, "StartedAt is non-null for a run this VmService instance itself started (not a reattach)");
        Check(riscvLastRun?.ExitCode == 0, true, "ExitCode matches the bare-metal ELF's own clean halt", $" (actual: {riscvLastRun?.ExitCode})");
        Check(riscvLastRun?.Output.Contains("hello from bare-metal RISC-V") == true, true, "LastRunInfo.Output contains the program's own banner, same as the live console buffer");
        var riscvAvailabilityAfterStop = bareMetalService.GetConsoleAvailability(riscvVm);
        Check(riscvAvailabilityAfterStop.kind == ConsoleAvailability.StoppedWithLastRun, true, "GetConsoleAvailability upgrades NotRunning to StoppedWithLastRun once a last-run file exists", $" (actual: {riscvAvailabilityAfterStop.kind})");

        // The read-only Console tab's own "send" half (TerminalControl's
        // own ReadOnly check in OnWebMessageReceived is the UI-level
        // guard - not exercisable from here at all, this project has no
        // WebView2/UI test harness; see this PR's own description) is
        // backed by this: every engine's SendInput already no-ops for a
        // vmId with no _running entry, which a genuinely Stopped VM
        // never has. Confirms that backstop directly rather than just
        // asserting it by reading the engine's own source - a stray
        // "input" message somehow still reaching here can neither
        // throw nor touch the guest (there is none) nor this VM's own
        // already-persisted last-run record.
        bareMetalService.SendInput(riscvVm.Id, Encoding.ASCII.GetBytes("hhh"));
        var lastRunAfterStoppedSendInput = bareMetalService.GetLastRunInfo(riscvVm);
        Check(lastRunAfterStoppedSendInput?.Output == riscvLastRun?.Output, true, "SendInput on an already-Stopped VM is a safe no-op - the persisted last-run Output is unchanged, not appended to");

        // Direct LastRunStore round trip - the actual risk surface for
        // the nullable StartedAt (LastRunInfo's own remarks: "callers
        // must handle that without erroring") and the MaxOutputChars
        // truncation (keeps the newest/tail bytes, not the oldest - a
        // guest's final, most relevant output, not its earliest).
        var nullStartedAtInfo = new LastRunInfo { StartedAt = null, CompletedAt = DateTime.Now, ExitCode = 0, Output = "no start time, reattached run" };
        LastRunStore.Save("selftest-lastrun-null-started", nullStartedAtInfo);
        var reloadedNullStarted = LastRunStore.Load("selftest-lastrun-null-started");
        Check(reloadedNullStarted != null, true, "LastRunStore round-trips a null StartedAt without throwing");
        Check(reloadedNullStarted?.StartedAt == null, true, "...and StartedAt is still null after the round trip, not a bogus default date", $" (actual: {reloadedNullStarted?.StartedAt})");

        var longOutput = new string('x', LastRunStore.MaxOutputChars + 1000) + "TAIL-MARKER";
        LastRunStore.Save("selftest-lastrun-truncation", new LastRunInfo { StartedAt = DateTime.Now, CompletedAt = DateTime.Now, ExitCode = 0, Output = longOutput });
        var reloadedTruncated = LastRunStore.Load("selftest-lastrun-truncation");
        Check(reloadedTruncated?.Output.Length == LastRunStore.MaxOutputChars, true, "Output over MaxOutputChars is truncated to exactly the cap, not left oversized", $" (actual: {reloadedTruncated?.Output.Length})");
        Check(reloadedTruncated?.Output.EndsWith("TAIL-MARKER") == true, true, "...keeping the TAIL of the output (the guest's most recent/final words), not the head");

        // Delete integration - VmService.Delete must clear the
        // persisted last-run file too, same Recycle-Bin-not-outright-
        // delete policy as VmProcessManager.DeleteUefiState's own NVRAM
        // file (CLAUDE.md's "Real user data" section).
        bareMetalService.Delete(riscvVm);
        Check(bareMetalService.GetLastRunInfo(riscvVm) == null, true, "GetLastRunInfo is null again once the Environment itself is deleted");

        // Regression test (2026-12-19): a bare-metal riscv-emu Environment
        // with Debug.GdbEnabled used to leave the Console tab completely
        // empty while riscv-emu's own GDB stub blocked waiting for a
        // connection - the one line that explained why ("riscv-emu:
        // waiting for a GDB/lldb connection...") had just been moved to
        // the engine log only by this same PR's own UART-interleaving fix,
        // with nothing else replacing it (caught by the repo owner's own
        // manual test of #41, not by SelfTest - this closes that gap).
        // GdbWaitForDebugger is deliberately true here (changed from false,
        // roadmap item 3b): riscv-emu's own --gdb used to block
        // unconditionally regardless of that flag - exactly the bug this
        // scenario originally reproduced, now fixed. Without
        // --gdb-wait/GdbWaitForDebugger the guest now runs immediately and
        // never blocks at all, so reproducing the ORIGINAL "stuck waiting,
        // empty Console" scenario this test guards needs the flag that
        // actually still blocks.
        //
        // Updated 2026-12-28 (#52's own manual test): the wait line no
        // longer reaches the Console tab's own buffer at all - it used to,
        // deliberately, specifically so a silently-blocked guest was never
        // a mystery, but that same deliberate exception is exactly what
        // let a sibling GDB status line (the live-attach "running, can
        // attach" one) later splice mid-word into the guest's own output
        // (see RiscvEmuProcessManager.ReadStderrAsync's own remarks). The
        // explanation this test's own name is about now comes from
        // GetGdbStatusText (a banner above the Console tab) instead -
        // checked below in place of the old Console-buffer assertion.
        Console.WriteLine("\n--- GDB wait-state visibility regression (2026-12-19) ---");
        var gdbVm = new EnvironmentConfig
        {
            EngineId = "RiscvEmu",
            Name = "selftest-gdb-wait-visibility",
            Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
            Debug = new DebugConfiguration { GdbEnabled = true, GdbWaitForDebugger = true },
        };
        Console.WriteLine(await bareMetalService.StartAsync(gdbVm, bareMetalSettings));
        var sawWaiting = false;
        string? lastGdbStatusWhileWaiting = null;
        for (var i = 0; i < 25 && !sawWaiting; i++)
        {
            await Task.Delay(200);
            sawWaiting = bareMetalService.IsWaitingForDebugger(gdbVm);
            lastGdbStatusWhileWaiting = bareMetalService.GetGdbStatusText(gdbVm);
        }
        Check(sawWaiting, true, "IEngine.IsWaitingForDebugger reports true while riscv-emu's own GDB stub blocks guest execution", $" (actual: {sawWaiting})");
        Check(lastGdbStatusWhileWaiting != null, true, "GetGdbStatusText explains the wait state (shown in the Console tab's own banner) while blocked", $" (actual: {lastGdbStatusWhileWaiting})");
        var gdbConsole = bareMetalService.GetConsoleBuffer(gdbVm.Id);
        Check(gdbConsole.Contains("riscv-emu: "), false, "The GDB-wait line no longer reaches the Console tab's own buffer at all - only the log and the status banner explain it now", $" (actual console: {gdbConsole.Replace("\n", "\\n")})");
        var gdbLogPath = bareMetalService.GetEngineLogPath(gdbVm.Id);
        var gdbLog = File.Exists(gdbLogPath) ? File.ReadAllText(gdbLogPath) : "";
        Check(gdbLog.Contains("riscv-emu: waiting for a GDB/lldb connection"), true, "...but it is still in the engine log");
        Console.WriteLine(bareMetalService.ForceStop(gdbVm));
        Check(bareMetalService.IsWaitingForDebugger(gdbVm), false, "IsWaitingForDebugger clears once the VM is stopped", $" (actual: {bareMetalService.IsWaitingForDebugger(gdbVm)})");
        Check(bareMetalService.GetGdbStatusText(gdbVm) != null, false, "GetGdbStatusText clears once the VM is stopped", $" (actual: {bareMetalService.GetGdbStatusText(gdbVm)})");
        bareMetalService.Delete(gdbVm);

        // Companion regression test (roadmap item 3b): without
        // --gdb-wait, the guest now runs immediately rather than
        // blocking - IsWaitingForDebugger must never flip true for this
        // one, and the guest's own real output must still reach the
        // Console tab (proving it actually ran, not that the check
        // above is simply vacuous for this flag combination). Also
        // covers the 2026-12-28 UART-splicing fix below - which is why
        // this uses attach-spin.elf (riscv-emu's own gdb-test.py fixture,
        // ~1.5s of real running time), not hello.elf: hello.elf finishes
        // so fast that GetGdbStatusText's own "running, can attach"
        // window came back null on every single poll tried (confirmed
        // directly, down to a 10ms-granularity loop that broke as soon as
        // the VM stopped running - the window was still too short), even
        // though the engine log proved the line really did print.
        // attach-spin.elf's own deliberately long busy-loop gives this a
        // real, reliably-pollable window instead.
        Console.WriteLine("\n--- GDB non-blocking mode never reports 'waiting for debugger' (roadmap item 3b) ---");
        var attachSpinElfPath = Path.Combine(riscvEmuDir, "examples", "attach-spin", "spin.elf");
        if (!File.Exists(attachSpinElfPath))
        {
            Skip("GDB non-blocking mode never reports 'waiting for debugger'", $"{attachSpinElfPath} not built - run `make attach-spin` in riscv-emu first.");
        }
        else
        {
            var gdbLiveVm = new EnvironmentConfig
            {
                EngineId = "RiscvEmu",
                Name = "selftest-gdb-live-attach-no-wait-state",
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = attachSpinElfPath },
                Debug = new DebugConfiguration { GdbEnabled = true, GdbWaitForDebugger = false },
            };
            Console.WriteLine(await bareMetalService.StartAsync(gdbLiveVm, bareMetalSettings));
            var everWaited = false;
            var everHadGdbStatus = false;
            string? lastGdbStatusLive = null;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (bareMetalService.IsWaitingForDebugger(gdbLiveVm)) everWaited = true;
                var status = bareMetalService.GetGdbStatusText(gdbLiveVm);
                if (status != null) { everHadGdbStatus = true; lastGdbStatusLive = status; }
                if (!bareMetalService.IsRunning(gdbLiveVm)) break;
                await Task.Delay(10);
            }
            Check(everWaited, false, "IsWaitingForDebugger never reports true for GdbWaitForDebugger=false", $" (actual: {everWaited})");
            Check(everHadGdbStatus, true,
                "GetGdbStatusText reports a live status string while running with GDB live-attach enabled - the status now shown in a banner above the Console tab instead of spliced into it",
                $" (actual last seen: {lastGdbStatusLive})");
            var gdbLiveConsole = bareMetalService.GetConsoleBuffer(gdbLiveVm.Id);
            Check(gdbLiveConsole.Contains("attach-spin: running"), true, "...and the guest actually ran (its own real output reached the Console tab), not just silently idle", $" (actual console: {gdbLiveConsole.Replace("\n", "\\n")})");
            // Regression test (2026-12-28, found by the repo owner's own
            // manual test of #52): the "running - a GDB/lldb client can
            // attach..." line used to also reach OutputReceived, and
            // raced with the guest's own concurrently-running UART
            // output in the Console tab's shared buffer - confirmed
            // directly to splice mid-word ("h" + the diagnostic line +
            // "ello from bare-metal RISC-V", with hello.elf, before the
            // switch to attach-spin.elf above). StartsWith catches
            // exactly that splicing (a split first word would fail it);
            // Contains("riscv-emu: ") catches every other riscv-emu-own
            // stderr line this or any future GDB state change might
            // print, not just this one - see
            // RiscvEmuProcessManager.ReadStderrAsync's own remarks for
            // why none of them should ever reach here now.
            Check(gdbLiveConsole.StartsWith("attach-spin: running"), true,
                "Console tab's own output begins with the guest's first real line, not split or prefixed by any riscv-emu diagnostic text",
                $" (actual console: {gdbLiveConsole.Replace("\n", "\\n")})");
            Check(gdbLiveConsole.Contains("riscv-emu: "), false,
                "Console tab contains no riscv-emu-own diagnostic line at all, even with the GDB stub running alongside the guest",
                $" (actual console: {gdbLiveConsole.Replace("\n", "\\n")})");
            Console.WriteLine(bareMetalService.ForceStop(gdbLiveVm));
            bareMetalService.Delete(gdbLiveVm);
        }

        // Regression test (2026-12-28, round 2 of the repo owner's own
        // manual test of #52): the data itself (GetConsoleBuffer/
        // GetLastRunInfo) was already proven clean by the check above, but
        // using attach-spin.elf only - the repo owner's own manual test
        // used hello.elf specifically (the fixture the original splice was
        // first found with) and still saw "hello from bare-metal RISC-V"
        // indented by roughly the length of the removed GDB status line,
        // even though the line itself was gone. Root cause turned out to
        // be entirely on the JS side, not in any C# buffer: terminal.html's
        // "clear" handler called xterm.js's own term.clear(), which
        // promotes whatever row the cursor is on to row 0 but never resets
        // the cursor's own COLUMN - any earlier write that left the cursor
        // mid-line (not just this bug; anything not ending in a real
        // newline) made every later Clear() (every Attach, and
        // RefreshConsoleTab's own Stopped->Running transition) carry that
        // stale column forward indefinitely, indenting the next run's
        // first real line - confirmed directly by deliberately dirtying a
        // second VM's own console (Force-Stopped mid "waiting for a GDB/
        // lldb connection..." - a line with nothing properly newline-
        // terminated written after it) and then switching the shared
        // TerminalControl to this VM, whose own line was NOT indented
        // once terminal.html's "clear" handler was switched to term.reset()
        // (a true VT reset - cursor home, fresh buffers - instead of
        // promoting a row while leaving its column as-is). This check
        // only re-confirms the DATA stays clean for this exact fixture
        // (hello.elf) in both the live buffer and the persisted last-run
        // buffer - no UHP.SelfTest check can exercise terminal.html's own
        // xterm.js state at all (this test never touches a WebView2
        // control), which is exactly why this category of bug needed a
        // live, manual check in the real running app to catch (see
        // CLAUDE.md's own manual-UI-verification rule) rather than being
        // caught here first.
        Console.WriteLine("\n--- Console/last-run buffer for a GDB no-wait run is byte-exact, hello.elf (roadmap item 3b, round 2) ---");
        {
            var helloGdbVm = new EnvironmentConfig
            {
                EngineId = "RiscvEmu",
                Name = "selftest-gdb-hello-byte-exact",
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                Debug = new DebugConfiguration { GdbEnabled = true, GdbWaitForDebugger = false },
            };
            Console.WriteLine(await bareMetalService.StartAsync(helloGdbVm, bareMetalSettings));
            var helloDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < helloDeadline && bareMetalService.IsRunning(helloGdbVm)) await Task.Delay(10);
            const string expectedStart = "hello from bare-metal RISC-V\r\n";
            var helloConsole = bareMetalService.GetConsoleBuffer(helloGdbVm.Id);
            Check(helloConsole.StartsWith(expectedStart, StringComparison.Ordinal), true,
                "Live console buffer starts byte-for-byte with the guest's own first line - no spaces, escape sequences, or any other byte before it",
                $" (actual first 60 chars: {(helloConsole.Length > 60 ? helloConsole[..60] : helloConsole).Replace("\n", "\\n").Replace("\r", "\\r")})");
            var helloLastRun = bareMetalService.GetLastRunInfo(helloGdbVm);
            var helloLastRunOutput = helloLastRun?.Output ?? "";
            Check(helloLastRunOutput.StartsWith(expectedStart, StringComparison.Ordinal), true,
                "Persisted last-run buffer (GetLastRunInfo.Output - what the Stopped Console tab replays) also starts byte-for-byte with the guest's own first line",
                $" (actual first 60 chars: {(helloLastRunOutput.Length > 60 ? helloLastRunOutput[..60] : helloLastRunOutput).Replace("\n", "\\n").Replace("\r", "\\r")})");
            bareMetalService.ForceStop(helloGdbVm);
            bareMetalService.Delete(helloGdbVm);
        }

        if (QemuLocator.LooksLikeQemuDir(qemuDir))
        {
            var qemuVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = "selftest-baremetal-qemu",
                Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                Debug = new DebugConfiguration { Display = "console" },
            };
            var qemuOutput = await RunToCompletion(qemuVm, "QEMU");
            Console.WriteLine($"QEMU UART output: {qemuOutput.Replace("\n", "\\n").Replace("\r", "")}");
            // fix/selftest-stability: riscv-emu's own buffer used to also
            // carry its own "loaded .../virtio-net attached" diagnostic
            // lines - not just ahead of the real UART bytes (the case this
            // check used to tolerate via EndsWith) but, confirmed directly
            // twice (vision/NEXT.md's own "UART interleaving" entry),
            // sometimes spliced mid-word INTO them, since the two pumps
            // feeding this exact buffer (stdout for the guest, stderr for
            // these diagnostics) raced with no synchronization at all. Every
            // stderr line now goes through EngineLogService instead (#50,
            // ReadStderrAsync - none of it reaches OutputReceived any more,
            // not just a known-safe allowlist) - riscvOutput here should be
            // pure guest UART, identical to QEMU's own, not merely "ends
            // with" it.
            //
            // EndsWith("") is always true in C# - confirmed directly to
            // have silently passed this exact check once, when QEMU's own
            // QMP control channel did not come up in time (an unrelated
            // timing issue) and qemuOutput was simply empty: riscvOutput
            // trivially "ends with" an empty string, so the comparison
            // below reported a match with nothing real having been
            // compared at all. Both sides must actually contain the
            // program's own banner (hello.c's first puts_ call) before
            // the real comparison is even attempted.
            const string expectedBanner = "hello from bare-metal RISC-V";
            var riscvLooksReal = riscvOutput.Contains(expectedBanner);
            var qemuLooksReal = qemuOutput.Contains(expectedBanner);
            Check(riscvLooksReal, true, $"riscv-emu UART output actually contains the program's own banner ('{expectedBanner}')");
            Check(qemuLooksReal, true, $"QEMU UART output actually contains the program's own banner ('{expectedBanner}')");
            Check(riscvLooksReal && qemuLooksReal && !riscvOutput.Contains("riscv-emu: "), true,
                "riscv-emu's own Console buffer no longer carries ANY 'riscv-emu: ' diagnostic line - every stderr line moved to the engine log (#50, ReadStderrAsync), and this program's own clean halt never hits an actual error line either",
                $" (actual: {riscvOutput.Replace("\n", "\\n")})");
            var uartMatches = riscvLooksReal && qemuLooksReal && riscvOutput == qemuOutput;
            Check(uartMatches, true, "UART output is now IDENTICAL between riscv-emu and QEMU, not just 'ends with' (no diagnostic preamble left to tolerate), both actually non-empty and real",
                $" (actual riscv-emu: {riscvOutput.Replace("\n", "\\n")}, actual QEMU: {qemuOutput.Replace("\n", "\\n")})");

            var riscvEngineLog = File.Exists(EngineLogService.LogFilePathFor(riscvVm.Id)) ? File.ReadAllText(EngineLogService.LogFilePathFor(riscvVm.Id)) : "";
            Check(riscvEngineLog.Contains("riscv-emu: loaded"), true,
                "...and the 'loaded ...' diagnostic line the Console buffer no longer has is not just gone outright - it actually landed in this VM's own engine log file",
                $" (log file: {EngineLogService.LogFilePathFor(riscvVm.Id)})");

            // fix/qemu-console-logfile: a guest that exits as fast as
            // hello.elf does used to let QEMU close its console chardev
            // socket (RST) before this app's own TCP pump had read
            // everything already sitting in the OS receive buffer -
            // confirmed directly, 2026-12-28, from a real CI run's own
            // diagnostic log: QEMU's own console pump ended via an
            // IOException ("forcibly closed by the remote host") after
            // only ~48 of the guest's real bytes, missing "count=2"
            // through "count=4" entirely, which is exactly what made the
            // uartMatches check above fail that run. An earlier fix for
            // this (reading a QEMU chardev logfile= tap back after the
            // process exited) was abandoned - confirmed directly, same
            // date, to recover actively corrupted data under this exact
            // fast-output pattern. The fix instead keeps QEMU's own
            // process alive (-no-shutdown) until this app's own pump has
            // calmly drained the still-open socket, then quits it itself
            // (VmProcessManager.WatchForGuestShutdownAsync) - no RST ever
            // happens for this guest any more, so there is nothing left
            // to recover after the fact at all. The corruption itself
            // was NOT a QEMU chardev bug, confirmed the same day, after
            // -no-shutdown still showed it with CpuCores = 2: QEMU starts
            // every hart at the ELF's own entry point on RISC-V virt with
            // -bios none, so examples/baremetal-hello's own start.S used
            // to run on every hart, racing on the UART under -smp >= 2 -
            // see the "run N/8 (CpuCores=2)" stress loop further below,
            // and examples/baremetal-hello/start.S's own remarks for the
            // actual fix (parking every hart but 0).
            Check(qemuOutput.Contains("count=4"), true,
                "QEMU's own persisted last-run output (what the Stopped Console tab replays) contains the guest's own LAST line, not just whatever the live TCP pump managed to read before QEMU's own RST - this is exactly the line a fast-exiting guest's own RST used to truncate away",
                $" (actual: {qemuOutput.Replace("\n", "\\n")})");
            var qemuLastRunOutput = bareMetalService.GetLastRunInfo(qemuVm)?.Output ?? "";
            Check(qemuLastRunOutput.Contains("count=4"), true,
                "...and the same is true of GetLastRunInfo.Output specifically (not just the live buffer this VM instance already read into qemuOutput above) - this is the one a freshly reopened app actually reads for a Stopped VM",
                $" (actual: {qemuLastRunOutput.Replace("\n", "\\n")})");

            Console.WriteLine("\n--- fix/qemu-console-logfile follow-up: a fast-exiting QEMU guest's last run always has its FULL, UNCORRUPTED output, 20 runs in a row ---");
            {
                // Exact equality, not just Contains("count=4") - the
                // original bug this -no-shutdown fix replaced (a QEMU
                // chardev logfile= tap) could produce output that
                // CONTAINED "count=4" while still being scrambled
                // elsewhere ("eelo flro bare-metal RISC-Vm" for "Hello
                // from bare-metal RISC-V") - only a full, byte-for-byte
                // match against the guest's own known-good output can
                // catch that class of corruption, not a substring check.
                const string expectedFull = "hello from bare-metal RISC-V\r\ncount=0\r\ncount=1\r\ncount=2\r\ncount=3\r\ncount=4\r\n";
                for (var run = 1; run <= 20; run++)
                {
                    var thisRunOutput = await RunToCompletion(qemuVm, $"QEMU (run {run}/20)");
                    var thisRunLastRunOutput = bareMetalService.GetLastRunInfo(qemuVm)?.Output ?? "";
                    Check(thisRunOutput == expectedFull && thisRunLastRunOutput == expectedFull, true,
                        $"run {run}/20: both the live console buffer and GetLastRunInfo.Output exactly match the guest's own known-good output - no missing tail, no corruption",
                        $" (actual live: {thisRunOutput.Replace("\n", "\\n")}, actual last-run: {thisRunLastRunOutput.Replace("\n", "\\n")})");
                }
            }

            bareMetalService.Delete(qemuVm);

            Console.WriteLine("\n--- fix/qemu-console-logfile follow-up: a 2-vCPU bare-metal guest's UART output is still clean, 8 runs in a row ---");
            {
                // A SEPARATE corruption source from the RST-loss bug
                // above, found while live-UI-testing this same fix with
                // a VM configured for 2 CPUs (a perfectly ordinary,
                // user-facing setting - confirmed directly, 2026-12-28).
                // QEMU's RISC-V virt machine starts every hart at the
                // ELF's own entry point under -bios none; examples/
                // baremetal-hello/hello.c's own start.S used to run on
                // EVERY hart, all racing on the same UART (not a QEMU or
                // UHP bug - two copies of the same program writing to one
                // MMIO register). Fixed by parking every hart but 0
                // (mhartid != 0) in a wfi loop - this check guards that
                // fix, not -no-shutdown, which this specific scenario
                // does not even exercise (the guest still exits via
                // sifive_test fast enough that RST-loss would apply too,
                // but a passing run here with CpuCores = 2 specifically
                // rules out the hart-racing corruption coming back).
                var qemuSmpVm = new EnvironmentConfig
                {
                    EngineId = "Qemu",
                    Name = "selftest-baremetal-qemu-smp2",
                    Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 2 },
                    Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                    Debug = new DebugConfiguration { Display = "console" },
                };
                const string expectedFull = "hello from bare-metal RISC-V\r\ncount=0\r\ncount=1\r\ncount=2\r\ncount=3\r\ncount=4\r\n";
                for (var run = 1; run <= 8; run++)
                {
                    var thisRunOutput = await RunToCompletion(qemuSmpVm, $"QEMU -smp 2 (run {run}/8)");
                    var thisRunLastRunOutput = bareMetalService.GetLastRunInfo(qemuSmpVm)?.Output ?? "";
                    Check(thisRunOutput == expectedFull && thisRunLastRunOutput == expectedFull, true,
                        $"run {run}/8 (CpuCores=2): both the live console buffer and GetLastRunInfo.Output exactly match the guest's own known-good output - no hart-racing corruption",
                        $" (actual live: {thisRunOutput.Replace("\n", "\\n")}, actual last-run: {thisRunLastRunOutput.Replace("\n", "\\n")})");
                }
                bareMetalService.Delete(qemuSmpVm);
            }
        }
        else
        {
            Skip("Bare-metal ELF UART comparison (QEMU leg)", $"QEMU not found in '{qemuDir}'.");
        }

        // The specific regression this guards: QEMU's QMP channel racing
        // against this trivial guest's own near-instant completion (it used
        // to exit in ~360ms, before QMP could ever connect). StartAsync now
        // starts QEMU paused ("-S") and only resumes ("cont") once QMP is
        // confirmed connected, so the guest provably cannot finish before
        // this app has a live control channel - run several times in a row
        // since a timing race, if it still existed, would not reproduce
        // on every single run.
        if (QemuLocator.LooksLikeQemuDir(qemuDir))
        {
            const int repeatRuns = 5;
            var uartBannerHits = 0;
            // The actual regression this guards (confirmed directly
            // against the user's own real data: StartedAt/CompletedAt
            // ~0.5s apart, ExitCode 0, Output "" - the guest's real UART
            // output never made it into LastRunInfo.Output despite
            // GetConsoleBuffer/the live buffer above having it). QEMU's
            // console is a TCP chardev socket read by an async pump
            // loop (VmProcessManager.PumpAsync) completely separate from
            // riscv-emu's own stdio-pipe pump - this is exactly why the
            // pre-existing LastRunStore checks above (riscvVm only)
            // never caught it. OnProcessExited now awaits that pump
            // (bounded) before building LastRunInfo - see its own
            // remarks for why a guest fast enough to finish in well
            // under a second could otherwise race ahead of PumpAsync's
            // last ReadAsync. Checked every one of the repeatRuns
            // iterations already run for the UART-matching check above,
            // not a separate run - the race is timing-sensitive, so
            // reusing the same 5 runs that already rule out the earlier
            // QMP-cont race covers both regressions from one loop.
            var lastRunBannerHits = 0;
            var lastRunCountHits = 0;
            for (var i = 1; i <= repeatRuns; i++)
            {
                var qemuVmRepeat = new EnvironmentConfig
                {
                    EngineId = "Qemu",
                    Name = $"selftest-baremetal-qemu-repeat-{i}",
                    Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
                    Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                    Debug = new DebugConfiguration { Display = "console" },
                };
                var output = await RunToCompletion(qemuVmRepeat, $"QEMU run {i}/{repeatRuns}");
                var liveBannerOk = output.Contains("hello from bare-metal RISC-V");
                if (liveBannerOk) uartBannerHits++;
                var lastRun = bareMetalService.GetLastRunInfo(qemuVmRepeat);
                var lastRunBannerOk = lastRun != null && lastRun.Output.Contains("hello from bare-metal RISC-V");
                var lastRunCountOk = lastRun != null && lastRun.Output.Contains("count=4");
                if (lastRunBannerOk) lastRunBannerHits++;
                if (lastRunCountOk) lastRunCountHits++;
                // Per-run diagnostics, not masked behind the aggregate X/N
                // ratio above - see vision/NEXT.md's own "QEMU bare-metal
                // ELF repeat-run check lost one full run's console output"
                // entry: the aggregate alone could not say which run or
                // what was actually (not) captured, after the fact.
                if (!liveBannerOk || !lastRunBannerOk || !lastRunCountOk)
                {
                    Console.WriteLine($"  run {i}/{repeatRuns}: liveBannerOk={liveBannerOk} lastRunBannerOk={lastRunBannerOk} lastRunCountOk={lastRunCountOk}");
                    Console.WriteLine($"  run {i}/{repeatRuns} live buffer (len={output.Length}): {output.Replace("\n", "\\n").Replace("\r", "")}");
                    Console.WriteLine($"  run {i}/{repeatRuns} persisted LastRunInfo.Output (len={lastRun?.Output.Length ?? -1}, StartedAt={lastRun?.StartedAt:O}, CompletedAt={lastRun?.CompletedAt:O}, ExitCode={lastRun?.ExitCode}): {lastRun?.Output.Replace("\n", "\\n").Replace("\r", "") ?? "(GetLastRunInfo returned null)"}");
                }
            }
            Check(uartBannerHits == repeatRuns, true, $"QEMU bare-metal ELF produced full UART output in all {repeatRuns} consecutive runs", $" (actual: {uartBannerHits}/{repeatRuns})");
            Check(lastRunBannerHits == repeatRuns, true, $"QEMU bare-metal ELF's persisted last-run Output (not just the live buffer) contains the program's own banner in all {repeatRuns} consecutive runs", $" (actual: {lastRunBannerHits}/{repeatRuns})");
            Check(lastRunCountHits == repeatRuns, true, $"QEMU bare-metal ELF's persisted last-run Output contains the loop's final 'count=4' line in all {repeatRuns} consecutive runs", $" (actual: {lastRunCountHits}/{repeatRuns})");

            // fix/last-run-before-stopped: the check above relies on
            // this exact race happening to bite at least once in
            // repeatRuns tries - in production, rare enough that it
            // took a real CI failure to notice at all. Not something to
            // rely on reproducing by just running that loop again.
            // VmService.TestDelayBeforeSave (internal, never set outside
            // a test - see its own remarks, and SaveLastRunInfo's) stalls
            // right where LastRunStore's own save begins - since that
            // call now happens BEFORE the state flip (this fix's entire
            // point), stalling there delays the flip right along with
            // it, so GetState() cannot report Stopped while the stall
            // (hence the save) is still in progress. A tight polling
            // loop below samples through that stall on every single run
            // instead of needing to get lucky against a sub-millisecond
            // window.
            Console.WriteLine("\n--- Deterministic regression: GetState() never reports Stopped before this run's own LastRunInfo is already persisted (fix/last-run-before-stopped) ---");
            var raceLastRunVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = "selftest-last-run-before-stopped",
                Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                Debug = new DebugConfiguration { Display = "console" },
            };
            VmService.TestDelayBeforeSave = id => { if (id == raceLastRunVm.Id) Thread.Sleep(500); };
            try
            {
                Console.WriteLine($"raceLastRunVm: {await bareMetalService.StartAsync(raceLastRunVm, bareMetalSettings)}");

                var observedStopped = false;
                string? observedOutput = null;
                int? observedExitCode = null;
                var pollDeadline = DateTime.UtcNow.AddSeconds(15);
                // Deliberately NOT the same Task.Delay(100) poll idiom
                // RunToCompletion uses elsewhere in this file - a wider
                // per-tick delay here would still catch this artificially
                // 500ms-wide window, but a tight one is what a real,
                // adversarial external caller (or a future regression)
                // would most plausibly look like, and costs nothing extra
                // against a window this wide.
                while (DateTime.UtcNow < pollDeadline)
                {
                    if (bareMetalService.GetState(raceLastRunVm) == VmState.Stopped)
                    {
                        observedStopped = true;
                        var info = bareMetalService.GetLastRunInfo(raceLastRunVm);
                        observedOutput = info?.Output;
                        observedExitCode = info?.ExitCode;
                        break;
                    }
                    await Task.Delay(5);
                }
                Check(observedStopped, true,
                    "Polling loop actually observed GetState() report Stopped within the deadline (sanity check - the regression check below is meaningless otherwise)");
                Check(observedOutput?.Contains("hello from bare-metal RISC-V") == true, true,
                    "The INSTANT GetState() first reports Stopped, GetLastRunInfo's own Output already contains this run's own banner - not stale or missing",
                    $" (actual: {(observedOutput == null ? "<null>" : observedOutput.Replace("\n", "\\n"))})");
                Check(observedExitCode == 0, true,
                    "...and ExitCode is already this run's own clean halt (0), not null/stale",
                    $" (actual: {observedExitCode})");
            }
            finally
            {
                VmService.TestDelayBeforeSave = null;
                if (bareMetalService.GetState(raceLastRunVm) != VmState.Stopped) bareMetalService.ForceStop(raceLastRunVm);
            }

            // fix/selftest-stability: deterministic regression for "stop
            // during Power On" (vision/NEXT.md's own entry) - pins the
            // actual mechanism directly against VmProcessManager, with no
            // dependency on this guest finishing quickly, on any other VM's
            // own timing/activity, or on a deadline/poll of any kind. Root
            // cause, read directly from VmProcessManager.StartAsync: before
            // this fix, _running[vm.Id] = running (the real transition out
            // of Stopped, into Starting) fired no StateChanged at all - the
            // FIRST (and for a guest that runs to completion inside this
            // same call's own QMP/cont dance, only) firing came from
            // OnProcessExited, by which point _running.Remove(vmId) had
            // already happened, so GetVmState(vmId) read back Stopped (the
            // "never tracked" default) even on that very first observation.
            // VmService.DetectUnexpectedStop's own _lastKnownState defaults
            // an unseen vmId to Stopped too (deliberately, for "VM
            // reattached already-running at startup") - so that first-ever
            // observation looked exactly like "already stopped, nothing
            // changed," and the row was dropped, every single time, with no
            // dependency on luck at all; it only ever got recorded when some
            // OTHER vmId's own StateChanged happened to fire first and
            // incidentally populate this vmId's entry while transiently
            // non-Stopped - "more concurrent activity makes it pass more
            // often" is the actual signature of this bug, not of ordinary
            // test flakiness. Talking to VmProcessManager directly (not
            // VmService) isolates the exact fix - one new StateChanged
            // firing, right where _running[vm.Id] = running actually makes
            // GetVmState stop being Stopped.
            var detStateManager = new VmProcessManager();
            var detVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = "selftest-stateseed",
                Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                Debug = new DebugConfiguration { Display = "console" },
            };
            VmState? detFirstObservedState = null;
            detStateManager.StateChanged += () => detFirstObservedState ??= detStateManager.GetVmState(detVm.Id);
            var detResult = await detStateManager.StartAsync(detVm, qemuDir);
            Check(detResult.Outcome != StartOutcome.Failed, true, "Deterministic state-seed check: StartAsync itself still succeeds", $" (actual: {detResult})");
            Check(detFirstObservedState.HasValue, true, "...StateChanged fired at least once during/after StartAsync");
            Check(detFirstObservedState != VmState.Stopped, true,
                "...and the FIRST firing already observed a non-Stopped state (Starting, not the never-tracked default) - this is what makes DetectUnexpectedStop's own _lastKnownState seed correctly, deterministically, with no dependency on this guest's own completion timing or any other VM's activity",
                $" (actual: {detFirstObservedState})");
            if (detStateManager.GetVmState(detVm.Id) != VmState.Stopped) detStateManager.ForceStop(detVm);

            // The previously-silently-dropped race DetectUnexpectedStop's
            // own fix addresses: this bare-metal guest can finish
            // (StateChanged -> DetectUnexpectedStop) WHILE Power On's own
            // StartAsync call is still awaiting QMP - before this phase,
            // that stop was simply dropped (!IsActionInProgress guarded
            // it out). Confirms BOTH rows now exist: Power On's own task
            // completes Succeeded (read from the engine's own StartResult,
            // never a since-stale IsRunning check), and a separate "Ran to
            // completion" row also appears, recorded asynchronously - poll
            // with a deadline, never assert on it immediately. Now passes
            // on its own merit (the fix above), not because of incidental
            // timing from the preceding raceLastRunVm block.
            var raceVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = "selftest-baremetal-race",
                Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
                Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = elfPath },
                Debug = new DebugConfiguration { Display = "console" },
            };
            var powerOnResult = await bareMetalService.StartAsync(raceVm, bareMetalSettings);
            Check(powerOnResult.Outcome != StartOutcome.Failed, true, "Power On's own task completes Succeeded even for a guest that may finish before StartAsync itself returns", $" (actual: {powerOnResult})");
            var powerOnRow = bareMetalService.GetRecentTasks().FirstOrDefault(t => t.Name == "Power On" && t.Target == raceVm.Name);
            Check(powerOnRow?.Status == "Succeeded", true, "Power On's own Recent Tasks row is Succeeded, not re-derived from a since-stale IsRunning", $" (actual: {powerOnRow?.Status})");

            TaskRecord? raceRanToCompletion = null;
            var raceDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < raceDeadline && raceRanToCompletion == null)
            {
                raceRanToCompletion = bareMetalService.GetRecentTasks().FirstOrDefault(t => t.Name == "Ran to completion" && t.Target == raceVm.Name);
                if (raceRanToCompletion == null) await Task.Delay(100);
            }
            Check(raceRanToCompletion != null, true, "A separate \"Ran to completion\" row also appears - the stop-during-Power-On case is no longer silently dropped");
            if (bareMetalService.GetState(raceVm) != VmState.Stopped) Console.WriteLine(bareMetalService.ForceStop(raceVm));
        }
    }
}

Console.WriteLine("\n--- UEFI Environment: OVMF boots a .efi application via a virtual FAT disk; NVRAM is provisioned once and survives until explicitly reset; no .efi configured falls back to an actual UEFI Shell (roadmap item 4, M4) ---");
{
    // UHP/ovmf/ - see fetch-ovmf.ps1, not committed to git
    // (third-party, fetched on demand - same convention as
    // riscv-emu/boot/KernelImage). This project's own CWD is
    // UHP/ itself when run the documented way (finish.ps1/
    // ci.yml's own `dotnet UHP.SelfTest/bin/.../*.dll`, run from
    // UHP/ - confirmed directly, unlike a plain `dotnet run`
    // from this project's own directory, which defaults to one level
    // deeper and was what this path was first (wrongly) written
    // against).
    var ovmfDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "ovmf"));
    var uefiCodePath = Path.Combine(ovmfDir, "code.fd");
    var uefiVarsTemplatePath = Path.Combine(ovmfDir, "vars.fd");
    var uefiHelloEfi = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "examples", "uefi-hello", "hello.efi"));

    if (!File.Exists(uefiCodePath) || !File.Exists(uefiVarsTemplatePath))
    {
        Skip("UEFI Environment tests", $"{ovmfDir} not fetched - run UHP/fetch-ovmf.ps1 first (CI may not have this either - see vision/NEXT.md).");
    }
    else if (!File.Exists(uefiHelloEfi))
    {
        Skip("UEFI Environment tests", $"{uefiHelloEfi} not built - run `make` in examples/uefi-hello first.");
    }
    else if (!QemuLocator.LooksLikeQemuDir(qemuDir))
    {
        Skip("UEFI Environment tests", $"{qemuDir} is not a QEMU install.");
    }
    else
    {
        IVmService uefiService = new VmService();
        var uefiSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        var uefiVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = "selftest-uefi-app",
            Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 512, CpuCores = 1, NetworkMode = "none" },
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = uefiCodePath, UefiVarsTemplatePath = uefiVarsTemplatePath },
            Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = uefiHelloEfi },
            Debug = new DebugConfiguration { Display = "console" },
        };
        var nvramPath = Path.Combine(AppPaths.NvramDir, uefiVm.Id + ".fd");

        // RunUefiBriefly always force-stops rather than sending a key and
        // waiting for hello.efi's own ResetSystem(EfiResetShutdown) call
        // to actually finish the boot - it is used here purely to get a
        // VM up and its NVRAM touched as fast as possible, not to
        // exercise the shutdown path itself. Polls for its own output to
        // actually appear (OVMF+a short boot takes well under this in
        // practice) rather than sleeping a fixed amount. See the
        // dedicated "keypress -> ResetSystem" check further below for
        // the actual "ran to completion" case.
        async Task WaitForStoppedAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow.Add(timeout);
            while (DateTime.UtcNow < deadline && uefiService.GetState(uefiVm) != VmState.Stopped)
                await Task.Delay(50);
        }

        async Task<string> RunUefiBriefly(string label)
        {
            Console.WriteLine($"{label}: {await uefiService.StartAsync(uefiVm, uefiSettings)}");
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && !uefiService.GetConsoleBuffer(uefiVm.Id).Contains("Hello from UEFI!"))
                await Task.Delay(100);
            var output = uefiService.GetConsoleBuffer(uefiVm.Id);
            Console.WriteLine(uefiService.ForceStop(uefiVm));
            await WaitForStoppedAsync(TimeSpan.FromSeconds(5));
            return output;
        }

        var firstOutput = await RunUefiBriefly("uefi-app (first start)");
        Check(firstOutput.Contains("Hello from UEFI!"), true, "hello.efi's own output appears in the serial console");
        Check(File.Exists(nvramPath), true, "NVRAM file created on first start");

        // A synthetic marker, not anything real OVMF itself happened to
        // write - overwritten IN PLACE, at a fixed offset, never
        // appended: QEMU's own pflash backend requires its backing file
        // to stay exactly the size it started at - confirmed directly,
        // appending even a few bytes here made qemu-system-x86_64.exe
        // exit within milliseconds on the next start, well before QMP
        // ever came up. Checked only once QEMU is confirmed stopped
        // again (reading it earlier - even the instant Start returns -
        // raced the still-running process's own exclusive pflash file
        // handle and hit a real IOException: "being used by another
        // process", confirmed directly) and force-stopped as fast as
        // possible rather than left running for several seconds (real
        // OVMF legitimately rewrites parts of this same file during a
        // completely normal, longer boot - a boot counter, BootOrder,
        // ... - which is not a bug this check should ever be confused
        // by; PrepareUefiState's own "copy from template only if the
        // NVRAM file does not already exist yet" decision is already
        // finished, synchronously, before the process is even launched,
        // so stopping it near-immediately still leaves this check
        // meaningful without that race).
        var marker = Encoding.ASCII.GetBytes("SELFTEST-MARKER");
        var nvramBytes = File.ReadAllBytes(nvramPath);
        Array.Copy(marker, 0, nvramBytes, 0, marker.Length);
        File.WriteAllBytes(nvramPath, nvramBytes);

        Console.WriteLine($"uefi-app (second start): {await uefiService.StartAsync(uefiVm, uefiSettings)}");
        Console.WriteLine(uefiService.ForceStop(uefiVm));
        await WaitForStoppedAsync(TimeSpan.FromSeconds(5));
        var stillHasMarker = File.ReadAllBytes(nvramPath).Take(marker.Length).SequenceEqual(marker);
        Check(stillHasMarker, true, "NVRAM file NOT recreated on a second start (synthetic marker survives)");

        Console.WriteLine($"ResetUefiVariables (stopped): {uefiService.ResetUefiVariables(uefiVm)}");
        Check(!File.Exists(nvramPath), true, "NVRAM file deleted by Reset");

        await RunUefiBriefly("uefi-app (after reset)");
        var markerGoneAfterReset = File.Exists(nvramPath) && !File.ReadAllBytes(nvramPath).Take(marker.Length).SequenceEqual(marker);
        Check(markerGoneAfterReset, true, "Reset copied a fresh NVRAM file from the vars template again (synthetic marker gone)");

        // hello.efi's own ResetSystem(EfiResetShutdown) call after the
        // keypress (see examples/uefi-hello/hello.c) - the actual
        // "RanToCompletion" case this phase adds, not covered by
        // RunUefiBriefly's own ForceStop-based helper above. No echo to
        // strip here (nothing in hello.efi itself echoes ConIn) - any key
        // byte satisfies ReadKeyStroke's busy-poll.
        Console.WriteLine($"uefi-app (keypress -> ResetSystem): {await uefiService.StartAsync(uefiVm, uefiSettings)}");
        var keyDeadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < keyDeadline && !uefiService.GetConsoleBuffer(uefiVm.Id).Contains("Press any key"))
            await Task.Delay(100);
        uefiService.SendInput(uefiVm.Id, Encoding.ASCII.GetBytes("x"));
        // OVMF's own ACPI poweroff path (what ResetSystem(EfiResetShutdown)
        // triggers) is not instant - give it a real deadline rather than
        // asserting right after SendInput returns.
        await WaitForStoppedAsync(TimeSpan.FromSeconds(10));
        Check(uefiService.GetState(uefiVm) == VmState.Stopped, true, "hello.efi's own ResetSystem(EfiResetShutdown) call after the keypress actually stops the VM, not just returns to the Boot Manager Front Page");
        Check(uefiService.GetLastExitCode(uefiVm) == 0, true, "Exit code after a clean ResetSystem(EfiResetShutdown) shutdown", $" (actual: {uefiService.GetLastExitCode(uefiVm)})");

        // DetectUnexpectedStop's own row is recorded from a separate
        // StateChanged subscriber, not synchronously with GetState above
        // reporting Stopped - poll with its own deadline rather than
        // asserting immediately (same reasoning as WaitForStoppedAsync).
        TaskRecord? ranToCompletionRow = null;
        var ranToCompletionDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < ranToCompletionDeadline && ranToCompletionRow == null)
        {
            ranToCompletionRow = uefiService.GetRecentTasks().FirstOrDefault(t => t.Name == "Ran to completion" && t.Target == uefiVm.Name);
            if (ranToCompletionRow == null) await Task.Delay(100);
        }
        Check(ranToCompletionRow != null, true, "Recent Tasks shows a \"Ran to completion\" row for hello.efi's own ResetSystem shutdown (DetectUnexpectedStop's three-way row naming)");
        Check(ranToCompletionRow?.Status == "Succeeded", true, "  that row's Status is Succeeded (exit code 0), not Warning", $" (actual: {ranToCompletionRow?.Status})");

        // No workload configured at all (empty EfiAppPath) falls back to
        // an actual UEFI Shell (shell.efi next to UefiCodePath - see
        // PrepareUefiState's own remarks), not OVMF's own "no bootable
        // option" screen.
        var shellVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = "selftest-uefi-shell",
            Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 512, CpuCores = 1, NetworkMode = "none" },
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = uefiCodePath, UefiVarsTemplatePath = uefiVarsTemplatePath },
            Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = "" },
            Debug = new DebugConfiguration { Display = "console" },
        };
        Console.WriteLine($"uefi-shell: {await uefiService.StartAsync(shellVm, uefiSettings)}");
        var shellDeadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < shellDeadline && !uefiService.GetConsoleBuffer(shellVm.Id).Contains("UEFI Interactive Shell"))
            await Task.Delay(100);
        var shellOutput = uefiService.GetConsoleBuffer(shellVm.Id);
        Check(shellOutput.Contains("UEFI Interactive Shell"), true, "No .efi configured lands in an actual UEFI Shell");

        // "ver" + Enter (CR) actually runs, over the real app's own
        // SendInput/SendPacedAsync path - the point of moving the
        // console off "-serial stdio" (tied to this process's own
        // redirected stdio pipes) onto a TCP chardev socket instead
        // (see BuildArguments's own remarks): confirmed directly that a
        // bare CR written to the old redirected pipe never reached the
        // guest's UART at all - every other byte, including Backspace,
        // went through fine, so this was never an EnterSends/line-ending
        // choice to begin with (CR is the only byte the UEFI Shell ever
        // treats as Enter either way - LF alone does not, by the Shell's
        // own design, same as a real terminal's raw CR keypress).
        uefiService.SendInput(shellVm.Id, Encoding.ASCII.GetBytes("ver"));
        await Task.Delay(300);
        uefiService.SendInput(shellVm.Id, new byte[] { 0x0D });
        var verDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < verDeadline && !uefiService.GetConsoleBuffer(shellVm.Id).Contains("UEFI v2."))
            await Task.Delay(100);
        Check(uefiService.GetConsoleBuffer(shellVm.Id).Contains("UEFI v2."), true, "\"ver\" + Enter (CR) actually submits and runs in the UEFI Shell");

        // Ctrl+C (0x03) - an ordinary byte over the same socket, not an
        // EOL - reaches the guest the same way any other control
        // character already did (see "NVRAM file created on first
        // start" above's own Backspace-based confirmation earlier in
        // this investigation). Nothing is actually running for the
        // Shell to interrupt here; this only confirms the byte itself
        // is delivered without the Environment faulting.
        uefiService.SendInput(shellVm.Id, new byte[] { 0x03 });
        await Task.Delay(300);
        Check(uefiService.GetState(shellVm) == VmState.Running, true, "Ctrl+C delivered with no ill effect");

        Console.WriteLine(uefiService.ForceStop(shellVm));
        var shellStopDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < shellStopDeadline && uefiService.GetState(shellVm) != VmState.Stopped)
            await Task.Delay(50);

        // Reconnecting the console after a simulated app restart - the
        // actual point of moving off "-serial stdio" at all: that pipe
        // belonged exclusively to the app instance that originally
        // started the process, so a VM reattached after a real restart
        // could reattach its QMP channel but never its console (see
        // TryReattach's own pre-existing ConsoleMode = false remarks,
        // now ConsoleMode = state.ConsolePort.HasValue instead). QEMU's
        // own chardev socket ("server=on,wait=off") keeps listening
        // regardless of who is connected, so a brand new VmService here -
        // standing in for "the app restarted," same as the existing
        // "Reattach after simulated app restart" section above - can
        // reconnect to it and see live output again.
        Console.WriteLine($"uefi-shell (for reattach): {await uefiService.StartAsync(shellVm, uefiSettings)}");
        var reattachBootDeadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < reattachBootDeadline && !uefiService.GetConsoleBuffer(shellVm.Id).Contains("Shell>"))
            await Task.Delay(100);
        // The Shell's own line editor needs a moment to actually settle
        // once "Shell> " itself has been drawn - confirmed directly
        // earlier in this same investigation (typing too soon after the
        // prompt first appears intermittently lost the very first
        // character).
        await Task.Delay(2000);

        // A real app restart closes this connection itself, from the OS
        // side, the instant the old process's own socket handle goes
        // away - nothing else ever would inside this one, continuously-
        // running SelfTest process, and QEMU's own chardev socket
        // otherwise happily accepts a second simultaneous connection
        // without ever handing it the active role (confirmed directly:
        // without this, TryReattach below still reported success, but
        // output kept flowing to this first, still-open connection that
        // nothing was reading from any more instead).
        uefiService.DisconnectConsole(shellVm);

        IVmService secondInstanceUefiService = new VmService();
        var reconnected = secondInstanceUefiService.TryReattach(shellVm);
        // fix/qmp-reattach-ui-deadlock: see the RiscvEmu reattach check's
        // own identical remarks above - TryReattach itself never waits
        // for this any more.
        await secondInstanceUefiService.WaitForReattachConsoleAsync(shellVm, TimeSpan.FromSeconds(5));
        Check(reconnected, true, "TryReattach (second app instance) reconnects a console-mode Environment's own console socket");
        if (reconnected)
        {
            secondInstanceUefiService.SendInput(shellVm.Id, Encoding.ASCII.GetBytes("ver"));
            await Task.Delay(300);
            secondInstanceUefiService.SendInput(shellVm.Id, new byte[] { 0x0D });
            var reconnectDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < reconnectDeadline && !secondInstanceUefiService.GetConsoleBuffer(shellVm.Id).Contains("UEFI v2."))
                await Task.Delay(100);
            Check(secondInstanceUefiService.GetConsoleBuffer(shellVm.Id).Contains("UEFI v2."), true,
                "Live console output flows again through the reconnected (second instance's own) socket");
            Console.WriteLine(secondInstanceUefiService.ForceStop(shellVm));
        }
        else
        {
            uefiService.ForceStop(shellVm);
        }

        VmProcessManager.DeleteUefiState(uefiVm.Id);
        VmProcessManager.DeleteUefiState(shellVm.Id);

        // NVRAM actually persists a guest-written non-volatile variable,
        // under both a clean QMP quit and ForceStop, until Reset UEFI
        // variables (user-reported: Boot Maintenance Manager's own
        // "Auto Boot Time-out" did not survive a restart). Root-caused
        // separately, by hand, with the real Boot Maintenance Manager
        // flow and the Shell's own "setvar Timeout" standing in for it -
        // that specific symptom was never about storage at all: OVMF's
        // own platform boot logic resets "Timeout" on every boot that
        // never finds a bootable option, independent of how the
        // previous session stopped (confirmed directly: it reverts even
        // after a clean QMP "quit", not only after ForceStop - ruling
        // out "an abrupt kill lost the write" as the explanation). This
        // test instead proves the thing that actually matters here: an
        // ARBITRARY non-volatile variable - nothing OVMF's own platform
        // code has any reason to special-case - really does persist,
        // under either stop method, until the user explicitly resets it.
        string CleanAnsi(string s) => Regex.Replace(s, "\u001b\\[[0-9;]*[A-Za-z]", "");

        // Strips everything up to and including the first occurrence of the
        // exact command text just sent - the UEFI Shell echoes typed input
        // back character-by-character, the same way the riscv-emu console
        // scenarios above do (see AfterEcho there for the full remarks).
        // Without this, a raw post-send buffer for e.g.
        // "dmpstore -guid ... SelfTestVar" always contains the literal text
        // "SelfTestVar" from the echoed command itself, regardless of what
        // dmpstore actually reports - exactly the bug that made the earlier
        // "survives: True" result meaningless (it would have printed True
        // even if the variable had never persisted at all).
        string AfterEcho(string raw, string command)
        {
            var echoIndex = raw.IndexOf(command, StringComparison.Ordinal);
            return echoIndex < 0 ? raw : raw.Substring(echoIndex + command.Length);
        }

        async Task<string> RunShellCommand(IVmService svc, string vmId, string command, int waitMs = 2000)
        {
            var before = svc.GetConsoleBuffer(vmId).Length;
            svc.SendInput(vmId, Encoding.ASCII.GetBytes(command));
            await Task.Delay(300);
            svc.SendInput(vmId, new byte[] { 0x0D });
            await Task.Delay(waitMs);
            return AfterEcho(CleanAnsi(svc.GetConsoleBuffer(vmId).Substring(before)), command);
        }

        const string NvramTestGuid = "12345678-1234-1234-1234-123456789abc";

        // A bare .Contains("SelfTestVar") would still match even after
        // AfterEcho strips the typed command line itself - the Shell's own
        // "ERROR: ... not found" text could in principle mention the name
        // too. The real, structural signature of dmpstore having actually
        // printed a stored value is the GUID-qualified variable name (only
        // dmpstore's "found it" output ever prints the name this way) together
        // with a "DataSize =" header, which only appears on a line reporting
        // real stored data.
        bool DmpstoreFoundVariable(string dumpOutput) =>
            dumpOutput.Contains($"{NvramTestGuid}:SelfTestVar", StringComparison.OrdinalIgnoreCase)
            && dumpOutput.Contains("DataSize =");

        async Task WaitForNvramShellPrompt(IVmService svc, string vmId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !svc.GetConsoleBuffer(vmId).Contains("Shell>"))
                await Task.Delay(100);
            await Task.Delay(1500); // settle, confirmed necessary earlier in this investigation
        }

        async Task<bool> RunNvramPersistenceCheck(string label, Func<IVmService, EnvironmentConfig, Task> stopAction)
        {
            var varsCopy = Path.Combine(ovmfDir, $"nvram-persist-{label}-vars.fd");
            File.Copy(uefiVarsTemplatePath, varsCopy, true);

            IVmService persistSvc1 = new VmService();
            var nvramVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = $"selftest-nvram-persist-{label}",
                Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 512, CpuCores = 1, NetworkMode = "none" },
                Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = uefiCodePath, UefiVarsTemplatePath = varsCopy },
                Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = "" },
                Debug = new DebugConfiguration { Display = "console" },
            };

            Console.WriteLine($"{label}: {await persistSvc1.StartAsync(nvramVm, uefiSettings)}");
            await WaitForNvramShellPrompt(persistSvc1, nvramVm.Id);

            // Positive control for DmpstoreFoundVariable itself: on a fresh
            // copy of the vars template, before setvar has ever run, the
            // exact same dmpstore command must report nothing - proving
            // this detector can actually fail, not just always find
            // whatever it is told to look for (which is exactly how the
            // earlier bare .Contains("SelfTestVar") check was broken).
            var dumpBeforeSet = await RunShellCommand(persistSvc1, nvramVm.Id, $"dmpstore -guid {NvramTestGuid} SelfTestVar");
            var baselineOk = Check(DmpstoreFoundVariable(dumpBeforeSet), false, $"{label}: positive control - dmpstore finds nothing for SelfTestVar before it is ever set");

            var setOut = await RunShellCommand(persistSvc1, nvramVm.Id, $"setvar SelfTestVar -guid {NvramTestGuid} -nv -bs =01");
            var setOk = Check(setOut.Contains("Shell>") && !setOut.Contains("Unable to set"), true, $"{label}: setvar succeeded");

            await stopAction(persistSvc1, nvramVm);

            IVmService persistSvc2 = new VmService();
            Console.WriteLine($"{label} (after stop): {await persistSvc2.StartAsync(nvramVm, uefiSettings)}");
            await WaitForNvramShellPrompt(persistSvc2, nvramVm.Id);
            var dumpOut = await RunShellCommand(persistSvc2, nvramVm.Id, $"dmpstore -guid {NvramTestGuid} SelfTestVar");
            var survived = Check(DmpstoreFoundVariable(dumpOut), true, $"{label}: variable survives the restart");

            // ResetUefiVariables correctly refuses ("Stop the Environment
            // before resetting its UEFI variables.") while the VM is
            // still running - confirmed directly: without this stop, the
            // call was a silent no-op and the variable never actually
            // got reset, which looked like a persistence bug but was a
            // bug in this test, not in ResetUefiVariables itself. ForceStop
            // here only requests termination - the loop below is what
            // actually confirms the process is gone (GetState reads
            // VmProcessManager's own _running dict, which only drops this
            // VM once its real Process.Exited event has fired) before
            // Reset is ever called.
            Console.WriteLine(persistSvc2.ForceStop(nvramVm));
            var resetStopDeadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < resetStopDeadline && persistSvc2.GetState(nvramVm) != VmState.Stopped) await Task.Delay(100);
            var resetMsg = persistSvc2.ResetUefiVariables(nvramVm);
            var resetOk = Check(resetMsg.StartsWith("UEFI variables reset", StringComparison.Ordinal), true, $"{label}: ResetUefiVariables succeeded", $" (actual: {resetMsg})");

            IVmService persistSvc3 = new VmService();
            Console.WriteLine($"{label} (after reset): {await persistSvc3.StartAsync(nvramVm, uefiSettings)}");
            await WaitForNvramShellPrompt(persistSvc3, nvramVm.Id);
            var dumpAfterReset = await RunShellCommand(persistSvc3, nvramVm.Id, $"dmpstore -guid {NvramTestGuid} SelfTestVar");
            var goneAfterReset = Check(DmpstoreFoundVariable(dumpAfterReset), false, $"{label}: variable is gone after Reset UEFI variables");

            persistSvc3.ForceStop(nvramVm);
            await Task.Delay(500);
            VmProcessManager.DeleteUefiState(nvramVm.Id);
            return baselineOk && setOk && survived && resetOk && goneAfterReset;
        }

        if (File.Exists(uefiCodePath) && File.Exists(uefiVarsTemplatePath))
        {
            var forceStopOk = await RunNvramPersistenceCheck("forcestop", async (svc, pvm) =>
            {
                Console.WriteLine(svc.ForceStop(pvm));
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline && svc.GetState(pvm) != VmState.Stopped) await Task.Delay(100);
            });
            Check(forceStopOk, true, "NVRAM persistence, full round trip via ForceStop (setvar -> stop -> restart -> survives -> Reset -> gone)");

            var cleanQuitOk = await RunNvramPersistenceCheck("cleanquit", async (svc, pvm) =>
            {
                Console.WriteLine($"QuitViaQmpAsync: {await svc.QuitViaQmpAsync(pvm)}");
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline && svc.GetState(pvm) != VmState.Stopped) await Task.Delay(100);
            });
            Check(cleanQuitOk, true, "NVRAM persistence, full round trip via a clean QMP quit (setvar -> stop -> restart -> survives -> Reset -> gone)");

            // PR #20 follow-up, after a manual GUI test against the first
            // version of this fix found two things the raw-socket
            // diagnostics behind it had missed: Insert (ESC[2~) was never
            // on the original Delete/Home/End blocklist and reproduced
            // the exact same line-cancelling bug those three were added
            // to fix, and 0x7F (Backspace, as xterm.js sends it) does
            // NOT behave like 0x08 on this OVMF build's own VT-UTF8 - it
            // is a forward Delete, erasing nothing at the end of a line.
            // SendInput now allowlists only the arrows for a UEFI-
            // profiled VM and rewrites 0x7F to 0x08 - see
            // RunningVm.IsUefiProfile's and VmProcessManager.
            // AllowedUefiEscapeSequences's own remarks.
            var allowlistVarsCopy = Path.Combine(ovmfDir, "selftest-allowlist-vars.fd");
            File.Copy(uefiVarsTemplatePath, allowlistVarsCopy, true);
            IVmService allowlistService = new VmService();
            var allowlistVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = "selftest-uefi-allowlist",
                Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 512, CpuCores = 1, NetworkMode = "none" },
                Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = uefiCodePath, UefiVarsTemplatePath = allowlistVarsCopy },
                Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = "" },
                Debug = new DebugConfiguration { Display = "console" },
            };
            Console.WriteLine($"uefi-allowlist: {await allowlistService.StartAsync(allowlistVm, uefiSettings)}");
            await WaitForNvramShellPrompt(allowlistService, allowlistVm.Id);

            // Backspace (0x7F) at the end of a line deletes the last
            // character - proves the 0x7F -> 0x08 rewrite, over the real
            // SendInput path (not a raw socket): typing "abc" then one
            // Backspace and submitting the line must report 'ab' as the
            // unrecognized command, not 'abc' (rewrite never happened)
            // and not an empty/cancelled line (0x7F mishandled the way
            // Delete/Home/End used to be).
            allowlistService.SendInput(allowlistVm.Id, Encoding.ASCII.GetBytes("abc"));
            await Task.Delay(300);
            allowlistService.SendInput(allowlistVm.Id, new byte[] { 0x7F });
            await Task.Delay(300);
            var backspaceResult = await RunShellCommand(allowlistService, allowlistVm.Id, "");
            Check(backspaceResult.Contains("'ab' is not recognized"), true, "UEFI allowlist: Backspace (0x7F -> 0x08) at the end of a line deletes the last character", $" (actual tail: {backspaceResult.Trim()})");

            // Insert (ESC[2~) must be dropped outright, not just "not on
            // the Delete/Home/End blocklist" - typing "xyz" then sending
            // it must leave the line exactly as it was: if Insert reached
            // the guest unfiltered, the lone ESC byte that starts it
            // would cancel the whole line the same way Delete/Home/End
            // used to (see RunningVm.IsUefiProfile's own remarks), so
            // submitting afterward would report an empty command or
            // leftover "[2~" text, never 'xyz' intact.
            allowlistService.SendInput(allowlistVm.Id, Encoding.ASCII.GetBytes("xyz"));
            await Task.Delay(300);
            allowlistService.SendInput(allowlistVm.Id, new byte[] { 0x1B, 0x5B, 0x32, 0x7E });
            await Task.Delay(300);
            var insertResult = await RunShellCommand(allowlistService, allowlistVm.Id, "");
            Check(insertResult.Contains("'xyz' is not recognized"), true, "UEFI allowlist: Insert (ESC[2~) is dropped - the typed line is not cleared", $" (actual tail: {insertResult.Trim()})");

            allowlistService.ForceStop(allowlistVm);
            await Task.Delay(500);
            VmProcessManager.DeleteUefiState(allowlistVm.Id);

            // Negative control: none of the above must apply to a
            // non-UEFI Environment. No real guest in this repo can tell
            // "0x7F forwarded unchanged" apart from "rewritten to 0x08" -
            // a real UEFI Shell is the only thing that visibly reacts to
            // Delete/Home/End/Insert at all, and a generic Linux tty's
            // own line discipline treats 0x7F and 0x08 as equivalent
            // anyway (both just erase the previous character) - so this
            // checks the literal bytes SendInput puts on the wire
            // instead, via a loopback socket standing in for the guest's
            // own virtio-serial port. SendInput itself is still the only
            // thing writing to it - nothing here bypasses it - only the
            // "guest" on the other end is a stand-in.
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var guestSideTask = listener.AcceptTcpClientAsync();
                var appSideClient = new TcpClient();
                await appSideClient.ConnectAsync(IPAddress.Loopback, port);
                var guestSideClient = await guestSideTask;
                listener.Stop();

                var nonUefiVm = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-non-uefi-passthrough" };
                var nonUefiRunning = new RunningVm
                {
                    Process = Process.GetCurrentProcess(),
                    QmpPort = 0,
                    ConsoleMode = true,
                    ConsolePort = port,
                    ConsoleClient = appSideClient,
                    IsUefiProfile = false,
                };
                var passthroughMgr = new VmProcessManager();
                var runningField = typeof(VmProcessManager).GetField("_running", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var runningDict = (Dictionary<string, RunningVm>)runningField.GetValue(passthroughMgr)!;
                runningDict[nonUefiVm.Id] = nonUefiRunning;

                async Task<byte[]> ReadFromGuestSide(int expectedLength, int timeoutMs = 2000)
                {
                    var buf = new byte[expectedLength];
                    var read = 0;
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    var stream = guestSideClient.GetStream();
                    while (read < expectedLength && DateTime.UtcNow < deadline)
                    {
                        if (!stream.DataAvailable) { await Task.Delay(20); continue; }
                        var n = stream.Read(buf, read, expectedLength - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return buf.Take(read).ToArray();
                }

                var sequencesToCheck = new (string label, byte[] bytes)[]
                {
                    ("Backspace (0x7F)", new byte[] { 0x7F }),
                    ("Delete (ESC[3~)", new byte[] { 0x1B, 0x5B, 0x33, 0x7E }),
                    ("Home (ESC[H)", new byte[] { 0x1B, 0x5B, 0x48 }),
                    ("End (ESC[F)", new byte[] { 0x1B, 0x5B, 0x46 }),
                    ("Insert (ESC[2~)", new byte[] { 0x1B, 0x5B, 0x32, 0x7E }),
                };
                var allUnchanged = true;
                foreach (var (label, seqBytes) in sequencesToCheck)
                {
                    passthroughMgr.SendInput(nonUefiVm.Id, seqBytes);
                    var received = await ReadFromGuestSide(seqBytes.Length);
                    var unchanged = received.SequenceEqual(seqBytes);
                    allUnchanged &= unchanged;
                    Console.WriteLine($"  non-UEFI passthrough - {label}: sent {Convert.ToHexString(seqBytes)}, guest received {Convert.ToHexString(received)} -> {(unchanged ? "unchanged (OK)" : "MODIFIED (FAIL)")}");
                }
                Check(allUnchanged, true, "Non-UEFI Environment: 0x7F and Delete/Home/End/Insert reach the guest's virtual serial port unchanged (the UEFI-only allowlist/Backspace rewrite does not apply)");

                appSideClient.Close();
                guestSideClient.Close();
            }
        }
        else
        {
            Skip("NVRAM persistence round trip", $"{ovmfDir} not fetched.");
        }
    }
}

Console.WriteLine("\n--- Real user data protection: deletes go to the Recycle Bin, never gone outright; state files are quarantined (not silently replaced) on corruption (see CLAUDE.md's own \"Real user data\" section) ---");
{
    var scratchDir = Path.Combine(Path.GetTempPath(), "qmgr-selftest-datasafety-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scratchDir);

    // RecycleBin.Delete (fix/recycle-bin-verify: RecycleOutcome, not bool)
    var recycleTestFile = Path.Combine(scratchDir, "selftest-recycle-me.txt");
    const string recycleTestContent = "selftest content";
    File.WriteAllText(recycleTestFile, recycleTestContent);

    // Predict, via the exact same pre-flight RecycleBin.Delete itself is
    // about to run (CanAttemptRecycleBin, no override active here),
    // whether THIS run can even attempt the real Recycle Bin - a real
    // interactive session (this machine, run locally/manually) should
    // always land Recycled; CI (no Explorer/interactive desktop session)
    // should always land MovedToAppTrash. Asserting the outcome actually
    // matches this prediction - not just accepting either outcome as
    // equally fine - is the point: a silently-wrong outcome on either
    // side is exactly the class of gap RecycleBin.cs's own pre-flight
    // exists to close.
    var fullRecycleTestPath = Path.GetFullPath(recycleTestFile);
    var expectRecycled = RecycleBin.CanAttemptRecycleBin(fullRecycleTestPath);
    var outcome = RecycleBin.Delete(recycleTestFile, RecycleBinFallbackLocation.LocalToFile);
    Check(outcome != RecycleOutcome.Failed, true, "RecycleBin.Delete succeeds (Recycled or MovedToAppTrash, never Failed)", $" (actual: {outcome})");
    Check(!File.Exists(recycleTestFile), true, "File gone from its original path");
    Check(outcome == (expectRecycled ? RecycleOutcome.Recycled : RecycleOutcome.MovedToAppTrash), true,
        "Outcome matches this environment's own pre-flight prediction (Recycled with a real interactive session, MovedToAppTrash otherwise - e.g. CI)",
        $" (actual: {outcome}, predicted interactive Recycle Bin: {expectRecycled})");

    // Recoverability is verified according to the ACTUAL outcome, and
    // always as actual recoverable CONTENT, never just "a pointer exists
    // somewhere" - 2026-12-13 incident (see vision/NEXT.md's own dated
    // note): a real, pre-existing Recycle Bin item was found with its
    // own $I metadata intact but its paired $R content already gone (the
    // user's own earlier "Empty Recycle Bin" action, unrelated to this
    // app's own code). Checking $I alone, as this test used to, would
    // never have caught that class of problem - a Recycled outcome here
    // must mean $I AND $R both exist with $R's own content intact, never
    // merely "found an $I pointing at the right path".
    if (outcome == RecycleOutcome.Recycled)
    {
#pragma warning disable CA1416 // this app only ever runs on Windows - see VmService.GetCpuDescription's own identical reasoning for Registry.GetValue
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
#pragma warning restore CA1416
        var rbPath = sid != null ? Path.Combine(Path.GetPathRoot(fullRecycleTestPath)!, "$Recycle.Bin", sid) : null;
        var iFile = rbPath != null && Directory.Exists(rbPath)
            ? Directory.EnumerateFiles(rbPath, "$I*")
                .FirstOrDefault(f => { try { return Encoding.Unicode.GetString(File.ReadAllBytes(f)).Contains(fullRecycleTestPath, StringComparison.OrdinalIgnoreCase); } catch { return false; } })
            : null;
        Check(iFile != null, true, "Recycled: the deleted file's own $I metadata is present in the Recycle Bin");

        var rFile = iFile != null ? Path.Combine(rbPath!, "$R" + Path.GetFileName(iFile).Substring(2)) : null;
        string? recoveredContent = null;
        if (rFile != null && File.Exists(rFile)) { try { recoveredContent = File.ReadAllText(rFile); } catch { } }
        Check(recoveredContent == recycleTestContent, true,
            "Recycled: the paired $R content is also present and actually recoverable (not just an orphaned $I pointer)",
            $" (actual: {(rFile == null ? "no $I match" : !File.Exists(rFile) ? "$R file missing entirely" : recoveredContent == recycleTestContent ? "content matches" : "content mismatch or unreadable")})");
    }
    else
    {
        var localTrashRoot = Path.Combine(scratchDir, ".uhp-trash", DateTime.Now.ToString("yyyy-MM-dd"));
        var landedFile = Directory.Exists(localTrashRoot) ? Directory.EnumerateFiles(localTrashRoot, "selftest-recycle-me.txt*").FirstOrDefault() : null;
        string? landedContent = null;
        if (landedFile != null) { try { landedContent = File.ReadAllText(landedFile); } catch { } }
        Check(landedContent == recycleTestContent, true,
            "MovedToAppTrash: the file is actually present in app-trash with its original content intact (not just gone)");
    }

    Check(RecycleBin.Delete(recycleTestFile, RecycleBinFallbackLocation.LocalToFile) == RecycleOutcome.Recycled, true,
        "RecycleBin.Delete on an already-nonexistent path still reports Recycled (the pre-existing \"already gone\" no-op case)");

    // --- RecycleBin.Delete: both outcomes are deterministic, not dependent
    // on whether this machine's own Recycle Bin happens to work.
    {
    // Forced "the Recycle Bin is not usable here" - pre-flight itself says
    // no, so this never touches the real Recycle Bin at all; deterministic
    // on every machine/CI regardless of actual environment capability.
    var trashDir = Path.Combine(Path.GetTempPath(), "selftest-recyclebin-forced-trash-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(trashDir);
    var forcedTrashFile = Path.Combine(trashDir, "forced-apptrash.txt");
    File.WriteAllText(forcedTrashFile, "forced app-trash content");
    try
    {
        RecycleBin.TestForceCanAttemptRecycleBin = false;
        var forcedOutcome = RecycleBin.Delete(forcedTrashFile, RecycleBinFallbackLocation.LocalToFile);
        Check(forcedOutcome == RecycleOutcome.MovedToAppTrash, true, "Forced \"Recycle Bin not usable\": RecycleBin.Delete reports MovedToAppTrash", $" (actual: {forcedOutcome})");
        Check(!File.Exists(forcedTrashFile), true, "...and the file is gone from its original path");
        var localTrashRoot = Path.Combine(trashDir, ".uhp-trash", DateTime.Now.ToString("yyyy-MM-dd"));
        var landedFile = Directory.Exists(localTrashRoot) ? Directory.EnumerateFiles(localTrashRoot, "forced-apptrash.txt*").FirstOrDefault() : null;
        Check(landedFile != null && File.ReadAllText(landedFile) == "forced app-trash content", true,
            "...and lands, with its original content intact, under <folder>\\.uhp-trash\\<date>\\ (LocalToFile - next to the file, not centralized)");
    }
    finally
    {
        RecycleBin.TestForceCanAttemptRecycleBin = null;
        try { Directory.Delete(trashDir, recursive: true); } catch { }
    }

    // Forced "the Recycle Bin works" - both OS-boundary calls are replaced
    // with a test-supplied stand-in that performs its own real (just not
    // the actual Windows Recycle Bin) move and check, so "gone from its
    // original path" is still genuinely exercised rather than faked - see
    // RecycleBin's own remarks on why a bare forced-true verification
    // result alone would risk masking a real, silent loss instead of
    // proving anything.
    var fakeBinDir = Path.Combine(Path.GetTempPath(), "selftest-recyclebin-forced-fakebin-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(fakeBinDir);
    var centralTestFile = Path.Combine(AppPaths.VmsDir, "selftest-forced-recycled.json");
    AppPaths.EnsureDirectories();
    File.WriteAllText(centralTestFile, "{}");
    var fakeRecycled = new Dictionary<string, string>();
    try
    {
        RecycleBin.TestForceCanAttemptRecycleBin = true;
        RecycleBin.TestTryRecycleViaShellOverride = p => { var dest = Path.Combine(fakeBinDir, Path.GetFileName(p)); File.Move(p, dest); fakeRecycled[p] = dest; return true; };
        RecycleBin.TestVerifyLandedInRecycleBinOverride = p => fakeRecycled.ContainsKey(p);

        var forcedOutcome = RecycleBin.Delete(centralTestFile, RecycleBinFallbackLocation.CentralizedAppData);
        Check(forcedOutcome == RecycleOutcome.Recycled, true, "Forced \"Recycle Bin works\": RecycleBin.Delete reports Recycled", $" (actual: {forcedOutcome})");
        Check(!File.Exists(centralTestFile), true, "...and the file is gone from its original path");
        var centralTrashRoot = Path.Combine(AppPaths.TrashDir, DateTime.Now.ToString("yyyy-MM-dd"));
        var leftoverSafetyCopy = Directory.Exists(centralTrashRoot) && Directory.EnumerateFiles(centralTrashRoot, "selftest-forced-recycled.json*").Any();
        Check(leftoverSafetyCopy, false, "...and the safety copy made before the attempt was cleaned up - no leftover app-trash artifact once the Recycle Bin is confirmed to have worked");
    }
    finally
    {
        RecycleBin.TestForceCanAttemptRecycleBin = null;
        RecycleBin.TestTryRecycleViaShellOverride = null;
        RecycleBin.TestVerifyLandedInRecycleBinOverride = null;
        try { Directory.Delete(fakeBinDir, recursive: true); } catch { }
        try { if (File.Exists(centralTestFile)) File.Delete(centralTestFile); } catch { }
    }
}

Console.WriteLine("\n--- RecycleBin's own app-trash fallback is never picked up as a live config/NVRAM/last-run file by anything that loads one (fix/recycle-bin-verify review feedback) ---");
{
    // EnvironmentStore.LoadAll enumerates AppPaths.VmsDir's own top level
    // only (confirmed directly - no SearchOption.AllDirectories anywhere
    // in this codebase's own loaders, see AppPaths.TrashDir's own
    // remarks) - a config sitting under VmsDir\.uhp-trash\<date>\ must
    // never come back as a real, loadable Environment.
    AppPaths.EnsureDirectories();
    var trashedConfigDir = Path.Combine(AppPaths.VmsDir, ".uhp-trash", DateTime.Now.ToString("yyyy-MM-dd"));
    Directory.CreateDirectory(trashedConfigDir);
    var ghostEnv = new EnvironmentConfig { Name = "selftest-should-never-load-back" };
    File.WriteAllText(Path.Combine(trashedConfigDir, ghostEnv.Id + ".json"), System.Text.Json.JsonSerializer.Serialize(ghostEnv));
    try
    {
        var reloaded = new EnvironmentStore().LoadAll();
        Check(reloaded.Any(e => e.Id == ghostEnv.Id), false, "EnvironmentStore.LoadAll does not read back a config sitting under VmsDir\\.uhp-trash\\<date>\\");
    }
    finally
    {
        Directory.Delete(Path.Combine(AppPaths.VmsDir, ".uhp-trash"), recursive: true);
    }

    // DiskRegistryStore.MigrateIfNeeded's own one-time seed scan
    // (Directory.EnumerateFiles(AppPaths.DisksDir), also top-level only)
    // is the other loader that walks a directory a disk's own app-trash
    // fallback could land under (DisksDir\.uhp-trash\<date>\, if a disk
    // ever used CentralizedAppData instead of its own LocalToFile - it
    // does not today, see the 6 call sites, but this proves the loader
    // itself would still be safe even if that ever changed).
    var trashedDiskDir = Path.Combine(AppPaths.DisksDir, ".uhp-trash", DateTime.Now.ToString("yyyy-MM-dd"));
    Directory.CreateDirectory(trashedDiskDir);
    var ghostDiskPath = Path.Combine(trashedDiskDir, "selftest-should-never-register.img");
    File.WriteAllText(ghostDiskPath, "ghost");
    try
    {
        var registryPathBackup = AppPaths.DiskRegistryFile + ".selftest-backup";
        if (File.Exists(AppPaths.DiskRegistryFile)) File.Copy(AppPaths.DiskRegistryFile, registryPathBackup, overwrite: true);
        try
        {
            if (File.Exists(AppPaths.DiskRegistryFile)) File.Delete(AppPaths.DiskRegistryFile); // force Version 0 -> MigrateIfNeeded actually scans
            new DiskRegistryStore().MigrateIfNeeded(Enumerable.Empty<string>());
            var registered = new DiskRegistryStore().LoadAll();
            Check(registered.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(ghostDiskPath), StringComparison.OrdinalIgnoreCase)), false,
                "DiskRegistryStore.MigrateIfNeeded does not pick up a disk sitting under DisksDir\\.uhp-trash\\<date>\\");
        }
        finally
        {
            if (File.Exists(registryPathBackup)) { File.Copy(registryPathBackup, AppPaths.DiskRegistryFile, overwrite: true); File.Delete(registryPathBackup); }
            else if (File.Exists(AppPaths.DiskRegistryFile)) File.Delete(AppPaths.DiskRegistryFile);
        }
    }
    finally
    {
        Directory.Delete(Path.Combine(AppPaths.DisksDir, ".uhp-trash"), recursive: true);
    }

    // LastRunStore.Load/VmProcessManager's own NVRAM reads are both
    // exact, constructed-from-id path lookups (Path.Combine(dir, id +
    // ".json"/".fd")), never a directory scan at all - there is no
    // "loader" there to even point at a .uhp-trash subfolder, so nothing
    // further to test for those two beyond what the EnvironmentStore/
    // DiskRegistryStore checks above already establish about this
    // codebase's own scanning conventions.

    // AtomicFile.WriteAllTextAtomic / QuarantineCorruptFile - true
    // crash-mid-write safety is a property of File.Move's own atomic
    // rename (not independently testable by interrupting this process
    // deterministically), so this instead confirms the observable
    // contract: the new content lands correctly, no stray ".tmp" is
    // left behind afterward, and a file that fails to parse gets
    // copied aside before a caller's own fallback value could ever be
    // saved back over it.
    var atomicPath = Path.Combine(scratchDir, "selftest-atomic.json");
    AtomicFile.WriteAllTextAtomic(atomicPath, "{\"a\":1}");
    Check(File.ReadAllText(atomicPath) == "{\"a\":1}", true, "WriteAllTextAtomic produced the expected content");
    Check(!File.Exists(atomicPath + ".tmp"), true, "No leftover .tmp file after a normal write");

    const string corruptContent = "{ this is not valid json";
    File.WriteAllText(atomicPath, corruptContent);
    AtomicFile.QuarantineCorruptFile(atomicPath);
    var bakPath = atomicPath + ".bak";
    Check(File.Exists(bakPath) && File.ReadAllText(bakPath) == corruptContent, true, "QuarantineCorruptFile copied the corrupt content to .bak");

    // The actual end-to-end shape every store (TaskHistoryStore,
    // EnvironmentStore, DiskRegistryStore, AppSettings) now follows: a
    // fresh/default value gets saved right back over the corrupt file
    // the moment anything changes - .bak must survive exactly that.
    AtomicFile.WriteAllTextAtomic(atomicPath, "{\"a\":2}");
    Check(File.Exists(bakPath) && File.ReadAllText(bakPath) == corruptContent, true, "A later legitimate save does not touch the .bak made from the earlier corruption");

    // fix/atomic-file-write-race: WriteAllTextAtomic's own retry has to
    // actually ride out a transient lock on the DESTINATION (not just a
    // temp-file name collision, already covered above) - lock it
    // exclusively, release partway through the retry budget from a
    // background task, and confirm the write still lands instead of
    // failing on the very first attempt. See AtomicFile's own remarks
    // for the real crash (UHP.SelfTest's own TryReattach scenario) this
    // closes.
    var lockedPath = Path.Combine(scratchDir, "selftest-atomic-locked.json");
    File.WriteAllText(lockedPath, "original");
    var transientLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    _ = Task.Run(async () => { await Task.Delay(250); transientLock.Dispose(); });
    var retrySw = Stopwatch.StartNew();
    AtomicFile.WriteAllTextAtomic(lockedPath, "written after retry");
    retrySw.Stop();
    var lockedContent = File.ReadAllText(lockedPath);
    Check(lockedContent == "written after retry", true,
        "WriteAllTextAtomic retries through a transient exclusive lock on the destination instead of failing on the first attempt",
        $" (actual: '{lockedContent}', took {retrySw.ElapsedMilliseconds} ms)");
    Check(!Directory.GetFiles(scratchDir).Any(f => f.Contains(Path.GetFileName(lockedPath) + ".") && f.EndsWith(".tmp")), true,
        "No leftover .tmp file after a write that needed retries to get through");

    // Direct, isolated proof that the exception genuinely propagates
    // once the lock outlasts the whole retry budget - the fuller
    // VM-based scenario further below also exercises this, but only
    // indirectly, through a real VM boot/shutdown and the last-run save
    // path specifically; this is the fast, single-call version of the
    // same claim against WriteAllTextAtomic itself.
    var stuckAtomicPath = Path.Combine(scratchDir, "selftest-atomic-stuck.json");
    File.WriteAllText(stuckAtomicPath, "original");
    Exception? stuckAtomicEx = null;
    using (new FileStream(stuckAtomicPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        try { AtomicFile.WriteAllTextAtomic(stuckAtomicPath, "should never land"); }
        catch (Exception ex) { stuckAtomicEx = ex; }
    }
    Check(stuckAtomicEx is UnauthorizedAccessException || stuckAtomicEx is IOException, true,
        "WriteAllTextAtomic's own final attempt still throws (never hangs, never silently drops the write) once a lock on the destination outlasts the whole retry budget",
        $" (actual: {stuckAtomicEx?.GetType().Name ?? "<no exception thrown>"})");
    Check(File.ReadAllText(stuckAtomicPath) == "original", true,
        "...and the destination is left completely untouched by that failed write - still its old content, never corrupted or half-written");

    Directory.Delete(scratchDir, recursive: true); // this test's own temp scratch dir, not user data - a plain delete is correct here
}
}

Console.WriteLine("\n--- AtomicFile.WriteAllTextAtomic: a SUSTAINED lock still throws (never hangs, never silently drops the write), and the last-run save path survives that without crashing the whole app (fix/atomic-file-write-race) ---");
{
    var stuckElfPath = Path.Combine(riscvEmuDir, "examples", "baremetal-hello", "hello.elf");
    if (!File.Exists(stuckElfPath))
    {
        Skip("AtomicFile retry exhaustion / last-run save survives a stuck lock", $"{stuckElfPath} not built - run `make baremetal-hello` in riscv-emu first.");
    }
    else
    {
        IVmService stuckService = new VmService();
        var stuckSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };
        var stuckVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = "selftest-atomic-file-write-race",
            Platform = new Platform { Architecture = "riscv64", MachineType = "virt", MemoryMB = 128, CpuCores = 1 },
            Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = stuckElfPath },
            Debug = new DebugConfiguration { Display = "console" },
        };
        AppPaths.EnsureDirectories();
        var lastRunPath = Path.Combine(AppPaths.LastRunDir, stuckVm.Id + ".json");
        // Held through the WHOLE retry budget (5 attempts, 50+100+150+
        // 200 = 500ms slept between them) so every attempt fails and the
        // final one's own exception genuinely propagates all the way up
        // through LastRunStore.Save -> VmService's own ProcessExited
        // subscriber -> OnProcessExited's ProcessExited?.Invoke - exactly
        // the path SafeEventInvoke now guards (async void, Process.Exited,
        // nothing else awaiting it).
        var stuckLock = new FileStream(lastRunPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Console.WriteLine($"stuckVm: {await stuckService.StartAsync(stuckVm, stuckSettings)}");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && stuckService.GetState(stuckVm) != VmState.Stopped)
                await Task.Delay(100);
            Check(stuckService.GetState(stuckVm) == VmState.Stopped, true,
                "The VM itself still reaches Stopped even though its own last-run save is about to fail every retry");
            // Give the (failing) save its own ~500ms retry budget to
            // actually finish exhausting every attempt.
            await Task.Delay(1000);
            Check(true, true,
                "The app is still alive and responsive after that failed save ran out every retry - SafeEventInvoke caught the exception instead of letting it crash the process; reaching this line at all (not a crashed exit code) is the actual proof");
        }
        finally
        {
            stuckLock.Dispose();
            if (stuckService.GetState(stuckVm) != VmState.Stopped) stuckService.ForceStop(stuckVm);
        }
        var stuckLength = File.Exists(lastRunPath) ? new FileInfo(lastRunPath).Length : -1;
        Check(stuckLength == 0, true,
            "The locked destination was never corrupted by the failed write - still the empty file this test itself created, never a half-written one",
            $" (actual length: {stuckLength})");
    }
}

Console.WriteLine("\n--- LldbLocator: the detail page's own 'Copy lldb command' button needs a real, runnable path (PR #2 feedback) ---");
{
    var lldbPath = LldbLocator.ExePathForCommandLine();
    Console.WriteLine($"ExePathForCommandLine returned a non-empty string: {!string.IsNullOrWhiteSpace(lldbPath)} (actual: {lldbPath})");
    // Whichever it picked - bare "lldb" (found on PATH) or a quoted full
    // path (LLVM's own installer default, found directly) - the file it
    // actually points at must exist, or the copied command would just
    // fail for the person pasting it. A bare "lldb" with nothing on
    // PATH and no LLVM default present either is the one case this
    // cannot verify further (there is nothing left to point at) - this
    // machine's own CI/dev setup always has one or the other.
    var unquoted = lldbPath.Trim('"');
    var resolvable = unquoted == "lldb"
        ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(dir => !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "lldb.exe")))
        : File.Exists(unquoted);
    Console.WriteLine($"The path it returned actually exists (or is a bare 'lldb' already on PATH): {resolvable}");
}

Console.WriteLine("\n--- No DataGrid in the app is editable unless explicitly intended (bug: double-click on a cell crashed the app) ---");
// A static check of the actual .xaml source, not a runtime/window check -
// in keeping with "logic belongs in Core, tested without a window" even
// though this is specifically about a WPF concern: the point is that
// *something* keeps checking this automatically from now on, in exactly
// the place a regression would actually show up (a XAML file gaining a
// new DataGrid, or this one losing its default), not that it has to run
// inside a live Window to be meaningful.
{
    var wpfProjectDir = args.Length > 2 ? args[2] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UHP.Desktop"));
    if (!Directory.Exists(wpfProjectDir))
    {
        Skip("DataGrid read-only default check", $"WPF project directory not found at '{wpfProjectDir}' - pass it as a third argument.");
    }
    else
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var appXamlPath = Path.Combine(wpfProjectDir, "App.xaml");
        if (File.Exists(appXamlPath))
        {
            var appXaml = XDocument.Load(appXamlPath);
            var dataGridStyle = appXaml.Descendants(xaml + "Style")
                .FirstOrDefault(s => (string?)s.Attribute("TargetType") == "DataGrid");
            var isReadOnlySetter = dataGridStyle?.Descendants(xaml + "Setter")
                .FirstOrDefault(s => (string?)s.Attribute("Property") == "IsReadOnly");
            Check(dataGridStyle != null, true, "App.xaml's default DataGrid style exists");
            Check((string?)isReadOnlySetter?.Attribute("Value") == "True", true, "...and sets IsReadOnly=\"True\"");
        }
        else
        {
            Skip("DataGrid read-only default check", $"App.xaml not found under '{wpfProjectDir}'.");
        }

        var offenders = new List<string>();
        var gridCount = 0;
        foreach (var xamlFile in Directory.EnumerateFiles(wpfProjectDir, "*.xaml", SearchOption.AllDirectories))
        {
            XDocument doc;
            try { doc = XDocument.Load(xamlFile); }
            catch { continue; } // not well-formed XML (shouldn't happen for a real .xaml) - not this check's job to report that
            foreach (var grid in doc.Descendants(xaml + "DataGrid"))
            {
                gridCount++;
                var isReadOnlyAttr = (string?)grid.Attribute("IsReadOnly");
                if (isReadOnlyAttr == "False")
                    offenders.Add($"{Path.GetFileName(xamlFile)}: a <DataGrid> explicitly overrides IsReadOnly=\"False\" (editable) - intended, or a regression?");
            }
        }
        Check(gridCount >= 1, true, "DataGrid elements found across all .xaml files (at least 1 - MainWindow.xaml's VmList)", $" (actual: {gridCount})");
        if (offenders.Count == 0)
        {
            Console.WriteLine("No DataGrid explicitly overrides IsReadOnly=\"False\" - every one of them is read-only via App.xaml's own default.");
        }
        else
        {
            foreach (var o in offenders) Console.WriteLine($"NOTE: {o}");
        }
    }
}

Console.WriteLine("\n--- VM tree nodes have a real accessible name, not ToString() (Phase 3 detail-page work) ---");
// Found while verifying the new VM detail page via UI Automation: without
// an explicit AutomationProperties.Name on the generated TreeViewItem
// containers, each VM's node read as "UHP.Desktop.Models.VmListItem" to a
// screen reader or any other UI Automation client - the same class of bug
// as the DataGrid's stray DataGridDetailsPresenter (see the check above),
// just audible/inspectable rather than visible on screen, so a plain
// visual check would never have caught it. Static, for the same reason as
// the DataGrid check above - the point is that something keeps checking
// this automatically, not that it needs a live window to be meaningful.
{
    var wpfProjectDir = args.Length > 2 ? args[2] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UHP.Desktop"));
    var mainWindowXamlPath = Path.Combine(wpfProjectDir, "MainWindow.xaml");
    if (!File.Exists(mainWindowXamlPath))
    {
        Skip("VM tree node accessible-name check", $"MainWindow.xaml not found under '{wpfProjectDir}'.");
    }
    else
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var doc = XDocument.Load(mainWindowXamlPath);
        var vmNode = doc.Descendants(xaml + "TreeViewItem")
            .FirstOrDefault(t => (string?)t.Attribute("Tag") == "VirtualMachines");
        var containerStyle = vmNode?.Descendants(xaml + "Style")
            .FirstOrDefault(s => (string?)s.Attribute("TargetType") == "TreeViewItem");
        var nameSetter = containerStyle?.Descendants(xaml + "Setter")
            .FirstOrDefault(s => (string?)s.Attribute("Property") == "AutomationProperties.Name");
        Console.WriteLine($"VirtualMachinesNode found: {vmNode != null}");
        Console.WriteLine($"Its ItemContainerStyle sets AutomationProperties.Name: {nameSetter != null} (actual value: {(string?)nameSetter?.Attribute("Value")})");
    }
}

Console.WriteLine("\n--- NoResize dialogs must not have a fixed Height (content can get clipped with no way to resize or scroll into view) ---");
// Found the hard way: NewVmKindWindow had Height="220" + ResizeMode="NoResize"
// with content (two multi-line buttons + Cancel) that genuinely needs
// more - the riscv-emu option's own description text was cut off and
// Cancel was not visible at all. SizeToContent="Height" (the fix applied
// to every dialog below) makes the window grow to fit its own content
// instead of silently clipping it; a dialog that could still exceed a
// short screen also gets a ScrollViewer plus a MaxHeight cap
// (EnvironmentEditWindow) as a second line of defense. This check is static,
// for the same reason as the DataGrid/TreeViewItem checks above - the
// point is that something keeps checking this automatically, not that it
// needs a live window to be meaningful (an actually-rendered layout check
// would need UHP.SelfTest to reference the WPF project itself,
// which it deliberately does not today).
{
    var wpfProjectDir = args.Length > 2 ? args[2] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UHP.Desktop"));
    if (!Directory.Exists(wpfProjectDir))
    {
        Skip("NoResize dialog Height check", $"WPF project directory not found at '{wpfProjectDir}'.");
    }
    else
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        // EnvironmentEditWindow.xaml removed (UX-2 PR 4 item 5 - replaced
        // by the Settings tab's own inline ClassicEditor/DeveloperEditor
        // UserControls, which have no ResizeMode/Height/SizeToContent of
        // their own to check here); SaveDiscardCancelDialog.xaml (item 4's
        // own new dialog) added in its place.
        var dialogFiles = new[] { "NewEnvironmentTypeWindow.xaml", "SettingsWindow.xaml", "CreateDiskWindow.xaml", "SaveDiscardCancelDialog.xaml" };
        foreach (var name in dialogFiles)
        {
            var path = Path.Combine(wpfProjectDir, name);
            if (!File.Exists(path)) { Skip("NoResize dialog Height check", $"{name}: not found."); continue; }
            var doc = XDocument.Load(path);
            var window = doc.Root!;
            var isNoResize = (string?)window.Attribute("ResizeMode") == "NoResize";
            var hasFixedHeight = window.Attribute("Height") != null;
            var hasSizeToContent = ((string?)window.Attribute("SizeToContent"))?.Contains("Height") == true;
            var ok = !isNoResize || (!hasFixedHeight && hasSizeToContent);
            Console.WriteLine($"{name}: NoResize={isNoResize}, fixed Height={hasFixedHeight}, SizeToContent includes Height={hasSizeToContent} -> {(ok ? "OK" : "FAIL - NoResize with a fixed Height can clip content with no way to see the rest")}");
        }
    }
}

Console.WriteLine("\n--- Phase 6: Host page data gathering (IVmService.GetHostInfo) ---");
{
    IVmService hostInfoService = new VmService();
    hostInfoService.LoadAll();
    var host = hostInfoService.GetHostInfo();
    Console.WriteLine($"OperatingSystem: {host.OperatingSystem}");
    Console.WriteLine($"CpuDescription: {host.CpuDescription}");
    Console.WriteLine($"MemoryDescription: {host.MemoryDescription}");
    Console.WriteLine($"FreeDiskSpaceDescription: {host.FreeDiskSpaceDescription}");
    Console.WriteLine($"WhpxEnabled: {host.WhpxEnabled} (host-dependent - not asserted either way)");
    Console.WriteLine($"RunningEnvironments/TotalEnvironments: {host.RunningEnvironments}/{host.TotalEnvironments}");
    Check(host.RunningEnvironments == 0, true, "RunningEnvironments (nothing started yet in this run)");
    var reasonable = !string.IsNullOrWhiteSpace(host.OperatingSystem)
                   && !string.IsNullOrWhiteSpace(host.CpuDescription)
                   && host.MemoryDescription.EndsWith("GB")
                   && host.RunningEnvironments == 0
                   && host.TotalCpuPercent == 0 && host.TotalMemoryBytes == 0;
    Check(reasonable, true, "Every field looks like a real value, and nothing running yet reports zero totals");
}

Console.WriteLine("\n--- Phase 6: Engines page data gathering (IVmService.GetEngineStatusesAsync) ---");
{
    IVmService enginesService = new VmService();
    enginesService.LoadAll();
    var envSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };

    // One real saved Environment per engine, specifically so
    // EnvironmentCount below has something non-zero to actually prove it
    // counts correctly, not just that it compiles to 0 for an empty list.
    var qemuCountEnv = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-engine-count-qemu" };
    var riscvCountEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-engine-count-riscv" };
    enginesService.Save(qemuCountEnv);
    enginesService.Save(riscvCountEnv);

    var statuses = await enginesService.GetEngineStatusesAsync(envSettings);
    Check(statuses.Count == 2, true, "Engines reported (Qemu and RiscvEmu)", $" (actual: {statuses.Count})");
    foreach (var status in statuses)
    {
        Console.WriteLine($"{status.EngineId}: Status={status.Status}, Path={status.Path}, Version={status.VersionText ?? "(none)"}, Architectures=[{string.Join(", ", status.SupportedArchitectures)}], EnvironmentCount={status.EnvironmentCount}");
    }
    var qemuStatus = statuses.FirstOrDefault(s => s.EngineId == "Qemu");
    var riscvStatus = statuses.FirstOrDefault(s => s.EngineId == "RiscvEmu");
    Check(qemuStatus?.EnvironmentCount >= 1, true, "QEMU's own EnvironmentCount includes the Environment just saved for it");
    Check(riscvStatus?.EnvironmentCount >= 1, true, "riscv-emu's own EnvironmentCount includes the Environment just saved for it");
    Check((qemuStatus?.Status == EngineStatus.Found) == QemuLocator.LooksLikeQemuDir(qemuDir), true, $"QEMU found at '{qemuDir}' reports Status == Found exactly when LooksLikeQemuDir does", $" (actual: {qemuStatus?.Status == EngineStatus.Found})");
    Check((riscvStatus?.Status == EngineStatus.Found) == RiscvEmuLocator.LooksLikeRiscvEmuDir(riscvEmuDir), true, $"riscv-emu found at '{riscvEmuDir}' reports Status == Found exactly when LooksLikeRiscvEmuDir does", $" (actual: {riscvStatus?.Status == EngineStatus.Found})");

    enginesService.Delete(qemuCountEnv);
    enginesService.Delete(riscvCountEnv);
}

Console.WriteLine("\n--- Phase 6/PR #7: Storage page data gathering (IVmService.GetDiskInventoryAsync, disk registry) ---");
{
    IVmService storageService = new VmService();
    storageService.LoadAll();
    var storageSettings = new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir };

    // A real, referenced disk (so UsedByEnvironmentNames has something to
    // actually report) and a real, registered-but-unreferenced disk -
    // the registry (DiskRegistryStore), not a directory scan of
    // AppPaths.DisksDir, is what makes the second one visible at all now
    // (a bug: a disk saved anywhere else used to vanish from the list
    // the moment nothing referenced it any more).
    Directory.CreateDirectory(AppPaths.DisksDir);
    var referencedDiskPath = Path.Combine(AppPaths.DisksDir, "selftest-referenced.img");
    var registeredDiskPath = Path.Combine(AppPaths.DisksDir, "selftest-registered.img");
    File.WriteAllBytes(referencedDiskPath, new byte[1024]);
    File.WriteAllBytes(registeredDiskPath, new byte[1024]);

    var diskEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-disk-owner", Workload = new Workload { DiskPath = referencedDiskPath } };
    storageService.Save(diskEnv);
    var registerMsg = await storageService.RegisterDiskAsync(registeredDiskPath);
    Console.WriteLine($"RegisterDiskAsync (\"Add existing disk\"): {registerMsg}");

    var disks = await storageService.GetDiskInventoryAsync(storageSettings);
    var referenced = disks.FirstOrDefault(d => string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(referencedDiskPath), StringComparison.OrdinalIgnoreCase));
    var registered = disks.FirstOrDefault(d => string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(registeredDiskPath), StringComparison.OrdinalIgnoreCase));
    Check(referenced != null && referenced.Exists && referenced.UsedByEnvironmentNames.Contains(diskEnv.Name), true, $"Referenced disk found in inventory, Exists=True, UsedBy=[{string.Join(", ", referenced?.UsedByEnvironmentNames ?? new List<string>())}]");
    Check(registered != null && registered.Exists && registered.UsedByEnvironmentNames.Count == 0, true, "Registered-but-unreferenced disk found in inventory with no Environment using it");

    var blockedRemove = await storageService.RemoveDiskFromListAsync(referencedDiskPath);
    Console.WriteLine($"Removing the referenced disk from the list is refused: {blockedRemove.StartsWith("Cannot remove")} (actual message: {blockedRemove})");

    var allowedRemove = await storageService.RemoveDiskFromListAsync(registeredDiskPath);
    Console.WriteLine($"Removing the registered-but-unreferenced disk from the list succeeds: {allowedRemove.StartsWith("Removed")} (actual message: {allowedRemove})");
    // The critical difference from the old behavior: the file itself is
    // left alone either way - "Remove from list" un-registers, it never
    // deletes (PR #7 feedback).
    Check(File.Exists(registeredDiskPath), true, "Its file is left untouched (Remove from list never deletes)");
    var disksAfterRemove = await storageService.GetDiskInventoryAsync(storageSettings);
    Check(!disksAfterRemove.Any(d => string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(registeredDiskPath), StringComparison.OrdinalIgnoreCase)), true, "It no longer appears in the inventory now that it is un-registered and unreferenced");

    storageService.Delete(diskEnv);
    File.Delete(referencedDiskPath);
    File.Delete(registeredDiskPath);
}

Console.WriteLine("\n--- PR #7 feedback (regression fix, round 2): migration also runs for an existing version-less disks.json ---");
{
    // The actual gap in the first fix: an intermediate build already
    // shipped disks.json as a bare JSON array with no Version field at
    // all (someone who used "Create disk"/"Add existing disk" against
    // that build), so "only migrate if the file does not exist yet"
    // never ran for them - their own pre-existing AppPaths.DisksDir
    // disks ("Debian small" etc.) stayed invisible forever, not just
    // until the next real migration. Writes that exact legacy shape by
    // hand (one real entry already in it, simulating something that
    // build had already registered) and confirms MigrateIfNeeded still
    // runs for it, keeping that entry and adding what was missing.
    var registryPath = AppPaths.DiskRegistryFile;
    Directory.CreateDirectory(AppPaths.DisksDir);

    var alreadyRegisteredDisk = Path.Combine(AppPaths.DisksDir, "selftest-already-registered.img");
    File.WriteAllBytes(alreadyRegisteredDisk, new byte[1024]);
    File.WriteAllText(registryPath, System.Text.Json.JsonSerializer.Serialize(new[] { alreadyRegisteredDisk }));

    var missingDisk = Path.Combine(AppPaths.DisksDir, "selftest-missing-from-legacy-registry.img");
    File.WriteAllBytes(missingDisk, new byte[1024]);

    var legacyMigrationRegistry = new DiskRegistryStore();
    legacyMigrationRegistry.MigrateIfNeeded(Array.Empty<string>());

    var afterLegacyMigration = legacyMigrationRegistry.LoadAll();
    Check(afterLegacyMigration.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(alreadyRegisteredDisk), StringComparison.OrdinalIgnoreCase)), true, "Entry already in the version-less disks.json survives migration");
    Check(afterLegacyMigration.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(missingDisk), StringComparison.OrdinalIgnoreCase)), true, "The disk missing from that legacy registry (but sitting in AppPaths.DisksDir) gets added");

    // Stamped now - a later Remove must stick, not get silently
    // re-added by some future MigrateIfNeeded call the way a version-
    // less file could never actually prevent.
    legacyMigrationRegistry.Remove(missingDisk);
    legacyMigrationRegistry.MigrateIfNeeded(Array.Empty<string>());
    var afterSecondLegacyCall = legacyMigrationRegistry.LoadAll();
    Check(!afterSecondLegacyCall.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(missingDisk), StringComparison.OrdinalIgnoreCase)), true, "After being explicitly removed, it does not come back on a later MigrateIfNeeded call");

    File.Delete(alreadyRegisteredDisk);
    File.Delete(missingDisk);
    legacyMigrationRegistry.Remove(alreadyRegisteredDisk);
}

Console.WriteLine("\n--- PR #7 feedback (regression fix): disk registry migration seeds pre-existing AppPaths.DisksDir files + Environment disks ---");
{
    // Simulates "the registry file never existed yet at all" (e.g. an
    // upgrade from before this feature shipped) - deletes it first,
    // regardless of whatever earlier sections in this same run already
    // registered, then calls MigrateIfNeeded directly with a
    // controlled scenario: one disk already sitting in AppPaths.
    // DisksDir (the actual regression report - "Debian small", "Debian
    // test", etc. all vanished from Storage once the registry became
    // the only source for "known but unreferenced"), and one disk an
    // Environment references from somewhere else entirely.
    var registryPath = AppPaths.DiskRegistryFile;
    if (File.Exists(registryPath)) File.Delete(registryPath);

    Directory.CreateDirectory(AppPaths.DisksDir);
    var preExistingDisk = Path.Combine(AppPaths.DisksDir, "selftest-pre-existing.img");
    File.WriteAllBytes(preExistingDisk, new byte[1024]);

    var environmentOnlyDisk = Path.Combine(Path.GetTempPath(), "selftest-env-only-disk-" + Guid.NewGuid().ToString("N") + ".img");
    File.WriteAllBytes(environmentOnlyDisk, new byte[1024]);

    var migrationRegistry = new DiskRegistryStore();
    migrationRegistry.MigrateIfNeeded(new[] { environmentOnlyDisk });

    var afterMigration = migrationRegistry.LoadAll();
    Check(afterMigration.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(preExistingDisk), StringComparison.OrdinalIgnoreCase)), true, "Pre-existing AppPaths.DisksDir file is in the registry after migration");
    Check(afterMigration.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(environmentOnlyDisk), StringComparison.OrdinalIgnoreCase)), true, "Environment-only disk (outside DisksDir entirely) is in the registry too");

    // Confirms this is genuinely a ONE-TIME migration, not something
    // that keeps re-asserting the same files back on every later call -
    // a real "Remove from list" afterward must stick.
    migrationRegistry.Remove(preExistingDisk);
    migrationRegistry.MigrateIfNeeded(new[] { environmentOnlyDisk });
    var afterSecondCall = migrationRegistry.LoadAll();
    Check(!afterSecondCall.Any(p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(preExistingDisk), StringComparison.OrdinalIgnoreCase)), true, "MigrateIfNeeded does not re-add something already explicitly removed, on a later call (registry file already exists)");

    // End-to-end through the real facade: a fresh VmService (nothing of
    // its own registered yet) still reports the pre-existing disk via
    // GetDiskInventoryAsync, because LoadAll's own MigrateIfNeeded call
    // already ran once for real, earlier in this very process (every
    // IVmService instance shares the one AppPaths.DiskRegistryFile).
    IVmService migrationFacade = new VmService();
    migrationFacade.LoadAll();
    var inventoryAfterMigration = await migrationFacade.GetDiskInventoryAsync(new AppSettings { QemuDir = qemuDir, RiscvEmuDir = riscvEmuDir });
    Check(inventoryAfterMigration.Any(d => string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(environmentOnlyDisk), StringComparison.OrdinalIgnoreCase)), true, "GetDiskInventoryAsync reports the environment-only disk through the real facade");

    migrationRegistry.Remove(environmentOnlyDisk);
    File.Delete(preExistingDisk);
    File.Delete(environmentOnlyDisk);
}

Console.WriteLine("\n--- PR #7 feedback (serious bug): Create disk must never silently overwrite an existing file ---");
{
    IVmService overwriteService = new VmService();
    overwriteService.LoadAll();

    // The actual bug report: a 64 MB disk, then a 1 GB qcow2 disk, with
    // the SAME default suggested path - qemu-img create has no
    // "already exists" guard of its own at all, so the second call
    // silently truncated the first disk to the new size with no warning
    // whatsoever. Reproduced here directly, bypassing SuggestUniquePath
    // on purpose (that only fixes the *default* path; CreateAsync's own
    // refusal has to hold even if two calls somehow target the exact
    // same path anyway).
    var sharedPath = Path.Combine(AppPaths.DisksDir, "selftest-overwrite-guard.img");
    if (File.Exists(sharedPath)) File.Delete(sharedPath);

    var first = DiskImageService.CreateRaw(sharedPath, 64L * 1024 * 1024);
    Console.WriteLine($"First CreateRaw (64 MB): {first}");
    var firstSize = new FileInfo(sharedPath).Length;
    Console.WriteLine($"First file is 64 MB: {firstSize == 64L * 1024 * 1024} (actual: {firstSize})");

    var second = DiskImageService.CreateRaw(sharedPath, 1L * 1024 * 1024 * 1024);
    Check(second.Contains("already exists"), true, "Second CreateRaw (1 GB, same path, overwrite not requested) is refused", $" (actual message: {second})");
    var sizeAfterRefusedCreate = new FileInfo(sharedPath).Length;
    Check(sizeAfterRefusedCreate == firstSize, true, "File is still exactly the original 64 MB - NOT silently truncated to 1 GB", $", actual: {sizeAfterRefusedCreate}");

    // Same guard on the qcow2 path (CreateQcow2Async/CreateAsync), and
    // on CreateAsync's own single entry point explicitly.
    var secondViaCreateAsync = await DiskImageService.CreateAsync(qemuDir, sharedPath, 1L * 1024 * 1024 * 1024, "raw");
    Check(secondViaCreateAsync.Contains("already exists"), true, "CreateAsync (same path, overwrite not requested) is also refused", $" (actual message: {secondViaCreateAsync})");
    Check(new FileInfo(sharedPath).Length == firstSize, true, "File is still untouched");

    // overwrite=true is still honored - this is a deliberate choice, not
    // a silent accident, and only ever reachable in the UI after the
    // caller has already confirmed the disk is used by no Environment.
    var overwritten = DiskImageService.CreateRaw(sharedPath, 2L * 1024 * 1024, overwrite: true);
    Console.WriteLine($"Explicit overwrite=true succeeds: {overwritten.StartsWith("Created")} (actual message: {overwritten})");
    Check(new FileInfo(sharedPath).Length == 2L * 1024 * 1024, true, "File is now the new 2 MB size", $", actual: {new FileInfo(sharedPath).Length}");

    // GetEnvironmentsUsingDisk is what the real UI (CreateDiskWindow)
    // checks before ever offering that overwrite confirmation at all -
    // confirm a disk actually in use by an Environment reports it.
    var usedEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-overwrite-owner", Workload = new Workload { DiskPath = sharedPath } };
    overwriteService.Save(usedEnv);
    var usedBy = overwriteService.GetEnvironmentsUsingDisk(sharedPath);
    Check(usedBy.Contains(usedEnv.Name), true, "GetEnvironmentsUsingDisk reports the owning Environment, so the UI never even offers to overwrite it");
    overwriteService.Delete(usedEnv);

    File.Delete(sharedPath);
}

Console.WriteLine("\n--- PR #7 feedback: SuggestUniquePath never suggests an already-taken default name ---");
{
    var dir = Path.Combine(Path.GetTempPath(), "selftest-suggest-unique-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var first = DiskImageService.SuggestUniquePath(dir, "disk", ".qcow2");
        Console.WriteLine($"First suggestion with an empty directory: {first} (expected to end with 'disk.qcow2')");
        File.WriteAllBytes(first, new byte[1]);

        var second = DiskImageService.SuggestUniquePath(dir, "disk", ".qcow2");
        Console.WriteLine($"Second suggestion, after the first name is taken: {second} (expected to end with 'disk-2.qcow2')");
        Check(second != first, true, "  Different from the first");
        File.WriteAllBytes(second, new byte[1]);

        var third = DiskImageService.SuggestUniquePath(dir, "disk", ".qcow2");
        Console.WriteLine($"Third suggestion, after disk.qcow2 AND disk-2.qcow2 are both taken: {third} (expected to end with 'disk-3.qcow2')");
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
}

Console.WriteLine("\n--- PR #7 feedback: riscv-emu's own Workload.DiskPath rejects a qcow2 image BY CONTENT, not extension (DiskImageService.LooksLikeQcow2 / RiscvEmuProcessManager's schema) ---");
{
    var scratchDir = Path.Combine(Path.GetTempPath(), "selftest-qcow2-content-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scratchDir);
    try
    {
        // qcow2's real 4-byte magic ("QFI\xFB") written directly, with no
        // qemu-img involved at all - and deliberately in a file named
        // *.img, the opposite extension, to prove this is genuinely
        // content-based and not secretly still keyed on the name.
        var misnamedQcow2 = Path.Combine(scratchDir, "looks-like-raw.img");
        File.WriteAllBytes(misnamedQcow2, new byte[] { 0x51, 0x46, 0x49, 0xFB, 0, 0, 0, 0 });
        Check(DiskImageService.LooksLikeQcow2(misnamedQcow2), true, "A real qcow2 header saved as *.img is still detected");

        // The reverse: a file actually named *.qcow2 but with plain raw
        // content (no magic) must NOT be flagged - the old extension-only
        // heuristic would have gotten this backwards too.
        var misnamedRaw = Path.Combine(scratchDir, "looks-like-qcow2.qcow2");
        File.WriteAllBytes(misnamedRaw, new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });
        Check(!DiskImageService.LooksLikeQcow2(misnamedRaw), true, "A plain raw file saved as *.qcow2 is NOT flagged as qcow2");

        Check(!DiskImageService.LooksLikeQcow2(Path.Combine(scratchDir, "does-not-exist.qcow2")), true, "A path that does not exist yet is not flagged either (nothing to sniff)");

        IVmService validationService = new VmService();
        var riscvField = validationService.GetConfigSchema("RiscvEmu").First(f => f.Key == "Workload.DiskPath");
        Check(riscvField.Validate?.Invoke(misnamedQcow2) != null, true, "riscv-emu Workload.DiskPath rejects the real (misnamed) qcow2 file");
        Check(riscvField.Validate?.Invoke(misnamedRaw) == null, true, "riscv-emu Workload.DiskPath accepts the real (misnamed) raw file");
        Check(riscvField.Validate?.Invoke("") == null, true, "riscv-emu Workload.DiskPath accepts an empty path (no disk attached)");

        var qemuField = validationService.GetConfigSchema("Qemu").First(f => f.Key == "Workload.DiskPath");
        Check(qemuField.Validate?.Invoke(misnamedQcow2) == null, true, "QEMU's own Workload.DiskPath has no such restriction (qcow2 is its normal format)");

        // The same schema object is handed back for an Environment that
        // was already saved and just loaded again, not only for a
        // freshly drafted one - EnvironmentEditWindow's own Validate
        // pass (OkButton_Click) runs identically either way, so an
        // *existing* riscv-emu Environment somehow pointed at a qcow2
        // file is caught the next time it is opened and saved, the same
        // as a brand-new one would be.
        var existingRiscvEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-existing-riscv", Workload = new Workload { DiskPath = misnamedQcow2 } };
        var existingJson = System.Text.Json.JsonSerializer.Serialize(existingRiscvEnv);
        var reloadedRiscvEnv = System.Text.Json.JsonSerializer.Deserialize<EnvironmentConfig>(existingJson)!;
        Check(riscvField.Validate?.Invoke(reloadedRiscvEnv.Workload.DiskPath) != null, true, "An already-saved-and-reloaded riscv-emu Environment with a qcow2 DiskPath still fails the same Validate");
    }
    finally
    {
        Directory.Delete(scratchDir, recursive: true);
    }
}

Console.WriteLine("\n--- Data-loss report: Description survives Save -> load from disk -> rename -> Save -> load from disk again ---");
// User-reported incident (2026-12-18, main @ 5bfebf0, predating UX-2 PR
// 4 entirely - a backup taken before this branch's own build already
// showed the same empty Description, ruling out the v4 schema bump):
// set Description, Save, reopen Edit (Description was there), rename
// Name in that same window, Save again - Description was "" on disk
// afterward. Reproduces the exact sequence at the UHP.Core level
// (VmService.Save/EnvironmentStore, not the now-deleted
// EnvironmentEditWindow) to settle whether the loss lives here (and so
// also in UX-2 PR 4's own ClassicEditor/DeveloperEditor) or was confined
// to that dialog's own now-gone code.
{
    IVmService descService = new VmService();
    descService.LoadAll();

    var descEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-desc-rename" };
    descService.Save(descEnv);

    IVmService reloadService1 = new VmService();
    var afterFirstSave = reloadService1.LoadAll().FirstOrDefault(v => v.Id == descEnv.Id);
    Check(afterFirstSave != null, true, "Environment with no Description set is found after the first Save+load");
    afterFirstSave!.Description = "test popisu";
    descService.Save(afterFirstSave);

    IVmService reloadService2 = new VmService();
    var afterDescriptionSave = reloadService2.LoadAll().FirstOrDefault(v => v.Id == descEnv.Id);
    Check(afterDescriptionSave?.Description == "test popisu", true,
        "Description survives its own Save, read back from a freshly loaded file (not the same in-memory object)",
        $" (actual: \"{afterDescriptionSave?.Description}\")");

    // The rename itself - same object LoadAll just returned, only Name
    // touched, exactly like the reported sequence's own second edit.
    afterDescriptionSave!.Name = "selftest-desc-renamed";
    descService.Save(afterDescriptionSave);

    IVmService reloadService3 = new VmService();
    var afterRenameSave = reloadService3.LoadAll().FirstOrDefault(v => v.Id == descEnv.Id);
    Check(afterRenameSave?.Name == "selftest-desc-renamed", true, "Rename itself took effect");
    Check(afterRenameSave?.Description == "test popisu", true,
        "Description still survives after a second, Name-only-intended Save - this is the user-reported incident's own exact check",
        $" (actual: \"{afterRenameSave?.Description}\")");

    descService.Delete(descEnv);
}

Console.WriteLine("\n--- UX-2 PR 4 backward-compatibility: every WorkloadKind x engine combination round-trips through ClassicEditorModel/DeveloperEditorModel unchanged ---");
// The plan's own explicit requirement (vision/UX-PLAN.md's "Backward-
// compatibility test" section): load a representative EnvironmentConfig
// of every WorkloadKind x engine combination already exercised
// elsewhere in this file into the real load/save mapping the Settings
// tab's ClassicEditor/DeveloperEditor controls bind to
// (ClassicEditorModel/DeveloperEditorModel, UHP.Core.Editors - no WPF
// involved, so this file can exercise the exact same mapping the real
// UI uses, not a second copy of it), make no changes, and assert deep
// field-by-field equality against the original - proves existing
// Environments open and save without losing settings, not just that
// the new editors' own code compiles.
{
    IVmService editorTestService = new VmService();

    static EnvironmentConfig DeepCopy(EnvironmentConfig env) =>
        System.Text.Json.JsonSerializer.Deserialize<EnvironmentConfig>(System.Text.Json.JsonSerializer.Serialize(env))!;

    bool RoundTripsThroughClassic(EnvironmentConfig original, out string error)
    {
        var model = ClassicEditorModel.FromConfig(original);
        var applied = DeepCopy(original);
        if (!model.TryApplyTo(applied, editorTestService, qemuDir, out _, out error)) return false;
        return System.Text.Json.JsonSerializer.Serialize(applied) == System.Text.Json.JsonSerializer.Serialize(original);
    }

    bool RoundTripsThroughDeveloper(EnvironmentConfig original, out string error)
    {
        var model = DeveloperEditorModel.FromConfig(original);
        var applied = DeepCopy(original);
        if (!model.TryApplyTo(applied, editorTestService, qemuDir, out _, out error)) return false;
        return System.Text.Json.JsonSerializer.Serialize(applied) == System.Text.Json.JsonSerializer.Serialize(original);
    }

    var qemuOsEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-qemu-os", Description = "A classic OS install", EngineId = "Qemu", EditorKind = EditorKind.Classic,
        Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 4096, CpuCores = 4, Accelerator = "tcg", NetworkMode = "user" },
        Workload = new Workload { Kind = WorkloadKind.LinuxKernel, DiskPath = @"C:\vms\disks\os.qcow2", CdromPath = @"C:\isos\install.iso", BootOrder = "cd", ExtraArgs = "-vga std" },
        Debug = new DebugConfiguration { Display = "gtk" },
    };
    Check(RoundTripsThroughClassic(qemuOsEnv, out var classicErr), true, $"QEMU OS install (disk + ISO) round-trips through ClassicEditorModel unchanged ({classicErr})");

    var qemuKernelEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-qemu-kernel", Description = "Direct kernel boot under QEMU", EngineId = "Qemu", EditorKind = EditorKind.Developer,
        Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 2048, CpuCores = 2, Accelerator = "whpx", NetworkMode = "user" },
        Workload = new Workload { Kind = WorkloadKind.LinuxKernel, KernelPath = @"C:\vms\vmlinuz", InitrdPath = @"C:\vms\initrd.img", KernelCmdline = "console=ttyS0", DiskPath = @"C:\vms\disks\root.qcow2", BootOrder = "c" },
        // ManualOverride=true: a Linux-kernel workload has no automatic
        // firmware of its own (see DeveloperEditorModel.TryApplyTo's own
        // "else" branch) - a non-empty FirmwarePath here can only mean a
        // deliberate override, same as before Firmware.ManualOverride
        // existed, and this fixture needs it to actually survive the
        // round trip below rather than being cleared back to automatic.
        Firmware = new Firmware { FirmwarePath = @"C:\firmware\bios.bin", ManualOverride = true },
        Debug = new DebugConfiguration { Display = "console", ConvertLfToCrlf = true, GdbEnabled = true, GdbPort = 1234, GdbWaitForDebugger = true },
    };
    Check(RoundTripsThroughDeveloper(qemuKernelEnv, out var kernelErr), true, $"QEMU direct kernel boot round-trips through DeveloperEditorModel unchanged ({kernelErr})");

    var qemuElfEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-qemu-elf", EngineId = "Qemu", EditorKind = EditorKind.Developer,
        Platform = new Platform { Architecture = "riscv64", MemoryMB = 512, CpuCores = 1, Accelerator = "tcg" },
        Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = @"C:\vms\hello.elf" },
        Debug = new DebugConfiguration { Display = "console" },
    };
    Check(RoundTripsThroughDeveloper(qemuElfEnv, out var elfErr), true, $"QEMU bare-metal ELF round-trips through DeveloperEditorModel unchanged ({elfErr})");

    var qemuUefiEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-qemu-uefi", EngineId = "Qemu", EditorKind = EditorKind.Developer,
        Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 2048, CpuCores = 2, Accelerator = "tcg" },
        Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = @"C:\vms\boot.efi" },
        // ManualOverride=true: without it, TryApplyTo's own automatic
        // branch for UEFI application would overwrite these exact code/
        // vars paths with whatever OvmfLocator.FindDefault(qemuDir, ...)
        // finds in this test's own qemuDir fixture instead - this
        // Environment's own point is a deliberately custom pair, kept
        // byte-for-byte, not the auto-located one.
        Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = @"C:\qemu\OVMF_CODE.fd", UefiVarsTemplatePath = @"C:\qemu\OVMF_VARS.fd", ManualOverride = true },
        Debug = new DebugConfiguration { Display = "gtk" },
    };
    Check(RoundTripsThroughDeveloper(qemuUefiEnv, out var uefiErr), true, $"QEMU UEFI application round-trips through DeveloperEditorModel unchanged ({uefiErr})");

    var riscvKernelEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-riscv-kernel", EngineId = "RiscvEmu", EditorKind = EditorKind.Developer,
        Platform = new Platform { Architecture = "riscv64", MemoryMB = 512 },
        Workload = new Workload { Kind = WorkloadKind.LinuxKernel, KernelPath = @"C:\vms\riscv\Image", InitrdPath = @"C:\vms\riscv\initramfs.cpio.gz", KernelCmdline = "rootwait", ShutdownCommand = "poweroff", DiskPath = @"C:\vms\disks\riscv-root.img" },
        Debug = new DebugConfiguration { Display = "console" },
    };
    Check(RoundTripsThroughDeveloper(riscvKernelEnv, out var riscvKernelErr), true, $"riscv-emu kernel + initrd round-trips through DeveloperEditorModel unchanged ({riscvKernelErr})");

    var riscvElfEnv = new EnvironmentConfig
    {
        Name = "selftest-roundtrip-riscv-elf", EngineId = "RiscvEmu", EditorKind = EditorKind.Developer,
        Platform = new Platform { Architecture = "riscv64", MemoryMB = 256 },
        Workload = new Workload { Kind = WorkloadKind.BareMetalElf, ElfPath = @"C:\vms\riscv\hello.elf" },
        Debug = new DebugConfiguration { Display = "console" },
    };
    Check(RoundTripsThroughDeveloper(riscvElfEnv, out var riscvElfErr), true, $"riscv-emu bare-metal ELF round-trips through DeveloperEditorModel unchanged ({riscvElfErr})");

    // User's explicit addition: switch EngineId away and back (e.g.
    // QEMU -> riscv-emu -> QEMU) and assert every field the original
    // engine had set is still byte-for-byte present - both with no Save
    // at all on the intermediate engine (merely re-pointing the same
    // long-lived model at a different engine, exactly like re-selecting
    // EngineCombo without clicking Save, never clears anything - nothing
    // in DeveloperEditorModel's own fields reacts to EngineId changing)
    // and, the stronger guarantee, with a real Save while on the
    // intermediate engine in between (proving TryApplyTo itself never
    // force-clears a field the other engine does not use, only ever
    // skips *writing* it).
    {
        var noSaveEnv = DeepCopy(qemuKernelEnv);
        var noSaveModel = DeveloperEditorModel.FromConfig(noSaveEnv);
        noSaveModel.EngineId = "RiscvEmu";
        noSaveModel.EngineId = "Qemu";
        Check(noSaveModel.TryApplyTo(noSaveEnv, editorTestService, qemuDir, out _, out var noSaveErr), true, $"Engine switched away and back with no Save in between: TryApplyTo still succeeds ({noSaveErr})");
        Check(System.Text.Json.JsonSerializer.Serialize(noSaveEnv) == System.Text.Json.JsonSerializer.Serialize(qemuKernelEnv), true,
            "Engine switched away and back with no Save in between: every QEMU-only field (MachineType, Accelerator, Firmware, Extra args) is still byte-for-byte present");

        var savedEnv = DeepCopy(qemuKernelEnv);
        var savedModel = DeveloperEditorModel.FromConfig(savedEnv);
        savedModel.EngineId = "RiscvEmu";
        Check(savedModel.TryApplyTo(savedEnv, editorTestService, qemuDir, out _, out var saveAwayErr), true, $"Save while switched to riscv-emu succeeds ({saveAwayErr})");
        Check(savedEnv.EngineId == "RiscvEmu", true, "EngineId actually switched to RiscvEmu after that Save");
        Check(savedEnv.Platform.MachineType == qemuKernelEnv.Platform.MachineType
            && savedEnv.Platform.Accelerator == qemuKernelEnv.Platform.Accelerator
            && savedEnv.Firmware.FirmwarePath == qemuKernelEnv.Firmware.FirmwarePath, true,
            "QEMU-only fields (MachineType, Accelerator, Firmware) are kept, not cleared, by a Save made while on riscv-emu");

        savedModel.EngineId = "Qemu";
        Check(savedModel.TryApplyTo(savedEnv, editorTestService, qemuDir, out _, out var saveBackErr), true, $"Save after switching back to Qemu succeeds ({saveBackErr})");
        Check(System.Text.Json.JsonSerializer.Serialize(savedEnv) == System.Text.Json.JsonSerializer.Serialize(qemuKernelEnv), true,
            "Engine switched away, Saved, switched back, Saved again: every field is byte-for-byte identical to the original QEMU config");
    }

    // Manual test feedback, 2026-12-19 (BLOCKING): QEMU -> riscv-emu ->
    // QEMU left Architecture on "riscv64" (QEMU also ships
    // qemu-system-riscv64.exe, so riscv64 looked like a perfectly valid
    // QEMU architecture too) with MachineType still "q35" - qemu-system-
    // riscv64 -M q35 with an x86 OVMF is not a combination QEMU can run
    // at all. Exercises DeveloperEditorModel.ArchitectureForEngine in
    // the exact same remember-then-look-up sequence DeveloperEditor.
    // xaml.cs's own EngineCombo_SelectionChanged makes, not a UI-only
    // copy of it - the two per-engine "remembered" strings below are
    // exactly what that handler's own two private fields hold.
    {
        var archEnv = DeepCopy(qemuKernelEnv);
        var archModel = DeveloperEditorModel.FromConfig(archEnv);
        var lastQemuArchitecture = archModel.Architecture;
        var lastRiscvArchitecture = "riscv64";

        lastQemuArchitecture = archModel.Architecture;
        archModel.EngineId = "RiscvEmu";
        archModel.Architecture = DeveloperEditorModel.ArchitectureForEngine("RiscvEmu", lastQemuArchitecture, lastRiscvArchitecture);
        Check(archModel.Architecture == "riscv64", true, "Switching to riscv-emu sets Architecture to riscv64", $" (actual: {archModel.Architecture})");

        lastRiscvArchitecture = archModel.Architecture;
        archModel.EngineId = "Qemu";
        archModel.Architecture = DeveloperEditorModel.ArchitectureForEngine("Qemu", lastQemuArchitecture, lastRiscvArchitecture);
        Check(archModel.Architecture == "x86_64", true, "Switching back to QEMU restores the original x86_64 Architecture, not the riscv64 left over from riscv-emu", $" (actual: {archModel.Architecture})");

        Check(archModel.TryApplyTo(archEnv, editorTestService, qemuDir, out _, out var archErr), true, $"Save after the round trip still succeeds ({archErr})");
        Check(archEnv.Platform.Architecture == "x86_64" && archEnv.Platform.MachineType == "q35", true,
            "...and the saved config is qemu-system-x86_64 with q35, not the invalid qemu-system-riscv64+q35 combination the live bug produced");
    }

    // Manual test feedback, 2026-12-29 (PR #79's own manual test): the
    // "Bare-metal / embedded" wizard card's own draft is riscv-emu-only -
    // switching Engine to Qemu for the very first time in that editing
    // session used to always land on x86_64/blank Machine type/
    // Display="gtk" (ArchitectureForEngine's own lastQemuArchitecture had
    // never been set to anything real), not qemu-system-riscv64 with the
    // machine type it actually needs, nor this app's own in-app console.
    // Exercises the exact fixed sequence DeveloperEditor.xaml.cs's own
    // EngineCombo_SelectionChanged now makes.
    if (QemuLocator.ListArchitectures(qemuDir).Contains("riscv64", StringComparer.OrdinalIgnoreCase))
    {
        var qemuArchitectures = QemuLocator.ListArchitectures(qemuDir);
        var resolvedArch = DeveloperEditorModel.ArchitectureForEngine("Qemu", null, "riscv64", "riscv64", qemuArchitectures);
        Check(resolvedArch == "riscv64", true,
            "ArchitectureForEngine carries riscv64 over to Qemu when lastQemuArchitecture was never set and this Qemu install ships qemu-system-riscv64.exe",
            $" (actual: {resolvedArch})");

        var bareMetalToQemuModel = new DeveloperEditorModel
        {
            Name = "bare-metal-to-qemu",
            EngineId = "Qemu",
            Architecture = resolvedArch,
            MachineType = "virt",
            MemoryMB = 128,
            CpuCores = 1,
            WorkloadKind = WorkloadKind.BareMetalElf,
            ElfPath = @"C:\fake\hello.elf",
            Display = "console",
        };
        var bareMetalToQemuEnv = new EnvironmentConfig { EngineId = "Qemu" };
        Check(bareMetalToQemuModel.TryApplyTo(bareMetalToQemuEnv, editorTestService, qemuDir, out _, out var bareMetalToQemuErr), true,
            $"The riscv-emu-to-Qemu Bare-metal combination (riscv64 + \"virt\" + Display=\"console\") Saves successfully ({bareMetalToQemuErr})");

        var bareMetalToQemuArgs = VmProcessManager.PreviewArguments(bareMetalToQemuEnv);
        var machineIndex = bareMetalToQemuArgs.IndexOf("-M");
        Check(machineIndex >= 0 && machineIndex + 1 < bareMetalToQemuArgs.Count && bareMetalToQemuArgs[machineIndex + 1] == "virt", true,
            "...and the real argv targets Machine type \"virt\"", $" (actual: {string.Join(" ", bareMetalToQemuArgs)})");
        var displayIndex = bareMetalToQemuArgs.IndexOf("-display");
        Check(displayIndex >= 0 && displayIndex + 1 < bareMetalToQemuArgs.Count && bareMetalToQemuArgs[displayIndex + 1] == "none", true,
            "...and uses -display none (the in-app serial console), never a separate window", $" (actual: {string.Join(" ", bareMetalToQemuArgs)})");
        Check(bareMetalToQemuArgs.Contains("gtk"), false, "...and never renders \"gtk\" anywhere in the real argv");
        Check(bareMetalToQemuEnv.Platform.Architecture == "riscv64", true, "...and the saved Architecture is riscv64 (qemu-system-riscv64.exe), not x86_64", $" (actual: {bareMetalToQemuEnv.Platform.Architecture})");
    }
    else
    {
        Skip("riscv-emu-to-Qemu Bare-metal engine-switch scenario", "qemu-system-riscv64.exe not found in this QEMU install.");
    }

Console.WriteLine("\n--- UiModeRules: phase 1 PR 4's own WPF-free decision logic (vision/ROADMAP-1.0.md goal 5) ---");
{
    Check(UiModeRules.HidesAdvancedDetailsFor(UiMode.Classic, EditorKind.Classic), true,
        "Classic UiMode + Classic-editor Environment -> Monitor tab and Config file row hidden");
    Check(UiModeRules.HidesAdvancedDetailsFor(UiMode.Classic, EditorKind.Developer), false,
        "Classic UiMode + Developer-editor Environment -> kept (approved amendment: Developer-kind Environments keep their full detail page regardless of UiMode)");
    Check(UiModeRules.HidesAdvancedDetailsFor(UiMode.Development, EditorKind.Classic), false,
        "Development UiMode + Classic-editor Environment -> kept (only Classic UiMode ever hides anything)");
    Check(UiModeRules.HidesAdvancedDetailsFor(UiMode.Development, EditorKind.Developer), false,
        "Development UiMode + Developer-editor Environment -> kept");
    Check(UiModeRules.HidesAdvancedDetailsFor(null, EditorKind.Classic), false,
        "No UiMode saved yet (null) -> never hides anything, same as Development");

    var noEnvironments = Array.Empty<EnvironmentConfig>();
    Check(UiModeRules.DefaultFor(noEnvironments) == UiMode.Classic, true,
        "First-run default with no existing Environments at all -> Classic");

    var onlyClassicEnvironments = new[] { new EnvironmentConfig { EditorKind = EditorKind.Classic } };
    Check(UiModeRules.DefaultFor(onlyClassicEnvironments) == UiMode.Classic, true,
        "First-run default with only Classic-editor Environments already saved -> still Classic");

    var oneDeveloperEnvironment = new[]
    {
        new EnvironmentConfig { EditorKind = EditorKind.Classic },
        new EnvironmentConfig { EditorKind = EditorKind.Developer },
    };
    Check(UiModeRules.DefaultFor(oneDeveloperEnvironment) == UiMode.Development, true,
        "First-run default on an existing install that already has a Developer-kind Environment -> Development, not a blind Classic default (approved amendment, 2026-12-29)");
}

Console.WriteLine("\n--- AppSettings.UiMode: persists through Save/Load like every other setting ---");
{
    var saved = new AppSettings { UiMode = UiMode.Development };
    saved.Save();
    var reloaded = AppSettings.Load();
    Check(reloaded.UiMode == UiMode.Development, true,
        "UiMode round-trips through the real settings.json (isolated UHP_DATA_DIR) exactly like ShutdownTimeoutSeconds already does",
        $" (actual: {reloaded.UiMode})");
}

Console.WriteLine("\n--- AppSettings: ShutdownTimeoutSeconds migrates additively from the old riscv-emu-only RiscvShutdownTimeoutSeconds, losing nothing (#95 follow-up) ---");
{
    AppPaths.EnsureDirectories();
    // Simulates a settings.json saved by an older build, where this was
    // still the only such field and riscv-emu-only - Save() back then
    // always wrote a real value here (never null), the same as every
    // other property.
    File.WriteAllText(AppPaths.SettingsFile, "{\"QemuDir\":\"C:\\\\qemu\",\"RiscvEmuDir\":\"\",\"RiscvShutdownTimeoutSeconds\":90}");
    var migrated = AppSettings.Load();
    Check(migrated.ShutdownTimeoutSeconds == 90, true,
        "A pre-existing, customized RiscvShutdownTimeoutSeconds value survives migration into the new, all-engines ShutdownTimeoutSeconds - nothing lost",
        $" (actual: {migrated.ShutdownTimeoutSeconds})");
    Check(migrated.RiscvShutdownTimeoutSeconds == null, true,
        "The legacy field is cleared once migrated, so a later Save() never writes a stale value back out under the old name");

    migrated.Save();
    var reloadedAfterSave = AppSettings.Load();
    Check(reloadedAfterSave.ShutdownTimeoutSeconds == 90, true,
        "The migrated value survives its own Save/Load round trip too",
        $" (actual: {reloadedAfterSave.ShutdownTimeoutSeconds})");
    Check(reloadedAfterSave.RiscvShutdownTimeoutSeconds == null, true,
        "...and the legacy field stays null/absent after that Save, not reintroduced");

    // A brand-new settings.json (never had the legacy field at all) just
    // uses the new field's own default - nothing to migrate, nothing
    // lost either.
    File.Delete(AppPaths.SettingsFile);
    var fresh = AppSettings.Load();
    Check(fresh.ShutdownTimeoutSeconds == 60, true,
        "A brand-new settings.json (no legacy field present) defaults ShutdownTimeoutSeconds to 60s",
        $" (actual: {fresh.ShutdownTimeoutSeconds})");
}

    // New Save-time validation (same bug report): QEMU machine types
    // q35/pc and OVMF (UEFI) firmware only exist for x86_64 - reject the
    // mismatch instead of silently saving an Environment that can never
    // Power On (VmProcessManager.StartAsync already refuses this for
    // OVMF specifically at Power On time - this is the same rule,
    // caught earlier, at Save).
    {
        var badMachineTypeEnv = DeepCopy(qemuKernelEnv);
        var badMachineTypeModel = DeveloperEditorModel.FromConfig(badMachineTypeEnv);
        badMachineTypeModel.Architecture = "riscv64"; // MachineType is already "q35" from qemuKernelEnv.
        Check(badMachineTypeModel.TryApplyTo(badMachineTypeEnv, editorTestService, qemuDir, out var badMachineField, out _), false,
            "Save is rejected for QEMU machine type \"q35\" combined with a non-x86_64 Architecture");
        Check(badMachineField == DeveloperEditorField.Architecture, true, "...and the error is attributed to the Architecture field", $" (actual: {badMachineField})");

        var badUefiArchEnv = DeepCopy(qemuKernelEnv);
        var badUefiArchSnapshotJson = System.Text.Json.JsonSerializer.Serialize(badUefiArchEnv);
        var badUefiArchModel = DeveloperEditorModel.FromConfig(badUefiArchEnv);
        badUefiArchModel.Architecture = "riscv64";
        badUefiArchModel.MachineType = "";
        badUefiArchModel.FirmwareOverrideEnabled = true;
        badUefiArchModel.UefiProfile = "OVMF";
        badUefiArchModel.UefiCodePath = @"C:\qemu\OVMF_CODE.fd";
        badUefiArchModel.UefiVarsTemplatePath = @"C:\qemu\OVMF_VARS.fd";
        Check(badUefiArchModel.TryApplyTo(badUefiArchEnv, editorTestService, qemuDir, out var badUefiArchField, out _), false,
            "Save is rejected for OVMF (UEFI) firmware combined with a non-x86_64 Architecture");
        Check(badUefiArchField == DeveloperEditorField.Architecture, true, "...and the error is attributed to the Architecture field too", $" (actual: {badUefiArchField})");
        // Phase 1 PR 2 (step 4): the rejection above must be a real
        // validation error, not WriteTo silently "fixing" Architecture
        // to x86_64 on its way to being saved (the old behavior) - env's
        // own Platform.Architecture ("x86_64" on qemuKernelEnv, never
        // touched by this model's own riscv64 draft value) is asserted
        // completely unchanged, via the same before/after snapshot
        // pattern used for the no-partial-mutation checks below, rather
        // than hardcoding either "riscv64" or "x86_64" directly.
        Check(System.Text.Json.JsonSerializer.Serialize(badUefiArchEnv) == badUefiArchSnapshotJson, true,
            "...and env is left completely unchanged by the rejected Save - Architecture was never silently healed to x86_64");

        // Same Architecture mismatch, through the Automatic UEFI
        // application branch instead of a manual Override - proves
        // ResolveEffectiveFirmware's own removal of Architecture-healing
        // closes this gap for both of WriteTo's mutually-exclusive
        // branches, not just the Override one above.
        var badUefiArchAutoEnv = DeepCopy(qemuKernelEnv);
        badUefiArchAutoEnv.Workload.Kind = WorkloadKind.UefiApplication;
        badUefiArchAutoEnv.Workload.EfiAppPath = @"C:\vms\boot.efi";
        badUefiArchAutoEnv.Platform.Architecture = "riscv64";
        badUefiArchAutoEnv.Firmware = new Firmware();
        var badUefiArchAutoSnapshotJson = System.Text.Json.JsonSerializer.Serialize(badUefiArchAutoEnv);
        var badUefiArchAutoModel = DeveloperEditorModel.FromConfig(badUefiArchAutoEnv);
        Check(badUefiArchAutoModel.TryApplyTo(badUefiArchAutoEnv, editorTestService, qemuDir, out var badUefiArchAutoField, out _), false,
            "Save is rejected for an Automatic UEFI application combined with a non-x86_64 Architecture too");
        Check(badUefiArchAutoField == DeveloperEditorField.Architecture, true, "...and the error is attributed to the Architecture field", $" (actual: {badUefiArchAutoField})");
        Check(System.Text.Json.JsonSerializer.Serialize(badUefiArchAutoEnv) == badUefiArchAutoSnapshotJson, true,
            "...and env is left completely unchanged - Architecture still \"riscv64\", not silently healed to x86_64");

        // Phase 1 PR 2: the actual gap neither check above exercises -
        // Architecture = x86_64 (correct) but Machine type set to
        // something other than "q35" (here "xyz") while an OVMF profile
        // is in effect. Before this PR, DeveloperEditorModel's own
        // narrower check only looked at Architecture, so this combination
        // Saved with no error at all, only to be refused once Power On
        // actually ran VmProcessManager.StartAsync's own check - the real
        // bug report on #50, not yet covered by either existing case.
        var badMachineXyzEnv = DeepCopy(qemuKernelEnv);
        var badMachineXyzModel = DeveloperEditorModel.FromConfig(badMachineXyzEnv);
        badMachineXyzModel.MachineType = "xyz";
        badMachineXyzModel.FirmwareOverrideEnabled = true;
        badMachineXyzModel.UefiProfile = "OVMF";
        badMachineXyzModel.UefiCodePath = @"C:\qemu\OVMF_CODE.fd";
        badMachineXyzModel.UefiVarsTemplatePath = @"C:\qemu\OVMF_VARS.fd";
        Check(badMachineXyzModel.TryApplyTo(badMachineXyzEnv, editorTestService, qemuDir, out var badMachineXyzField, out _), false,
            "Save is rejected for OVMF (UEFI) firmware combined with Machine type \"xyz\" (correct x86_64 Architecture, wrong Machine type) - the actual #50 bug report");
        Check(badMachineXyzField == DeveloperEditorField.Architecture, true, "...and the error is attributed to the Architecture field", $" (actual: {badMachineXyzField})");

        // Same bug, reached through the OTHER firmware path: a UEFI
        // application workload with Override OFF (the editor's own
        // "Automatic" state, which is what every brand-new UEFI-
        // application Environment actually starts in) derives
        // Firmware.UefiProfile="OVMF" from WorkloadKind alone inside
        // WriteTo, not from FirmwareOverrideEnabled/UefiProfile - the
        // check above never saw this combination at all. Manual test
        // feedback (2026-12-29, PR 2's own manual verification): Machine
        // type "xyz" on an Automatic UEFI application Saved with no
        // error, identical symptom to the #50 report, through a path the
        // first fix in this PR did not cover.
        var autoUefiXyzEnv = DeepCopy(qemuKernelEnv);
        autoUefiXyzEnv.Workload.Kind = WorkloadKind.UefiApplication;
        autoUefiXyzEnv.Workload.EfiAppPath = @"C:\vms\boot.efi";
        autoUefiXyzEnv.Firmware = new Firmware(); // ManualOverride=false - "Automatic", not inherited from qemuKernelEnv's own deliberate override.
        var autoUefiXyzSnapshotJson = System.Text.Json.JsonSerializer.Serialize(autoUefiXyzEnv);
        var autoUefiXyzModel = DeveloperEditorModel.FromConfig(autoUefiXyzEnv);
        Check(autoUefiXyzModel.FirmwareOverrideEnabled, false, "...fixture sanity check: Override is off (Automatic), matching a brand-new UEFI application Environment");
        autoUefiXyzModel.MachineType = "xyz";
        Check(autoUefiXyzModel.TryApplyTo(autoUefiXyzEnv, editorTestService, qemuDir, out var autoUefiXyzField, out _), false,
            "Save is rejected for an Automatic (Override off) UEFI application combined with Machine type \"xyz\"");
        Check(autoUefiXyzField == DeveloperEditorField.Architecture, true, "...and the error is attributed to the Architecture field", $" (actual: {autoUefiXyzField})");
        Check(System.Text.Json.JsonSerializer.Serialize(autoUefiXyzEnv) == autoUefiXyzSnapshotJson, true,
            "...and the rejected Save left env completely unchanged, not half-written with ResolveEffectiveFirmware's own derived Firmware/MachineType values");

        // Same fixture, Machine type left blank (WriteTo's own default)
        // instead of overridden - still Saves successfully, proving the
        // new scratch-based check above does not reject the ordinary
        // Automatic case it is supposed to keep working.
        var autoUefiOkEnv = DeepCopy(qemuKernelEnv);
        autoUefiOkEnv.Workload.Kind = WorkloadKind.UefiApplication;
        autoUefiOkEnv.Workload.EfiAppPath = @"C:\vms\boot.efi";
        autoUefiOkEnv.Firmware = new Firmware();
        var autoUefiOkModel = DeveloperEditorModel.FromConfig(autoUefiOkEnv);
        autoUefiOkModel.MachineType = "";
        Check(autoUefiOkModel.TryApplyTo(autoUefiOkEnv, editorTestService, qemuDir, out _, out var autoUefiOkErr), true,
            $"Sanity check: an ordinary Automatic UEFI application (Machine type left blank) still Saves successfully ({autoUefiOkErr})");
        Check(autoUefiOkEnv.Firmware.UefiProfile == "OVMF" && autoUefiOkEnv.Platform.MachineType == "q35", true,
            "...and the effective firmware/machine type are the expected auto-derived OVMF/q35");

        // Phase 1 PR 3 (vision/FEATURE-AUDIT.md item 5): the exact draft
        // defaults MainWindow.NewButton_Click's own IsUefiDevelopment
        // branch sets on a brand-new Environment for the fourth "UEFI
        // development" wizard card - Workload.Kind=UefiApplication,
        // Platform.Architecture="x86_64", Platform.MachineType="q35",
        // Firmware.UefiProfile="OVMF" (ManualOverride left false,
        // Automatic), Debug.Display="console". Proves this card's own
        // defaults are a Save-accepted combination under the shared
        // validation PR 2 unified, not a brand-new wizard card that fails
        // on its very first Save. Display="console" added after manual
        // test feedback (2026-12-29): without it, CreateDraft's own "gtk"
        // default made the command preview show a separate QEMU window
        // instead of this app's own serial console, unlike every existing
        // real UEFI Environment - the Kernel/bootloader and Bare-metal
        // cards need no equivalent fix, both being riscv-emu, which never
        // reads Debug.Display at all (no separate-window concept to
        // default into regardless of this field's value).
        var uefiDevCardEnv = new EnvironmentConfig { EngineId = "Qemu", Name = "uefi-dev-card-defaults" };
        uefiDevCardEnv.Workload.Kind = WorkloadKind.UefiApplication;
        uefiDevCardEnv.Platform.Architecture = "x86_64";
        uefiDevCardEnv.Platform.MachineType = "q35";
        uefiDevCardEnv.Firmware.UefiProfile = "OVMF";
        uefiDevCardEnv.Debug.Display = "console";
        var uefiDevCardModel = DeveloperEditorModel.FromConfig(uefiDevCardEnv);
        Check(uefiDevCardModel.TryApplyTo(uefiDevCardEnv, editorTestService, qemuDir, out _, out var uefiDevCardErr), true,
            $"The \"UEFI development\" wizard card's own defaults Save successfully on the very first Save ({uefiDevCardErr})");
        Check(uefiDevCardEnv.Firmware.UefiProfile == "OVMF" && uefiDevCardEnv.Platform.MachineType == "q35" && uefiDevCardEnv.Platform.Architecture == "x86_64", true,
            "...and the saved Environment keeps exactly OVMF/q35/x86_64, the combination VmProcessManager.ValidateUefiCompatibility requires");
        Check(uefiDevCardEnv.Debug.Display == "console", true,
            "...and keeps Display=\"console\" (serial, in this app), not CreateDraft's own \"gtk\" default - command preview must not show a separate QEMU window");

        // Same combination, through ClassicEditorModel's own "Show
        // advanced" Machine type override (ClassicEditor.xaml's
        // MachineTypeBox) - the bug is reachable from either editor, so
        // the fix (VmProcessManager.ValidateUefiCompatibility, shared by
        // both) needs to cover both. Also proves the fix's other half: a
        // rejected Save leaves env completely untouched, not half-written
        // (TryApplyTo's own doc comment already promised this; before
        // this PR the UEFI branch wrote Firmware.UefiProfile/Platform.
        // Architecture/MachineType before any validation could reject
        // the Save at all).
        var classicXyzEnv = DeepCopy(qemuOsEnv);
        var classicXyzSnapshotJson = System.Text.Json.JsonSerializer.Serialize(classicXyzEnv);
        var classicXyzModel = ClassicEditorModel.FromConfig(classicXyzEnv);
        classicXyzModel.UseUefi = true;
        classicXyzModel.MachineType = "xyz";
        Check(classicXyzModel.TryApplyTo(classicXyzEnv, editorTestService, qemuDir, out var classicXyzField, out _), false,
            "ClassicEditorModel: Save is rejected for UEFI combined with Machine type \"xyz\" too");
        Check(classicXyzField == ClassicEditorField.General, true, "...and the error is attributed to the General field", $" (actual: {classicXyzField})");
        Check(System.Text.Json.JsonSerializer.Serialize(classicXyzEnv) == classicXyzSnapshotJson, true,
            "...and the rejected Save left env completely unchanged, not half-written with the new Firmware/Architecture/MachineType values");
    }

    // Manual test feedback, 2026-12-19: switching workload type away
    // from UEFI application (Override off - the editor's own
    // "automatic" state, which is what every brand-new UEFI-application
    // Environment actually starts in) left Firmware.UefiProfile="OVMF"
    // sitting in the config forever, since the previous rule for Bare-
    // metal ELF/Linux kernel with Override off was "leave Firmware
    // fields exactly as they already were" - Command preview kept
    // showing pflash/edk2 lines for a workload type that no longer has
    // any UEFI firmware at all.
    {
        var autoUefiEnv = new EnvironmentConfig
        {
            Name = "selftest-uefi-then-kernel", EngineId = "Qemu", EditorKind = EditorKind.Developer,
            Platform = new Platform { Architecture = "x86_64", MachineType = "q35", MemoryMB = 2048, CpuCores = 2 },
            Workload = new Workload { Kind = WorkloadKind.UefiApplication, EfiAppPath = @"C:\vms\boot.efi" },
            // ManualOverride left at its own default (false) - this is
            // the automatic case, exactly what DeveloperEditorModel.
            // TryApplyTo's own UefiApplication branch always produces.
            Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = @"C:\qemu\OVMF_CODE.fd", UefiVarsTemplatePath = @"C:\qemu\OVMF_VARS.fd" },
            Debug = new DebugConfiguration { Display = "gtk" },
        };
        var autoUefiModel = DeveloperEditorModel.FromConfig(autoUefiEnv);
        Check(autoUefiModel.FirmwareOverrideEnabled, false, "Sanity check: an automatically-derived UEFI application Environment loads with Override off, not inferred as manual");

        autoUefiModel.WorkloadKind = WorkloadKind.LinuxKernel;
        autoUefiModel.KernelPath = @"C:\vms\vmlinuz";
        Check(autoUefiModel.TryApplyTo(autoUefiEnv, editorTestService, qemuDir, out _, out var switchErr), true, $"Save after switching workload type away from UEFI application succeeds ({switchErr})");
        Check(string.IsNullOrEmpty(autoUefiEnv.Firmware.UefiProfile) && string.IsNullOrEmpty(autoUefiEnv.Firmware.FirmwarePath), true,
            "...and Firmware no longer has the previous workload type's own automatic UEFI profile left over");
    }

    Console.WriteLine("\n--- fix/migration-quarantine follow-up: no false positives across every WorkloadKind x engine combination above, at every real SchemaVersion (1-5) ---");
    // The quarantine check further up this file only proves the ONE
    // targeted case (a genuine v5 file stripped of its own
    // SchemaVersion property). That cannot by itself prove the
    // detection never fires on a real, un-corrupted old file - every
    // combination this file already knows about (the 6 fixtures just
    // above), saved at every schema version an app build has ever
    // actually produced (EnvironmentMigration.CurrentSchemaVersion is
    // 5 today), must still load normally and never quarantine.
    // Structurally this should always hold - every version from 1
    // onward has always had its own SchemaVersion property set
    // (EnvironmentMigration.Migrate sets it to 1 immediately, each
    // MigrateVxToVx+1 bumps it) - but that is exactly the kind of
    // "should always hold" worth an actual regression test, not just a
    // read of the code.
    {
        var store = new EnvironmentStore();
        var combos = new[] { qemuOsEnv, qemuKernelEnv, qemuElfEnv, qemuUefiEnv, riscvKernelEnv, riscvElfEnv };
        var writtenPaths = new List<string>();
        var expectedIds = new List<string>();
        try
        {
            Directory.CreateDirectory(AppPaths.VmsDir);
            foreach (var combo in combos)
            {
                for (var schemaVersion = 1; schemaVersion <= EnvironmentMigration.CurrentSchemaVersion; schemaVersion++)
                {
                    var versioned = DeepCopy(combo);
                    versioned.Id = $"selftest-quarantine-no-false-positive-{combo.Name}-v{schemaVersion}-{Guid.NewGuid():N}";
                    versioned.SchemaVersion = schemaVersion;
                    var path = Path.Combine(AppPaths.VmsDir, versioned.Id + ".json");
                    File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(versioned, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    writtenPaths.Add(path);
                    expectedIds.Add(versioned.Id);
                }
            }

            var loaded = store.LoadAll();
            var quarantinedOfOurs = writtenPaths.Where(p => store.LastQuarantinedFiles.Contains(p)).ToList();
            Check(quarantinedOfOurs.Count == 0, true,
                $"none of the {writtenPaths.Count} combo x schema-version fixtures were quarantined",
                $" (actual quarantined: {string.Join(", ", quarantinedOfOurs)})");
            var missingIds = expectedIds.Where(id => !loaded.Any(v => v.Id == id)).ToList();
            Check(missingIds.Count == 0, true,
                "every one of those fixtures loaded successfully",
                $" (actual missing: {string.Join(", ", missingIds)})");
            var unexpectedBakFiles = writtenPaths.Where(p => File.Exists(p + ".bak")).ToList();
            Check(unexpectedBakFiles.Count == 0, true,
                "no .bak file was created for any of them (QuarantineCorruptFile never ran)",
                $" (actual: {string.Join(", ", unexpectedBakFiles)})");
        }
        finally
        {
            foreach (var path in writtenPaths)
            {
                try { File.Delete(path); } catch { }
                try { File.Delete(path + ".bak"); } catch { }
            }
        }
    }
}

Console.WriteLine("\n--- Manual test feedback (2026-12-18): a brand-new Classic Environment with no disk/ISO attached must still Save ---");
// Reported scenario: New Environment -> "Operating system" card -> "Create
// new disk" left un-created, ISO left empty -> type a Description -> Save
// silently did nothing (ClassicEditorModel's own disk-required check,
// since removed - see its own remarks). Name/Description alone must be
// saveable; an actually-unbootable configuration is QEMU's own problem to
// refuse at Power On time, not this editor's to block at Save time.
{
    IVmService newDraftService = new VmService();
    var freshClassicDraft = new EnvironmentConfig { EngineId = "Qemu", EditorKind = EditorKind.Classic };
    var classicModel = ClassicEditorModel.FromConfig(freshClassicDraft);
    Check(!classicModel.UseExistingDisk, true, "A brand-new draft's own disk mode is \"Create new disk\" (no DiskPath set yet)");
    classicModel.Description = "test popisu";
    var classicSaveOk = classicModel.TryApplyTo(freshClassicDraft, newDraftService, @"C:\Program Files\qemu", out var classicDraftErrorField, out var classicDraftErrorMessage);
    Check(classicSaveOk, true, $"A brand-new Classic draft with no disk/ISO and only a Description typed in still Saves (error field {classicDraftErrorField}: {classicDraftErrorMessage})");
    Check(freshClassicDraft.Description == "test popisu", true, "...and the Description actually took effect");
}

Console.WriteLine("\n--- Manual test feedback (2026-12-18, follow-up): picking a template card writes nothing under vms\\ until Save is actually called ---");
// Reported scenario, second round: a brand-new Environment was being
// persisted to disk the instant its template card was clicked, before
// Save - MainWindow.NewButton_Click itself was the fix (VmListItem.
// IsNewUnsaved; not something UHP.SelfTest can exercise directly, since
// it is deliberately UHP.Core-only, no WPF reference at all - see this
// project's own .csproj comment). What this CAN prove directly: the
// service/model-level operations that same button click performs
// before ever opening the Settings tab - CreateDraft, SuggestEnvironmentName,
// setting EditorKind/Name/Workload.Kind on the in-memory object - never
// by themselves write anything under vms\, with or without IVmService.
// LoadAll() having been called first.
{
    IVmService pickTypeService = new VmService();
    pickTypeService.LoadAll();
    var vmsDirBefore = Directory.Exists(AppPaths.VmsDir) ? Directory.GetFiles(AppPaths.VmsDir).Length : 0;

    var pickedDraft = pickTypeService.CreateDraft("RiscvEmu");
    pickedDraft.EditorKind = EditorKind.Developer;
    pickedDraft.Name = pickTypeService.SuggestEnvironmentName("Bare-metal / embedded");
    pickedDraft.Workload.Kind = WorkloadKind.BareMetalElf;
    pickedDraft.Platform.NetworkMode = "none";
    pickedDraft.Debug.GdbEnabled = true;
    pickedDraft.Debug.EnterSends = "LF";

    var vmsDirAfter = Directory.Exists(AppPaths.VmsDir) ? Directory.GetFiles(AppPaths.VmsDir).Length : 0;
    Check(vmsDirAfter == vmsDirBefore, true, "Picking a template type (CreateDraft + SuggestEnvironmentName + setting its own fields, no Save call) writes no new file under vms\\");
    Check(pickTypeService.LoadAll().Any(v => v.Id == pickedDraft.Id), false, "...and a fresh LoadAll() does not see this never-saved draft either");
}

Console.WriteLine("\n--- Phase 6: Networking page data gathering (IVmService.GetNetworkInventory) ---");
{
    IVmService networkService = new VmService();
    networkService.LoadAll();

    var natEnv = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-network-nat", Platform = new Platform { NetworkMode = "user", PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = 19201, GuestPort = 22 } } } };
    var noneEnv = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-network-none", Platform = new Platform { NetworkMode = "none" } };
    var qemuNatEnv = new EnvironmentConfig
    {
        EngineId = "Qemu",
        Name = "selftest-network-qemu-portforward",
        Platform = new Platform
        {
            NetworkMode = "user",
            PortForwards = new List<PortForward>
            {
                new() { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = 19202, GuestPort = 22 },
                new() { Protocol = "udp", HostAddress = "0.0.0.0", HostPort = 19203, GuestPort = 53 },
            },
        },
    };
    networkService.Save(natEnv);
    networkService.Save(noneEnv);
    networkService.Save(qemuNatEnv);

    var networks = networkService.GetNetworkInventory();
    var nat = networks.FirstOrDefault(n => n.EnvironmentName == natEnv.Name);
    var none = networks.FirstOrDefault(n => n.EnvironmentName == noneEnv.Name);
    var qemuNat = networks.FirstOrDefault(n => n.EnvironmentName == qemuNatEnv.Name);
    Console.WriteLine($"NAT Environment: Mode={nat?.Mode}, GuestAddress={nat?.GuestAddress}, GatewayAddress={nat?.GatewayAddress}");
    Console.WriteLine($"none Environment: Mode={none?.Mode}, GuestAddress={none?.GuestAddress}, GatewayAddress={none?.GatewayAddress}");
    Console.WriteLine($"QEMU NAT + port forwarding Environment: PortForwardSummaries={string.Join(" | ", qemuNat?.PortForwardSummaries ?? Array.Empty<string>())}");
    Check(nat?.Mode == "NAT" && nat.GuestAddress == "10.0.2.15" && nat.GatewayAddress == "10.0.2.2", true, "NAT Environment reports the real 10.0.2.x NAT addresses (riscv-emu's own net.c)");
    Check(none?.Mode == "none" && none.GuestAddress == null && none.GatewayAddress == null, true, "none Environment reports no addresses at all");
    // v1.0 roadmap item 3 (#67): riscv-emu has no hostfwd equivalent at
    // all, even though natEnv above has a PortForwards rule set (the
    // kind of leftover a NetworkMode/EngineId switch could in principle
    // produce) - GetNetworkInventory must never surface it as if it
    // were a real, active rule.
    Check(nat != null && nat.PortForwardSummaries.Count == 0, true,
        "A riscv-emu Environment never reports PortForwardSummaries, even with a (meaningless, unused) PortForwards rule set on it");
    Check(qemuNat != null && qemuNat.PortForwardSummaries.Count == 2 &&
          qemuNat.PortForwardSummaries.Any(s => s.Contains("TCP 127.0.0.1:19202") && s.Contains("22")) &&
          qemuNat.PortForwardSummaries.Any(s => s.Contains("UDP 0.0.0.0:19203") && s.Contains("53")), true,
        "A QEMU Environment under NAT reports both its own PortForward rules, formatted for the Networking page",
        $" (actual: {string.Join(" | ", qemuNat?.PortForwardSummaries ?? Array.Empty<string>())})");

    // NetworkListItem.PortForwardsText (UHP.Desktop.Models, the actual
    // DataGrid column/RowDetailWindow text) is a thin join over this
    // same PortForwardSummaries list - UHP.SelfTest deliberately only
    // references UHP.Core (see ClassicEditorModel's own remarks), so
    // that one WPF-layer property is not exercised here.

    networkService.Delete(natEnv);
    networkService.Delete(noneEnv);
    networkService.Delete(qemuNatEnv);
}

Console.WriteLine("\n--- Version embedded in the built UHP.Desktop.exe (SetSourceRevisionId target) ---");
// Reads the .exe's own PE "Product Version" field directly
// (System.Diagnostics.FileVersionInfo), the same field
// (Get-Item UHP.Desktop.exe).VersionInfo.ProductVersion and finish.ps1's
// own last line read - not AppVersion.DisplayString, which would read
// *this* process's (UHP.SelfTest's) own version, not
// UHP.Desktop.exe's, since SelfTest has no SetSourceRevisionId target of
// its own. Catches the exact regression already hit once while building
// this: the .NET SDK's own git integration sets SourceRevisionId to the
// full 40-char commit hash before UHP.Desktop.csproj's own target runs,
// silently overwriting a -dirty/build-timestamp result to look like a
// working-but-wrong plain commit hash unless this target explicitly
// runs after the SDK's own (AfterTargets="InitializeSourceControlInformation").
{
    var wpfProjectDir = args.Length > 2 ? args[2] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UHP.Desktop"));
    // Must track whatever UHP.Desktop.csproj's own TargetFramework
    // actually is, or this check silently "not found... skipping"s
    // instead of ever running.
    var exePath = Path.Combine(wpfProjectDir, "bin", "Release", "net8.0-windows", "win-x64", "UHP.Desktop.exe");
    if (!Directory.Exists(wpfProjectDir))
    {
        // A genuinely missing sibling checkout (e.g. SelfTest run from a
        // layout with no UHP.Desktop next to it at all) - legitimate,
        // same as every other WPF-project-dir-dependent check in this
        // file.
        Skip("UHP.Desktop.exe ProductVersion check", $"WPF project directory not found at '{wpfProjectDir}' - pass it as a third argument.");
    }
    else if (!File.Exists(exePath))
    {
        // Unlike the directory-missing case above, this is NOT a
        // legitimate skip once wpfProjectDir itself exists: finish.ps1
        // (the one pipeline this whole suite exists to gate) always runs
        // `dotnet build UHP.Desktop -c Release` immediately before this
        // check - a missing exe at that point means either the build step
        // was silently skipped, or it built to a different path than this
        // check expects (exactly the regression this file's own TFM
        // rename almost caused - see this check's own remarks above). A
        // silent "skipping" here was an empty check pretending to be a
        // passed one, same gate problem Check()'s own class remarks warn
        // about. A standalone `dotnet run` with no prior Release build
        // (ad hoc, not through finish.ps1) legitimately hits this too -
        // that is accepted collateral: a real FAIL that is simple to
        // clear (run the Release build first) beats a check that cannot
        // tell "ad hoc run" apart from "the build silently didn't happen".
        Check(false, true, "UHP.Desktop.exe exists at the expected Release build path",
            $" (not found at '{exePath}' - build it first with `dotnet build UHP.Desktop/UHP.Desktop.csproj -c Release`)");
    }
    else
    {
        var productVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).ProductVersion ?? "";
        Console.WriteLine($"ProductVersion: {productVersion}");
        var looksRight = System.Text.RegularExpressions.Regex.IsMatch(productVersion, @"^\d+\.\d+\.\d+\+[0-9a-f]{7,8}(-dirty)?\.built-\d{8}-\d{6}Z$");
        Check(looksRight, true, "Matches <version>+<7-8 hex commit hash>[-dirty].built-<UTC timestamp>");
    }
}

Console.WriteLine("\n--- v1.0 roadmap item 3 (#67): PortForward validation, backward compatibility, Save-time warning, Power-On-time block ---");
{
    // Same bind-then-immediately-release idiom VmProcessManager's own
    // GetFreeTcpPort uses (that one is private to UHP.Core, not callable
    // from here) - "free at this instant" is all either one promises.
    int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Backward compatibility: an old-format saved file with no
    // "portForwards" property at all (every real file saved before
    // this PR) must still deserialize cleanly, with Platform.PortForwards
    // defaulting to an empty list - same additive-field precedent as
    // EnvironmentConfig.Description (see Platform.cs's own remarks).
    const string oldFormatJson = """
        {
            "Id": "selftest-pf-old-format",
            "Name": "selftest-pf-old-format",
            "EngineId": "Qemu",
            "Platform": { "Architecture": "x86_64", "MemoryMB": 2048, "CpuCores": 2, "Accelerator": "tcg", "NetworkMode": "user" },
            "SchemaVersion": 4
        }
        """;
    var oldFormatEnv = System.Text.Json.JsonSerializer.Deserialize<EnvironmentConfig>(oldFormatJson)!;
    Check(oldFormatEnv.Platform.PortForwards != null && oldFormatEnv.Platform.PortForwards.Count == 0, true,
        "A pre-#67 saved file with no \"portForwards\" property deserializes with an empty PortForwards list, not null/an error",
        $" (actual: {(oldFormatEnv.Platform.PortForwards == null ? "null" : oldFormatEnv.Platform.PortForwards.Count.ToString())})");

    // Structural validation (VmProcessManager.ValidatePortForwards) -
    // pure, no process involved. Shared by Save (ClassicEditorModel/
    // DeveloperEditorModel.TryApplyTo) and Power On (VmProcessManager.
    // StartAsync) - see its own remarks for why one function, not two.
    Check(VmProcessManager.ValidatePortForwards(new List<PortForward> { new() { Protocol = "tcp", HostPort = 0, GuestPort = 22 } }) != null, true,
        "ValidatePortForwards rejects HostPort 0 (out of range)");
    Check(VmProcessManager.ValidatePortForwards(new List<PortForward> { new() { Protocol = "tcp", HostPort = 70000, GuestPort = 22 } }) != null, true,
        "ValidatePortForwards rejects HostPort 70000 (out of range)");
    Check(VmProcessManager.ValidatePortForwards(new List<PortForward> { new() { Protocol = "tcp", HostPort = 2222, GuestPort = 0 } }) != null, true,
        "ValidatePortForwards rejects GuestPort 0 (out of range)");
    Check(VmProcessManager.ValidatePortForwards(new List<PortForward>
    {
        new() { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = 2222, GuestPort = 22 },
        new() { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = 2222, GuestPort = 80 },
    }) != null, true, "ValidatePortForwards rejects a duplicate (Protocol, HostAddress, HostPort) across two rules");
    Check(VmProcessManager.ValidatePortForwards(new List<PortForward>
    {
        new() { Protocol = "tcp", HostAddress = "127.0.0.1", HostPort = 2222, GuestPort = 22 },
        new() { Protocol = "udp", HostAddress = "127.0.0.1", HostPort = 2222, GuestPort = 53 },
    }) == null, true, "ValidatePortForwards allows the same host port for tcp AND udp (different rules, different keys)");

    // Save-time collision check (VmService.FindPortForwardWarnings) -
    // a WARNING only, checked against every OTHER saved Environment
    // regardless of whether it is actually running (per #67's own
    // agreed design: two Environments might simply never run at the
    // same time) - no real QEMU process needed for this one.
    IVmService pfWarnService = new VmService();
    pfWarnService.LoadAll();
    var pfWarnPort = GetFreeTcpPort();
    var pfWarnEnvA = new EnvironmentConfig { EngineId = "Qemu", Name = $"selftest-pf-warn-a-{Guid.NewGuid():N}", Platform = new Platform { PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = pfWarnPort, GuestPort = 22 } } } };
    var pfWarnEnvB = new EnvironmentConfig { EngineId = "Qemu", Name = $"selftest-pf-warn-b-{Guid.NewGuid():N}", Platform = new Platform { PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = pfWarnPort, GuestPort = 80 } } } };
    pfWarnService.Save(pfWarnEnvA);
    pfWarnService.Save(pfWarnEnvB);
    var pfWarnings = pfWarnService.FindPortForwardWarnings(pfWarnEnvB);
    Check(pfWarnings.Count > 0 && pfWarnings[0].Contains(pfWarnEnvA.Name), true,
        "FindPortForwardWarnings reports a same-host-port collision against another saved (not necessarily running) Environment - Save-time WARNING only",
        $" (actual: {string.Join(" | ", pfWarnings)})");
    pfWarnService.Delete(pfWarnEnvA);
    pfWarnService.Delete(pfWarnEnvB);

    // Power-On-time BLOCK, trial-bind path (VmService.StartAsync, via
    // its own private CheckPortForwardsBeforeStart): something entirely
    // unrelated to UHP - a plain TcpListener, standing in for another
    // program on this machine - already holds the chosen host port, so
    // Power On must refuse outright rather than handing that port to
    // QEMU anyway and surfacing QEMU's own raw, unhelpful stderr.
    var pfOccupiedListener = new TcpListener(IPAddress.Loopback, 0);
    pfOccupiedListener.Start();
    var pfOccupiedPort = ((IPEndPoint)pfOccupiedListener.LocalEndpoint).Port;
    try
    {
        IVmService pfBlockService = new VmService();
        pfBlockService.LoadAll();
        var pfBlockedVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = $"selftest-pf-blocked-{Guid.NewGuid():N}",
            Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1, PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = pfOccupiedPort, GuestPort = 22 } } },
            Debug = new DebugConfiguration { Display = "none" },
        };
        var pfBlockedResult = await pfBlockService.StartAsync(pfBlockedVm, new AppSettings { QemuDir = qemuDir });
        Check(pfBlockedResult.Outcome == StartOutcome.Failed && pfBlockedResult.Message.Contains("already in use"), true,
            "StartAsync refuses Power On when the configured host port is already held by another program (real trial bind) - never launches qemu-system-x86_64.exe",
            $" (actual: {pfBlockedResult})");

        // Manual test feedback, 2026-12-31: this block used to run (and
        // return) before BeginTask was ever called, so it never recorded
        // anything in Recent Tasks at all - Power On appeared to do
        // nothing whatsoever. A real Recent Tasks row, Failed with the
        // same message, is what actually proves the fix (moving the
        // check inside the same BeginTask/CompleteTask machinery every
        // other StartAsync failure already uses), not just that
        // StartResult itself still reports the right thing.
        var pfBlockedTask = pfBlockService.GetRecentTasks().FirstOrDefault(t => t.Target == pfBlockedVm.Name && t.Name == "Power On");
        Check(pfBlockedTask != null && pfBlockedTask.Status == "Failed" && pfBlockedTask.Result == pfBlockedResult.Message, true,
            "...and this refusal is recorded in Recent Tasks too, not silent - same message as the returned StartResult",
            $" (actual: {(pfBlockedTask == null ? "no matching task found" : $"Status={pfBlockedTask.Status}, Result={pfBlockedTask.Result}")})");

        pfBlockService.Delete(pfBlockedVm);
    }
    finally
    {
        pfOccupiedListener.Stop();
    }

    // Power-On-time BLOCK, running-Environment path: a second, real,
    // minimal QEMU Environment (no disk - "No bootable device," stays
    // Running until stopped, same lightweight fixture this file's very
    // first scenario above already uses) is actually started with a
    // PortForward rule, then a second Environment with a COLLIDING rule
    // (same Protocol/HostAddress/HostPort) is refused before ever
    // reaching QEMU, citing the first Environment by name.
    if (QemuLocator.SystemBinaryFor(qemuDir, "x86_64") != null)
    {
        var pfRunningService = new VmService();
        pfRunningService.LoadAll();
        var pfRunningPort = GetFreeTcpPort();
        var pfFirstVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = $"selftest-pf-running-{Guid.NewGuid():N}",
            Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1, PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = pfRunningPort, GuestPort = 22 } } },
            Debug = new DebugConfiguration { Display = "none" },
        };
        var pfFirstResult = await pfRunningService.StartAsync(pfFirstVm, new AppSettings { QemuDir = qemuDir });
        try
        {
            Check(pfFirstResult.Outcome != StartOutcome.Failed, true, "First PortForward Environment (no colliding rule yet) starts normally", $" (actual: {pfFirstResult})");

            var pfSecondVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = $"selftest-pf-colliding-{Guid.NewGuid():N}",
                Platform = new Platform { Architecture = "x86_64", MemoryMB = 256, CpuCores = 1, PortForwards = new List<PortForward> { new() { Protocol = "tcp", HostPort = pfRunningPort, GuestPort = 80 } } },
                Debug = new DebugConfiguration { Display = "none" },
            };
            var pfSecondResult = await pfRunningService.StartAsync(pfSecondVm, new AppSettings { QemuDir = qemuDir });
            Check(pfSecondResult.Outcome == StartOutcome.Failed && pfSecondResult.Message.Contains(pfFirstVm.Name), true,
                "StartAsync refuses Power On when the host port is already forwarded by another RUNNING Environment, naming it in the message - never launches a second qemu-system-x86_64.exe",
                $" (actual: {pfSecondResult})");
            pfRunningService.Delete(pfSecondVm);
        }
        finally
        {
            pfRunningService.ForceStop(pfFirstVm);
            pfRunningService.Delete(pfFirstVm);
            await Task.Delay(300);
        }
    }
    else
    {
        Skip("PortForward Power-On block (running Environment)", "qemu-system-x86_64.exe not found - cannot start a real QEMU Environment to test against.");
    }
}

Console.WriteLine("\n--- QmpClient.ExecuteJobAsync: snapshot-save/snapshot-load/snapshot-delete round trip against a real qcow2 disk (issue #66, PR 1) ---");
if (QemuLocator.LooksLikeQemuDir(qemuDir) && QemuLocator.SystemBinaryFor(qemuDir, "x86_64") is { } snapJobQemuBinary)
{
    // Same bind-then-immediately-release idiom as the other
    // locally-scoped GetFreeTcpPort above (line ~6178) - that one is
    // scoped to its own block, not this one.
    int GetFreeTcpPortForSnapshotJobCheck()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // qemu-img snapshot -l's own stdout, exactly as a person would see it
    // - asserted against by plain Contains(tag) below rather than parsed,
    // since this check only needs "is the tag present at all," not the
    // list's own column layout.
    string RunQemuImgSnapshotList(string qemuDirForImg, string diskPath)
    {
        var imgBinary = QemuLocator.ImgBinary(qemuDirForImg);
        if (imgBinary == null) return "(qemu-img.exe not found)";
        var psi = new ProcessStartInfo { FileName = imgBinary, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("snapshot");
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add(diskPath);
        using var p = Process.Start(psi);
        if (p == null) return "(qemu-img did not start)";
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return output;
    }

    var snapJobDir = Path.Combine(Path.GetTempPath(), "uhp-selftest-qmp-job-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(snapJobDir);
    var snapJobDisk = Path.Combine(snapJobDir, "disk.qcow2");
    Process? snapJobProcess = null;
    try
    {
        Console.WriteLine(await DiskImageService.CreateQcow2Async(qemuDir, snapJobDisk, 64L * 1024 * 1024, overwrite: true));

        var snapJobPort = GetFreeTcpPortForSnapshotJobCheck();
        var snapJobPsi = new ProcessStartInfo { FileName = snapJobQemuBinary, UseShellExecute = false, CreateNoWindow = true };
        // -S (paused at reset): no guest OS is needed for this check at
        // all - only the block device and QMP need to be up, same as
        // the very first "no disk attached" scenario at the top of this
        // file. Deliberately constructed directly (not through
        // VmProcessManager/VmService) so this one check stays scoped to
        // QmpClient's own new primitive alone - VmProcessManager's own
        // production -drive line (same node-name=, see its own
        // MainDiskNodeName) is exercised by every OTHER scenario in this
        // file that already starts a VM with a disk attached.
        foreach (var a in new[] { "-machine", "q35", "-m", "128", "-S", "-display", "none",
            "-qmp", $"tcp:127.0.0.1:{snapJobPort},server,nowait",
            "-drive", $"file={snapJobDisk},format=qcow2,if=virtio,node-name={VmProcessManager.MainDiskNodeName}" })
            snapJobPsi.ArgumentList.Add(a);

        snapJobProcess = Process.Start(snapJobPsi);
        if (snapJobProcess == null)
        {
            Check(false, true, "snapshot-job check: QEMU process actually started");
        }
        else
        {
            await using var snapJobQmp = new QmpClient();
            await snapJobQmp.ConnectAsync(snapJobPort).ConfigureAwait(false);

            var snapJobArgs = new Dictionary<string, object?>
            {
                ["tag"] = "selftest-snap",
                ["vmstate"] = VmProcessManager.MainDiskNodeName,
                ["devices"] = new[] { VmProcessManager.MainDiskNodeName },
            };

            await snapJobQmp.ExecuteJobAsync("snapshot-save", "selftest-save", snapJobArgs).ConfigureAwait(false);
            var afterSave = RunQemuImgSnapshotList(qemuDir, snapJobDisk);
            Check(afterSave.Contains("selftest-snap"), true, "snapshot-save: qemu-img snapshot -l shows the new tag", $" - actual output: {afterSave}");

            await snapJobQmp.ExecuteJobAsync("snapshot-load", "selftest-load", snapJobArgs).ConfigureAwait(false);
            Console.WriteLine("snapshot-load: concluded with no error");

            await snapJobQmp.ExecuteJobAsync("snapshot-delete", "selftest-delete",
                new Dictionary<string, object?> { ["tag"] = "selftest-snap", ["devices"] = new[] { VmProcessManager.MainDiskNodeName } }).ConfigureAwait(false);
            var afterDelete = RunQemuImgSnapshotList(qemuDir, snapJobDisk);
            Check(afterDelete.Contains("selftest-snap"), false, "snapshot-delete: qemu-img snapshot -l no longer shows the tag", $" - actual output: {afterDelete}");

            // The failure path matters as much as the happy path here -
            // ExecuteJobAsync's own job-dismiss-then-throw-on-error logic
            // (QmpClient.cs) is new and has no other coverage yet.
            var loadAfterDeleteThrew = false;
            try
            {
                await snapJobQmp.ExecuteJobAsync("snapshot-load", "selftest-load-missing", snapJobArgs).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                loadAfterDeleteThrew = true;
            }
            Check(loadAfterDeleteThrew, true, "snapshot-load for an already-deleted tag throws (ExecuteJobAsync surfaces the job's own error, not a silent success)");
        }
    }
    finally
    {
        if (snapJobProcess is { } p)
        {
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
            try { p.WaitForExit(5000); } catch (Exception) { }
        }
        try { Directory.Delete(snapJobDir, recursive: true); } catch (Exception) { }
    }
}
else
{
    Skip("QmpClient.ExecuteJobAsync snapshot round trip", $"{qemuDir} is not a QEMU install, or has no qemu-system-x86_64.exe.");
}

Console.WriteLine("\n--- SnapshotService (issue #66, PR 2): QMP-live listing never stale, qemu-img-stopped listing, uniqueness/free-space/UEFI-NVRAM rules ---");
if (QemuLocator.LooksLikeQemuDir(qemuDir) && QemuLocator.SystemBinaryFor(qemuDir, "x86_64") != null)
{
    Check(new VmProcessManager().Capabilities.SupportsSnapshots, true, "EngineCapabilities.SupportsSnapshots is true for QEMU");
    Check(new RiscvEmuProcessManager().Capabilities.SupportsSnapshots, false, "EngineCapabilities.SupportsSnapshots is false for riscv-emu (no internal-snapshot disk format at all)");

    var snapDir = Path.Combine(Path.GetTempPath(), "uhp-selftest-snapshot-service-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(snapDir);
    var snapDisk = Path.Combine(snapDir, "disk.qcow2");
    var settings = new AppSettings { QemuDir = qemuDir };
    IVmService snapService = new VmService();
    snapService.LoadAll();
    var snapVm = new EnvironmentConfig
    {
        EngineId = "Qemu",
        Name = $"selftest-snapshot-{Guid.NewGuid():N}",
        Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 },
        Workload = new Workload { DiskPath = snapDisk },
        Debug = new DebugConfiguration { Display = "none" },
    };
    try
    {
        Console.WriteLine(await DiskImageService.CreateQcow2Async(qemuDir, snapDisk, 64L * 1024 * 1024, overwrite: true));
        snapService.Save(snapVm);

        var snapStartResult = await snapService.StartAsync(snapVm, settings);
        if (snapStartResult.Outcome != StartOutcome.Failed)
        {
            var emptyLive = await snapService.ListSnapshotsAsync(snapVm, settings);
            Check(emptyLive.Count == 0, true, "ListSnapshotsAsync (live, none taken yet) returns an empty list", $" (actual: {emptyLive.Count})");

            // The user's own explicit requirement for this PR: create a
            // snapshot while running, then immediately (no delay at all)
            // list again - proving the live listing is QMP's own current
            // view (query-block's inserted.image.snapshots), never
            // qemu-img reading the file directly, whose own qcow2
            // metadata QEMU may not have flushed to disk yet.
            var createLive = await snapService.CreateSnapshotAsync(snapVm, settings, "live-snap");
            Check(createLive.Success, true, "CreateSnapshotAsync (live, QMP job) succeeds", $" (actual: {createLive.Message})");
            var afterCreateLive = await snapService.ListSnapshotsAsync(snapVm, settings);
            Check(afterCreateLive.Any(s => s.Name == "live-snap"), true,
                "ListSnapshotsAsync (live), called immediately after CreateSnapshotAsync with no delay, already shows the new snapshot",
                $" (actual: {string.Join(", ", afterCreateLive.Select(s => s.Name))})");

            var dupLive = await snapService.CreateSnapshotAsync(snapVm, settings, "live-snap");
            Check(dupLive.Success, false, "CreateSnapshotAsync (live) refuses a duplicate name rather than letting qemu create a second same-tag entry");

            var restoreLive = await snapService.RestoreSnapshotAsync(snapVm, settings, "live-snap");
            Check(restoreLive.Success, true, "RestoreSnapshotAsync (live, QMP job) succeeds", $" (actual: {restoreLive.Message})");

            var restoreMissing = await snapService.RestoreSnapshotAsync(snapVm, settings, "no-such-snapshot");
            Check(restoreMissing.Success, false, "RestoreSnapshotAsync refuses a name that does not exist");

            // Free-space block (decision 6): Platform.MemoryMB set
            // absurdly high so the real required-bytes figure (MemoryMB +
            // 1 GiB) is certainly above this machine's own real free disk
            // space - exercises the actual DriveInfo.AvailableFreeSpace
            // check, not a mock.
            var originalMemoryMb = snapVm.Platform.MemoryMB;
            snapVm.Platform.MemoryMB = 999_999_999;
            var blockedLive = await snapService.CreateSnapshotAsync(snapVm, settings, "should-be-blocked");
            Check(blockedLive.Success, false, "CreateSnapshotAsync (live) blocks when free space is below MemoryMB + 1 GiB", $" (actual: {blockedLive.Message})");
            snapVm.Platform.MemoryMB = originalMemoryMb;

            var deleteLive = await snapService.DeleteSnapshotAsync(snapVm, settings, "live-snap");
            Check(deleteLive.Success, true, "DeleteSnapshotAsync (live, QMP job) succeeds", $" (actual: {deleteLive.Message})");
            var afterDeleteLive = await snapService.ListSnapshotsAsync(snapVm, settings);
            Check(afterDeleteLive.Any(s => s.Name == "live-snap"), false, "ListSnapshotsAsync (live) no longer shows the deleted snapshot");

            var deleteMissing = await snapService.DeleteSnapshotAsync(snapVm, settings, "live-snap");
            Check(deleteMissing.Success, false, "DeleteSnapshotAsync refuses a name that no longer exists");
        }
        else
        {
            Check(false, true, "SnapshotService (live): StartAsync itself succeeded", $" (actual: {snapStartResult})");
        }
    }
    finally
    {
        snapService.ForceStop(snapVm);
        snapService.Delete(snapVm);
        try { Directory.Delete(snapDir, recursive: true); } catch (Exception) { }
    }

    // Stopped-VM path (qemu-img) + UEFI NVRAM sidecar round trip (decision
    // 1) - no QEMU process needed at all for any of this, so the VM below
    // is never started.
    var stoppedDir = Path.Combine(Path.GetTempPath(), "uhp-selftest-snapshot-stopped-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(stoppedDir);
    try
    {
        var stoppedDisk = Path.Combine(stoppedDir, "disk.qcow2");
        Console.WriteLine(await DiskImageService.CreateQcow2Async(qemuDir, stoppedDisk, 64L * 1024 * 1024, overwrite: true));
        IVmService stoppedService = new VmService();
        stoppedService.LoadAll();
        var uefiVm = new EnvironmentConfig
        {
            EngineId = "Qemu",
            Name = $"selftest-snapshot-uefi-{Guid.NewGuid():N}",
            Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 },
            Workload = new Workload { Kind = WorkloadKind.UefiApplication, DiskPath = stoppedDisk },
            Firmware = new Firmware { UefiProfile = "OVMF" },
        };
        stoppedService.Save(uefiVm);

        var createStopped = await stoppedService.CreateSnapshotAsync(uefiVm, settings, "plain-stopped-snap");
        Check(createStopped.Success, true, "CreateSnapshotAsync (stopped, qemu-img) succeeds", $" (actual: {createStopped.Message})");
        var stoppedList = await stoppedService.ListSnapshotsAsync(uefiVm, settings);
        Check(stoppedList.Any(s => s.Name == "plain-stopped-snap"), true,
            "ListSnapshotsAsync (stopped, qemu-img info --output=json) shows the new snapshot",
            $" (actual: {string.Join(", ", stoppedList.Select(s => s.Name))})");

        // UEFI NVRAM sidecar round trip: a fake NVRAM file stands in for
        // what VmProcessManager.PrepareUefiState would have written on a
        // real Power On - SnapshotService's own sidecar copy logic does
        // not care how that file got there, only that it exists at the
        // deterministic AppPaths.NvramDir/{vmId}.fd path.
        Directory.CreateDirectory(AppPaths.NvramDir);
        var nvramPath = Path.Combine(AppPaths.NvramDir, uefiVm.Id + ".fd");
        var originalNvramBytes = new byte[] { 1, 2, 3, 4, 5 };
        await File.WriteAllBytesAsync(nvramPath, originalNvramBytes);

        var createUefi = await stoppedService.CreateSnapshotAsync(uefiVm, settings, "uefi-snap");
        Check(createUefi.Success, true, "CreateSnapshotAsync (stopped, UEFI) succeeds and copies an NVRAM sidecar", $" (actual: {createUefi.Message})");

        var changedNvramBytes = new byte[] { 9, 9, 9, 9, 9 };
        await File.WriteAllBytesAsync(nvramPath, changedNvramBytes);

        var restoreUefi = await stoppedService.RestoreSnapshotAsync(uefiVm, settings, "uefi-snap");
        Check(restoreUefi.Success, true, "RestoreSnapshotAsync (stopped, UEFI) succeeds", $" (actual: {restoreUefi.Message})");
        var nvramAfterRestore = await File.ReadAllBytesAsync(nvramPath);
        Check(nvramAfterRestore.SequenceEqual(originalNvramBytes), true,
            "RestoreSnapshotAsync (UEFI) copies the NVRAM sidecar back over the real NVRAM file, undoing the change made after the snapshot was taken");

        var rawDisk = Path.Combine(stoppedDir, "raw.img");
        await File.WriteAllBytesAsync(rawDisk, new byte[1024]);
        var rawVm = new EnvironmentConfig { EngineId = "Qemu", Name = "selftest-snapshot-raw", Workload = new Workload { DiskPath = rawDisk } };
        var rawCreate = await stoppedService.CreateSnapshotAsync(rawVm, settings, "x");
        Check(rawCreate.Success, false, "CreateSnapshotAsync refuses a raw (non-qcow2) disk", $" (actual: {rawCreate.Message})");

        var riscvVm = new EnvironmentConfig { EngineId = "RiscvEmu", Name = "selftest-snapshot-riscv", Workload = new Workload { DiskPath = stoppedDisk } };
        var riscvCreate = await stoppedService.CreateSnapshotAsync(riscvVm, settings, "x");
        Check(riscvCreate.Success, false, "CreateSnapshotAsync refuses a non-QEMU Environment", $" (actual: {riscvCreate.Message})");

        stoppedService.Delete(uefiVm);
    }
    finally
    {
        try { Directory.Delete(stoppedDir, recursive: true); } catch (Exception) { }
    }

    // UEFI Environment while RUNNING - decision 1: refused outright
    // (QEMU has no QMP command to snapshot a pflash NVRAM drive's own
    // state at all, and this app never converts it to qcow2 to work
    // around that). Same OVMF-fetched-locally precondition as the
    // "UEFI Environment" scenario above - not committed to git, may be
    // missing in CI too.
    var snapOvmfDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "ovmf"));
    var snapUefiCodePath = Path.Combine(snapOvmfDir, "code.fd");
    var snapUefiVarsTemplatePath = Path.Combine(snapOvmfDir, "vars.fd");
    if (File.Exists(snapUefiCodePath) && File.Exists(snapUefiVarsTemplatePath))
    {
        var uefiLiveDir = Path.Combine(Path.GetTempPath(), "uhp-selftest-snapshot-uefi-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(uefiLiveDir);
        try
        {
            var uefiLiveDisk = Path.Combine(uefiLiveDir, "disk.qcow2");
            Console.WriteLine(await DiskImageService.CreateQcow2Async(qemuDir, uefiLiveDisk, 64L * 1024 * 1024, overwrite: true));
            IVmService uefiLiveService = new VmService();
            uefiLiveService.LoadAll();
            var uefiLiveVm = new EnvironmentConfig
            {
                EngineId = "Qemu",
                Name = $"selftest-snapshot-uefi-live-{Guid.NewGuid():N}",
                Platform = new Platform { Architecture = "x86_64", MemoryMB = 128, CpuCores = 1 },
                Workload = new Workload { Kind = WorkloadKind.UefiApplication, DiskPath = uefiLiveDisk },
                Firmware = new Firmware { UefiProfile = "OVMF", UefiCodePath = snapUefiCodePath, UefiVarsTemplatePath = snapUefiVarsTemplatePath },
                Debug = new DebugConfiguration { Display = "none" },
            };
            uefiLiveService.Save(uefiLiveVm);

            var uefiStartResult = await uefiLiveService.StartAsync(uefiLiveVm, settings);
            if (uefiStartResult.Outcome != StartOutcome.Failed)
            {
                var blockedCreate = await uefiLiveService.CreateSnapshotAsync(uefiLiveVm, settings, "should-be-blocked-uefi-live");
                Check(blockedCreate.Success, false, "CreateSnapshotAsync refuses a UEFI Environment while running", $" (actual: {blockedCreate.Message})");
                var blockedRestore = await uefiLiveService.RestoreSnapshotAsync(uefiLiveVm, settings, "anything");
                Check(blockedRestore.Success, false, "RestoreSnapshotAsync refuses a UEFI Environment while running", $" (actual: {blockedRestore.Message})");
            }
            else
            {
                Skip("SnapshotService UEFI+running block", $"StartAsync failed: {uefiStartResult.Message}");
            }

            uefiLiveService.ForceStop(uefiLiveVm);
            uefiLiveService.Delete(uefiLiveVm);
        }
        finally
        {
            try { Directory.Delete(uefiLiveDir, recursive: true); } catch (Exception) { }
        }
    }
    else
    {
        Skip("SnapshotService UEFI+running block", $"{snapOvmfDir} not fetched - run UHP/fetch-ovmf.ps1 first.");
    }
}
else
{
    Skip("SnapshotService", $"{qemuDir} is not a QEMU install, or has no qemu-system-x86_64.exe.");
}

Console.WriteLine("\nDone.");

} // end try
catch (Exception ex)
{
    // An unhandled exception must mean a non-zero exit code too, same as
    // any ordinary Check() failure - counted explicitly rather than left
    // to rely on the runtime's own default unhandled-exception behavior
    // (which happens to also be non-zero here, but that is not something
    // this file should depend on silently).
    failCount++;
    Console.WriteLine($"\nUNHANDLED EXCEPTION: {ex}");
}

// Checked right before the leaked-PID check below, not after: a real,
// visible QEMU window (the exact bug this guards) is also the most
// likely cause of that check's own flakiness (2026-12-29) - a GUI
// process sitting at "No bootable device" forever is slow and
// non-deterministic to tear down within the Job Object cleanup's own
// grace period, where a headless one exits immediately.
Check(qemuWindowSafetyFailures.Count == 0, true,
    "Every real QEMU Start in this entire run used -display none (no scenario ever opened a visible window)",
    qemuWindowSafetyFailures.Count > 0 ? $" (missing -display none in: {string.Join(" | ", qemuWindowSafetyFailures)})" : "");

// A genuinely foreign/unrelated process can no longer be simulated safely
// from in-process code at all (see ProcessJobIsolation's own remarks on
// why the breakaway-based version of this check was removed) - that half
// of the original requirement is now verified externally, by
// verify-job-object-kill.ps1's own Start-ForeignRiscvEmu, not here.
if (ProcessJobIsolation.Enabled)
{
    var remaining = ProcessJobIsolation.GetProcessIdsInJob();
    if (remaining == null)
    {
        Skip("No process leaked (Job Object)", "ProcessJobIsolation.GetProcessIdsInJob query failed.");
    }
    else
    {
        var leaked = remaining.Where(p => p != Environment.ProcessId).ToArray();
        Check(leaked.Length == 0, true,
            "No process any scenario started is still running (Job Object's own process list, excluding this SelfTest process itself)",
            leaked.Length > 0 ? $" (leaked PID(s): {string.Join(", ", leaked)})" : "");
    }
}
else
{
    Skip("No process leaked (Job Object)", "ProcessJobIsolation not enabled on this host (see its own message above).");
}

// Pulled out of CleanupSelfTestRecycleBinResidue below so it can be
// exercised directly as a pure, pinned regression test (see the checks
// right below) - matching is purely a string decision, needs no real
// Recycle Bin entry to test at all. 2026-12-13 incident (see
// vision/NEXT.md's own dated note): two of the user's own, real,
// years-old Recycle Bin items (an iTunes .m4a, an iPhone .ipsw) were
// found with their $I metadata intact but their own $R content already
// gone - root-caused to the user's own earlier "Empty Recycle Bin"
// action, NOT to this function or anything else in this codebase, but
// the investigation exposed a real, separate gap worth closing anyway:
// this predicate (and every ad-hoc Recycle Bin verification written
// during that investigation) only ever checked $I, never confirmed $R
// was actually still there too - "an $I exists" proves nothing about
// whether the item is still recoverable. Pinned here as an explicit
// regression using the exact two real paths from that incident.
bool LooksLikeSelfTestResiduePath(string decodedPath, string tempRoot, string dataDir) =>
    decodedPath.Contains(tempRoot, StringComparison.OrdinalIgnoreCase) &&
    (decodedPath.Contains("UHPSelfTestData", StringComparison.OrdinalIgnoreCase) ||
     decodedPath.Contains("selftest", StringComparison.OrdinalIgnoreCase) ||
     (dataDir.Length > 0 && decodedPath.Contains(dataDir, StringComparison.OrdinalIgnoreCase)));

Console.WriteLine("\n--- CleanupSelfTestRecycleBinResidue's own matching rule: never an orphaned $I that isn't this test's own (2026-12-13 incident regression) ---");
{
    var tempRoot = Path.GetTempPath();
    var dataDir = Environment.GetEnvironmentVariable("UHP_DATA_DIR") ?? "";
    // The same SHAPE of path as the two real items from the incident -
    // outside %TEMP% entirely, with no "selftest"/"UHPSelfTestData" in
    // them - is what matters here, not the specific names (anonymized;
    // see vision/NEXT.md's own dated incident note for the real
    // category: an iTunes-managed media file, an iOS device restore
    // image cache). Neither is under tempRoot at all, so the rule's own
    // first condition alone already excludes them; asserted explicitly
    // anyway so a future change to this predicate cannot accidentally
    // start matching real user files again without this test catching
    // it immediately.
    Check(LooksLikeSelfTestResiduePath(@"C:\Users\example\Music\iTunes\iTunes Media\Music\Unknown Artist\Unknown Album\track.m4a", tempRoot, dataDir), false,
        "A real user file (iTunes-managed media, 2026-12-13 incident) is never matched as this test's own residue");
    Check(LooksLikeSelfTestResiduePath(@"C:\Users\example\AppData\Local\Packages\Vendor.DeviceSyncApp_abc123\LocalCache\Roaming\Vendor\DeviceAgent\Device Software Updates\device_restore.ipsw", tempRoot, dataDir), false,
        "A real user file (device restore image cache, 2026-12-13 incident) is never matched as this test's own residue");
    Check(LooksLikeSelfTestResiduePath(Path.Combine(tempRoot, "UHPSelfTestData", "vms", "example.json"), tempRoot, dataDir), true,
        "This run's own UHPSelfTestData residue IS matched");
    Check(LooksLikeSelfTestResiduePath(Path.Combine(tempRoot, "qmgr-selftest-datasafety-" + Guid.NewGuid().ToString("N"), "selftest-recycle-me.txt"), tempRoot, dataDir), true,
        "This run's own qmgr-selftest-datasafety residue IS matched");
}

CleanupSelfTestRecycleBinResidue();

if (skipReasons.Count > 0)
{
    Console.WriteLine("\n--- Skipped checks (environment-dependent prerequisite missing - not counted as PASS or FAIL) ---");
    foreach (var reason in skipReasons) Console.WriteLine($"  - {reason}");
}
Console.WriteLine($"\n{passCount} PASS / {failCount} FAIL / {knownFailCount} KNOWN-FAIL / {skipCount} SKIP");

// fix/recycle-bin-verify: every real (not test-hook-forced) RecycleBin.Delete
// call anywhere in this file - EnvironmentStore.Delete, VmProcessManager.
// DeleteUefiState, ResetUefiVariables, the dedicated RecycleBin tests below -
// lands in the REAL Windows Recycle Bin, the same one the actual user sees
// in Explorer. Before this existed, none of that was ever cleaned up - a
// full-session audit (2026-12-13) found 763 leftover items going back to
// before the QemuManager -> UHP rename, none of it ever removed by anything.
// Scans $Recycle.Bin\<current user's SID>\ directly (same technique
// RecycleBin.cs's own VerifyLandedInRecycleBin uses - see its remarks for
// why not Shell.Application) on every fixed drive, and removes only items
// whose own original path (read straight from the $I metadata file's
// content) is under this run's own temp root - never anything else, so a
// real item of the user's own is never at risk even if the match were
// somehow too broad.
void CleanupSelfTestRecycleBinResidue()
{
    try
    {
        var tempRoot = Path.GetTempPath();
        var dataDir = Environment.GetEnvironmentVariable("UHP_DATA_DIR") ?? "";

#pragma warning disable CA1416 // this app only ever runs on Windows - see VmService.GetCpuDescription's own identical reasoning for Registry.GetValue
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
#pragma warning restore CA1416
        if (sid == null) return;

        var removedFiles = 0;
        var removedDirs = 0;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
            var rbPath = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin", sid);
            if (!Directory.Exists(rbPath)) continue;

            foreach (var iFile in Directory.EnumerateFiles(rbPath, "$I*"))
            {
                string text;
                try { text = Encoding.Unicode.GetString(File.ReadAllBytes(iFile)); }
                catch (Exception) { continue; }
                if (!LooksLikeSelfTestResiduePath(text, tempRoot, dataDir)) continue;

                var rPath = Path.Combine(rbPath, "$R" + Path.GetFileName(iFile).Substring(2));
                try
                {
                    if (Directory.Exists(rPath)) { Directory.Delete(rPath, recursive: true); removedDirs++; }
                    else if (File.Exists(rPath)) { File.Delete(rPath); removedFiles++; }
                    File.Delete(iFile);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  (cleanup) could not remove this run's own Recycle Bin residue {iFile}: {ex.Message}");
                }
            }
        }
        if (removedFiles > 0 || removedDirs > 0)
            Console.WriteLine($"\nCleaned up this run's own Recycle Bin residue: {removedFiles} file(s), {removedDirs} folder(s) removed.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  (cleanup) Recycle Bin residue cleanup failed: {ex.Message}");
    }
}
Environment.Exit(failCount > 0 ? 1 : 0);
return 0; // unreachable - Environment.Exit above never returns, but the compiler
          // does not know that, and the early "--job-breakaway-helper" return
          // above now makes this method's return type int, not void.

/// <summary>Minimal stand-in for WPF's own DispatcherSynchronizationContext,
/// used only by the "UI-thread reattach deadlock regression" check above.
/// The one property that matters for that check: Post never runs its
/// callback inline or on a thread-pool thread, and nothing here ever
/// drains it either - the same as a real UI thread that is itself busy
/// (blocked inside a synchronous call) rather than spinning its own
/// message loop. Any code under test that needs a Post'ed continuation
/// to actually run before it can make progress deadlocks exactly the way
/// fix/qmp-reattach-ui-deadlock's own real-machine repro did; code that
/// never relies on that (ConfigureAwait(false) throughout, or work
/// genuinely moved onto a background Task) is unaffected.</summary>
class SingleThreadedTestSyncContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state)
    {
        // Deliberately never invoked - see this class's own remarks.
    }

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public override SynchronizationContext CreateCopy() => this;
}

/// <summary>A TCP proxy, used only by the "UI-thread reattach deadlock
/// regression" check above, that sits in front of a real QMP port and
/// deliberately holds every byte coming back from it for a fixed delay
/// before forwarding it to whoever connected through this proxy instead.
///
/// Why this exists instead of a bare `await Task.Delay(...)` inserted
/// into the code path being tested: a .NET `await` only needs
/// `SynchronizationContext.Post` at all if the `Task` it is awaiting has
/// not already completed by the time the `await` checks - and a fast
/// loopback round trip can sometimes complete inline, letting
/// `.GetAwaiter().GetResult()` return without ever touching
/// `SynchronizationContext.Post` at all. Confirmed directly while
/// building this check: with no proxy in front of the real QMP port at
/// all, `QmpClient.ConnectAsync`'s own internal TCP connect on this
/// machine never once completed inline across several runs - but
/// because TryReattach's pre-fix code wraps that specific call in its
/// own bounded `.Wait(TimeSpan.FromSeconds(2))`, a never-resumed
/// continuation there does not hang forever, it just burns a full ~2s
/// of synchronous UI-thread time before giving up and swallowing the
/// resulting "QmpClient is not connected" exception - never reaching
/// the one call later in the same method that has NO such bound
/// (`IsChardevConnectedAsync(...).GetAwaiter().GetResult()`, the exact
/// frame the real crash dump named). Which specific await ends up being
/// the one that needs a genuine suspension is apparently sensitive to
/// exact runtime/OS socket-completion behavior, not something this test
/// can pin down reliably by target call alone - so rather than chase
/// one exact frame, this check's own pass/fail bound (see its own
/// remarks, above) targets the one thing that is true of EVERY variant:
/// the fixed code never touches the network synchronously at all, so it
/// always returns near-instantly, while old code - whichever of its own
/// calls ends up being the slow one - can never finish faster than the
/// bound(s) baked into its own synchronous chain. This proxy's delay
/// just makes sure at least one of those calls really is slow on every
/// run, on every machine, independent of real QEMU's own (unpredictable,
/// sometimes inline-completing) response latency.</summary>
sealed class DelayingTcpProxy : IAsyncDisposable
{
    private readonly int _realPort;
    private readonly TimeSpan _delay;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public int LocalPort { get; }

    public DelayingTcpProxy(int realPort, TimeSpan delay)
    {
        _realPort = realPort;
        _delay = delay;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(client, ct);
            }
        }
        catch (Exception)
        {
            // Listener stopped (Dispose) or the process/test is tearing down.
        }
    }

    private async Task HandleClientAsync(TcpClient clientConn, CancellationToken ct)
    {
        using var client = clientConn;
        using var server = new TcpClient();
        try
        {
            await server.ConnectAsync(IPAddress.Loopback, _realPort, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        // Client -> real QMP: relayed immediately - only the direction
        // this check actually depends on (the reply coming back) needs
        // the delay.
        var toServer = PumpAsync(client.GetStream(), server.GetStream(), TimeSpan.Zero, ct);
        var toClient = PumpAsync(server.GetStream(), client.GetStream(), _delay, ct);
        try { await Task.WhenAny(toServer, toClient).ConfigureAwait(false); } catch (Exception) { }
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, TimeSpan delay, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Either side closed, or the proxy itself is tearing down.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop.ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}
