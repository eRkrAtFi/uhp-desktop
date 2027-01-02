using System;
using System.Collections.Generic;
using System.Text.Json;

namespace UHP.Core.Models;

/// <summary>One qcow2 internal snapshot (issue #66) - the same shape QMP's
/// own query-block (inserted.image.snapshots, read while a VM is running)
/// and qemu-img's own "info --output=json" (its own top-level
/// "snapshots", read only while stopped) both return, confirmed directly
/// against a real QEMU 11.1.0/qemu-img. Deliberately never "snapshot -l"
/// (no --output=json support at all for that subcommand, confirmed
/// directly too) and never read from qemu-img at all while a VM is
/// running - see Services.SnapshotService's own remarks for why a
/// file-level read while running is not guaranteed to be current.</summary>
public record DiskSnapshotInfo(string Id, string Name, DateTimeOffset CreatedUtc, long VmStateSizeBytes)
{
    /// <summary>Parses either JSON source's own "snapshots" array
    /// (identical shape in both) into this app's own model - the one
    /// place that shape is read, shared by
    /// Services.QmpClient.QuerySnapshotsAsync (live) and
    /// Services.DiskImageService.ListSnapshotsAsync (stopped).</summary>
    public static IReadOnlyList<DiskSnapshotInfo> ParseArray(JsonElement snapshotsArray)
    {
        var list = new List<DiskSnapshotInfo>();
        foreach (var s in snapshotsArray.EnumerateArray())
        {
            var id = s.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var name = s.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var dateSec = s.TryGetProperty("date-sec", out var dsEl) ? dsEl.GetInt64() : 0L;
            var vmStateSize = s.TryGetProperty("vm-state-size", out var vsEl) ? vsEl.GetInt64() : 0L;
            list.Add(new DiskSnapshotInfo(id, name, DateTimeOffset.FromUnixTimeSeconds(dateSec), vmStateSize));
        }
        return list;
    }
}
