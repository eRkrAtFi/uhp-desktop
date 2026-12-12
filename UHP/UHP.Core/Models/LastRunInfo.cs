using System;

namespace UHP.Core.Models;

/// <summary>What the Console tab shows read-only for a Stopped VM -
/// written once, as the run actually ends (see VmService's own
/// ProcessExited subscriber), by Services.LastRunStore. StartedAt is null
/// when this VmService instance never saw the run start (a VM reattached
/// already-running, or the app restarted mid-run) - never guessed or
/// backfilled; callers must handle that without erroring (e.g. "Last run:
/// unknown start" instead of a bogus/default date).</summary>
public class LastRunInfo
{
    public DateTime? StartedAt { get; set; }
    public DateTime CompletedAt { get; set; }

    /// <summary>The real OS exit code, or null if this engine instance
    /// never captured one (see IEngine.GetLastExitCode's own remarks).</summary>
    public int? ExitCode { get; set; }

    /// <summary>This run's own console output, capped (see
    /// LastRunStore.MaxOutputChars) - a shorter cap than the live,
    /// in-memory VmService._consoleBuffers, since this is meant for a
    /// quick "what happened last time" read, not a full scrollback.</summary>
    public string Output { get; set; } = "";
}
