using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UHP.Core.Services;

/// <summary>
/// A minimal client for QEMU's own management protocol, QMP
/// (https://wiki.qemu.org/Documentation/QMP): newline-delimited JSON over a
/// TCP socket that QEMU listens on when started with
/// <c>-qmp tcp:127.0.0.1:&lt;port&gt;,server,nowait</c>.
///
/// This is what lets the app ask a real question ("is this VM actually
/// running, or did the guest crash?") and issue a graceful ACPI shutdown,
/// instead of only ever being able to kill the process.
/// </summary>
public class QmpClient : IAsyncDisposable
{
    /// <summary>How long the raw TCP connect plus QEMU's own initial
    /// greeting are allowed to take before giving up - a fresh connection
    /// attempt either reaches a listening QEMU almost instantly or it
    /// does not reach one at all (nothing on the other end plausibly
    /// takes seconds just to accept a loopback connection and say hello),
    /// so this is deliberately shorter than <see cref="CommandTimeout"/>.</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long any one command (the mandatory capabilities
    /// handshake, or any later command) is allowed to wait for QEMU's
    /// reply before giving up - QEMU's own commands normally reply
    /// near-instantly, so this is "clearly broken," not "a bit slow."
    /// Without this, a QEMU that accepted the TCP connection but then
    /// hung (or simply never speaks QMP) left every caller - Stop (ACPI),
    /// live status polling - awaiting a ReadLineAsync that would never
    /// complete (ARCHITECTURE_AUDIT.md recommendation #4).</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    /// <summary>timeout, if given, overrides only the connect + initial-
    /// greeting phase (<see cref="ConnectTimeout"/>'s own default) - the
    /// capabilities handshake that follows always uses
    /// <see cref="CommandTimeout"/>, the same as every later ExecuteAsync
    /// call.</summary>
    public async Task ConnectAsync(int port, TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? ConnectTimeout;

        _tcp = new TcpClient();
        try
        {
            using var connectCts = new CancellationTokenSource(effectiveTimeout);
            await _tcp.ConnectAsync("127.0.0.1", port, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Could not connect to QMP on port {port} within {effectiveTimeout.TotalSeconds:0}s.");
        }

        _stream = _tcp.GetStream();
        _reader = new StreamReader(_stream, Encoding.UTF8);
        _writer = new StreamWriter(_stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        // QEMU greets every new QMP connection with {"QMP": {...}} before it
        // will accept any command.
        await ReadLineWithTimeoutAsync(effectiveTimeout).ConfigureAwait(false);

        // The capabilities handshake is mandatory; QEMU rejects every other
        // command until this succeeds - CommandTimeout, not the connect
        // timeout above, since this is itself a command round trip.
        await ExecuteAsync("qmp_capabilities", timeout: CommandTimeout).ConfigureAwait(false);
    }

    /// <summary>Sends one QMP command and returns its "return" payload.
    /// Throws if QEMU answers with an "error" object instead, or if it
    /// does not answer at all within <paramref name="timeout"/> (default:
    /// see <see cref="CommandTimeout"/>).</summary>
    public async Task<JsonElement> ExecuteAsync(string command, object? arguments = null, TimeSpan? timeout = null)
    {
        if (_writer == null || _reader == null)
            throw new InvalidOperationException("QmpClient is not connected.");

        var effectiveTimeout = timeout ?? CommandTimeout;
        string requestJson = arguments == null
            ? JsonSerializer.Serialize(new { execute = command })
            : JsonSerializer.Serialize(new { execute = command, arguments });
        await _writer.WriteLineAsync(requestJson).ConfigureAwait(false);

        // QEMU can interleave asynchronous "event" notifications with command
        // replies; skip events and keep reading until the matching reply.
        while (true)
        {
            var line = await ReadLineWithTimeoutAsync(effectiveTimeout).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("event", out _)) continue;

            if (root.TryGetProperty("error", out var error))
            {
                var desc = error.TryGetProperty("desc", out var d) ? d.GetString() : "unknown QMP error";
                throw new InvalidOperationException($"QMP command '{command}' failed: {desc}");
            }
            if (root.TryGetProperty("return", out var ret)) return ret.Clone();
            // Neither error nor return: not a reply to our command, keep reading.
        }
    }

    /// <summary>Issues a job-based QMP command - snapshot-save/snapshot-
    /// load/snapshot-delete (issue #66), or any future command that
    /// follows the same job-id/query-jobs/job-dismiss shape - and waits
    /// for that job to actually conclude before returning. Unlike a plain
    /// <see cref="ExecuteAsync"/> call, whose own "return" for a job
    /// command means only that the job was *created* (QEMU reports the
    /// real outcome later, asynchronously, as a "concluded" status on
    /// query-jobs), this polls query-jobs every 50ms until that happens.
    /// Confirmed directly against a real QEMU 11.1.0: a concluded job
    /// does NOT dismiss itself - it would sit in query-jobs forever
    /// otherwise - so job-dismiss is always issued here, on both success
    /// and failure, rather than leaving every caller to remember to.
    /// <paramref name="arguments"/> must NOT include "job-id" itself -
    /// this method adds it, from <paramref name="jobId"/>, so a caller
    /// never has to spell a QMP argument name C# cannot (a property
    /// name cannot contain a hyphen) and never has to keep the same ID
    /// in two places. Throws if the job concludes with an error (QEMU's
    /// own error text), or if <paramref name="pollTimeout"/> (default:
    /// see <see cref="CommandTimeout"/>) elapses first.</summary>
    public async Task ExecuteJobAsync(string command, string jobId, IReadOnlyDictionary<string, object?> arguments, TimeSpan? pollTimeout = null)
    {
        var effectiveTimeout = pollTimeout ?? CommandTimeout;
        var fullArguments = new Dictionary<string, object?>(arguments) { ["job-id"] = jobId };
        // This call's own "return" means only "job accepted" - it carries
        // nothing else useful, so it is deliberately discarded here.
        await ExecuteAsync(command, fullArguments).ConfigureAwait(false);

        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (true)
        {
            var jobs = await ExecuteAsync("query-jobs").ConfigureAwait(false);
            JsonElement? match = null;
            foreach (var job in jobs.EnumerateArray())
            {
                if (job.TryGetProperty("id", out var idProp) && idProp.GetString() == jobId)
                {
                    match = job;
                    break;
                }
            }

            if (match is { } m && m.TryGetProperty("status", out var statusProp) && statusProp.GetString() == "concluded")
            {
                string? error = m.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null ? e.GetString() : null;
                await ExecuteAsync("job-dismiss", new Dictionary<string, object?> { ["id"] = jobId }).ConfigureAwait(false);
                if (error != null) throw new InvalidOperationException($"QMP job '{command}' (id {jobId}) failed: {error}");
                return;
            }

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"QMP job '{command}' (id {jobId}) did not conclude within {effectiveTimeout.TotalSeconds:0}s.");
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>One line, or throws TimeoutException after <paramref
    /// name="timeout"/> instead of waiting forever, and IOException if the
    /// connection closed cleanly instead of answering at all.</summary>
    private async Task<string> ReadLineWithTimeoutAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        string? line;
        try
        {
            line = await _reader!.ReadLineAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"QMP did not respond within {timeout.TotalSeconds:0}s.");
        }
        if (line == null) throw new IOException("QMP connection closed unexpectedly.");
        return line;
    }

    /// <summary>The qcow2 internal snapshots currently on the block node
    /// named nodeName, straight from QEMU's own live view (query-block's
    /// own inserted.image.snapshots) - confirmed directly (issue #66 PR 2)
    /// that this already reflects a snapshot-save that just concluded,
    /// with no extra delay. The one and only way this app ever lists
    /// snapshots for a RUNNING VM - never qemu-img, whose own
    /// "snapshot -l" has no JSON output at all and, more importantly,
    /// reads the file directly: QEMU's own in-memory qcow2 metadata can
    /// be ahead of whatever is already flushed to disk, so a file-level
    /// read while running is not guaranteed to be current. Empty if
    /// nodeName is not found (e.g. no media inserted) or has no
    /// snapshots yet.</summary>
    public async Task<IReadOnlyList<Models.DiskSnapshotInfo>> QuerySnapshotsAsync(string nodeName)
    {
        var blocks = await ExecuteAsync("query-block").ConfigureAwait(false);
        foreach (var dev in blocks.EnumerateArray())
        {
            if (!dev.TryGetProperty("inserted", out var inserted)) continue;
            if (!inserted.TryGetProperty("node-name", out var nn) || nn.GetString() != nodeName) continue;
            if (!inserted.TryGetProperty("image", out var image)) return Array.Empty<Models.DiskSnapshotInfo>();
            if (!image.TryGetProperty("snapshots", out var snaps)) return Array.Empty<Models.DiskSnapshotInfo>();
            return Models.DiskSnapshotInfo.ParseArray(snaps);
        }
        return Array.Empty<Models.DiskSnapshotInfo>();
    }

    /// <summary>Returns QEMU's run state: "running", "paused", "shutdown", etc.</summary>
    public async Task<string> QueryStatusAsync()
    {
        var result = await ExecuteAsync("query-status").ConfigureAwait(false);
        return result.TryGetProperty("status", out var s) ? s.GetString() ?? "unknown" : "unknown";
    }

    /// <summary>Requests an ACPI power-down, the same as pressing the power
    /// button on real hardware - the guest OS decides whether and how to shut
    /// down, and may take some time or never respond.</summary>
    public Task PowerdownAsync() => ExecuteAsync("system_powerdown");

    /// <summary>Asks QEMU to exit immediately. Still graceful from the host's
    /// perspective (clean process exit), but not from the guest's.</summary>
    public Task QuitAsync() => ExecuteAsync("quit");

    /// <summary>Resumes a VM started with "-S" (paused at reset) - see
    /// VmProcessManager.StartAsync's own remarks for why every QEMU VM now
    /// starts paused: QMP must actually be connected before any guest code
    /// runs, closing a real race where a very short-lived guest could exit
    /// before this app's own QMP retry loop ever connected at all.</summary>
    public Task ContAsync() => ExecuteAsync("cont");

    /// <summary>Whether a given chardev (by its own "id", e.g.
    /// "consolesock" - query-chardev calls this "label") currently has a
    /// client actually attached. For a "server=on,wait=off" socket
    /// chardev, "filename" is prefixed "disconnected:" until QEMU's own
    /// event loop has called accept() on a pending connection and wired
    /// it into the chardev backend - a client-side TcpClient.ConnectAsync
    /// returning successfully only proves the OS completed the TCP
    /// handshake and queued the connection in QEMU's listen backlog, not
    /// that QEMU itself has gotten to it yet. Used by
    /// VmProcessManager.StartAsync to confirm the console is actually
    /// attached before "cont" resumes the guest - see its own remarks for
    /// the real, otherwise-unexplained data loss this closes.</summary>
    public async Task<bool> IsChardevConnectedAsync(string label)
    {
        var result = await ExecuteAsync("query-chardev").ConfigureAwait(false);
        foreach (var entry in result.EnumerateArray())
        {
            if (!entry.TryGetProperty("label", out var l) || l.GetString() != label) continue;
            var filename = entry.TryGetProperty("filename", out var f) ? f.GetString() ?? "" : "";
            return !filename.StartsWith("disconnected:", StringComparison.Ordinal);
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _writer?.Dispose();
        _reader?.Dispose();
        if (_stream != null) await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp?.Dispose();
    }
}
