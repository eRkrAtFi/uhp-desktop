using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>Result of a Create/Restore/Delete snapshot operation - unlike
/// ListSnapshotsAsync (which has nothing to fail at beyond "not
/// applicable, return empty"), these can genuinely fail for reasons the
/// caller needs to show (wrong engine, raw disk, UEFI while running, not
/// enough free space, name already taken/not found, qemu-img/QMP's own
/// error). Message is set either way - the error text on failure, or a
/// human-readable confirmation (with a low-disk-space warning appended,
/// if applicable) on success.</summary>
public readonly record struct SnapshotOperationResult(bool Success, string Message)
{
    public static SnapshotOperationResult Ok(string message) => new(true, message);
    public static SnapshotOperationResult Fail(string message) => new(false, message);
}

/// <summary>QEMU qcow2 internal snapshots (issue #66) - wraps QMP's own
/// job-based snapshot-save/-load/-delete while a VM is running, and
/// qemu-img's own "snapshot" subcommand while it is stopped, behind one
/// engine-agnostic-shaped API. QEMU only (EngineCapabilities.
/// SupportsSnapshots) - riscv-emu's own disk support is always a flat raw
/// image, with no internal-snapshot format at all, so every method here
/// refuses outright for a non-QEMU Environment or a raw-backed disk
/// (Services.DiskImageService.LooksLikeQcow2 - a per-Environment runtime
/// check, deliberately not baked into EngineCapabilities itself).
///
/// NVRAM (UEFI) decision: a LIVE snapshot is only ever offered for a
/// BIOS Environment (no Firmware.UefiProfile) - QEMU has no QMP command
/// to snapshot a pflash NVRAM drive's own state at all (it is always raw
/// format, which has no internal-snapshot capability, same gap as a raw
/// main disk), and this app never converts it to qcow2 to work around
/// that. A UEFI Environment can only be snapshotted while stopped, and
/// its NVRAM file (AppPaths.NvramDir/{vmId}.fd) is copied to a
/// deterministic sidecar path alongside the qcow2 snapshot itself, and
/// copied back on Restore - see NvramSidecarPath's own remarks.
///
/// Free space (decision 6): a LIVE snapshot needs room for the
/// snapshotted disk's own delta writes plus a full copy of the guest's
/// RAM (the "vmstate" QMP embeds in the qcow2 file itself) - blocked
/// below Platform.MemoryMB + 1 GiB of free space on the disk's own
/// volume. A STOPPED snapshot has no vmstate to write at all - blocked
/// only below a flat 1 GiB. Below 10% of the volume's own total
/// capacity is a warning appended to a successful result, never a
/// block - a volume that is merely getting full is the user's own
/// call, not this app's to make for them.</summary>
public class SnapshotService
{
    private const long OneGiB = 1024L * 1024 * 1024;

    private readonly VmProcessManager _qemu;

    public SnapshotService(VmProcessManager qemu)
    {
        _qemu = qemu;
    }

    /// <summary>Deterministic sidecar path for a UEFI Environment's own
    /// NVRAM file at the moment a given snapshot name was created -
    /// copied from AppPaths.NvramDir/{vmId}.fd on Create, copied back on
    /// Restore, deleted alongside the qcow2 tag on Delete. Hashed rather
    /// than embedding the snapshot name literally (decision 4: a
    /// snapshot name is free text) - this way every character a person
    /// can type in that field is automatically safe as a filename
    /// component, with no separate sanitization step of its own that
    /// could disagree with Windows' own filename rules, or collide two
    /// different names sanitizing to the same string.</summary>
    internal static string NvramSidecarPath(string vmId, string snapshotName)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotName)))[..16].ToLowerInvariant();
        return Path.Combine(AppPaths.NvramDir, $"{vmId}.snapshot-{hash}.fd");
    }

    private static bool IsUefi(EnvironmentConfig vm) => !string.IsNullOrWhiteSpace(vm.Firmware.UefiProfile);

    /// <summary>Null (no problem) unless vm is not a QEMU Environment, has
    /// no disk attached, or (only ever checked while STOPPED) that disk
    /// is not qcow2 - the one check every method below needs first,
    /// before asking anything else.
    ///
    /// The qcow2-magic-byte check (DiskImageService.LooksLikeQcow2) opens
    /// the file directly with a plain .NET FileStream - confirmed
    /// directly (issue #66 PR 2) that this throws a sharing-violation
    /// IOException, caught and reported as "false," while a real QEMU
    /// process currently has that same file open, which every live VM's
    /// own main disk always does. So this is only ever asked while
    /// stopped - while live, a raw-backed node is instead caught
    /// naturally by QEMU's own QMP job command itself (snapshot-save/
    /// -load/-delete all fail outright, with a real QEMU error text, on
    /// a non-qcow2 node), never by this app trying to peek at the file
    /// itself.</summary>
    private static string? CheckApplicable(EnvironmentConfig vm, bool live)
    {
        if (vm.EngineId != "Qemu") return "Snapshots are only supported for QEMU Environments.";
        if (string.IsNullOrWhiteSpace(vm.Workload.DiskPath)) return "This Environment has no disk attached.";
        if (!live && !DiskImageService.LooksLikeQcow2(vm.Workload.DiskPath)) return "This Environment's disk is not a qcow2 image - raw disks do not support snapshots.";
        return null;
    }

    /// <summary>Null (no problem) if enough free space exists on the
    /// disk's own volume for the snapshot about to be taken - see this
    /// class's own remarks for the exact thresholds. Separate from any
    /// low-disk-space warning text, which a caller appends to a
    /// successful result afterward, never blocks on its own.</summary>
    private static string? CheckFreeSpaceBlock(EnvironmentConfig vm, bool live)
    {
        var requiredBytes = live ? (long)vm.Platform.MemoryMB * 1024 * 1024 + OneGiB : OneGiB;
        var drive = GetDrive(vm.Workload.DiskPath);
        if (drive == null) return null; // Can't resolve the volume at all - not this check's problem to invent a number for.
        if (drive.AvailableFreeSpace >= requiredBytes) return null;
        return $"Not enough free space on {drive.Name} for a {(live ? "live" : "stopped")} snapshot " +
               $"(need at least {FormatBytes(requiredBytes)}, {FormatBytes(drive.AvailableFreeSpace)} free).";
    }

    /// <summary>Non-blocking low-disk-space warning text, or null - see
    /// this class's own remarks on the 10% threshold.</summary>
    private static string? CheckFreeSpaceWarning(EnvironmentConfig vm)
    {
        var drive = GetDrive(vm.Workload.DiskPath);
        if (drive == null || drive.TotalSize <= 0) return null;
        if (drive.AvailableFreeSpace >= drive.TotalSize / 10) return null;
        return $"Warning: {drive.Name} has less than 10% free space ({FormatBytes(drive.AvailableFreeSpace)} of {FormatBytes(drive.TotalSize)}).";
    }

    private static DriveInfo? GetDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatBytes(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.##} GiB";

    /// <summary>Every snapshot currently on this Environment's own main
    /// disk - live, via QMP's own current view (never stale - see
    /// QmpClient.QuerySnapshotsAsync's own remarks), or via qemu-img
    /// while stopped. Empty (not an error) if vm is not a QEMU
    /// Environment, has no disk, or that disk is not qcow2.</summary>
    public async Task<IReadOnlyList<DiskSnapshotInfo>> ListSnapshotsAsync(EnvironmentConfig vm, AppSettings settings)
    {
        var live = _qemu.IsRunning(vm.Id);
        if (CheckApplicable(vm, live) != null) return Array.Empty<DiskSnapshotInfo>();

        if (live && _qemu.GetQmpPort(vm.Id) is { } port)
        {
            try
            {
                await using var qmp = new QmpClient();
                await qmp.ConnectAsync(port).ConfigureAwait(false);
                return await qmp.QuerySnapshotsAsync(VmProcessManager.MainDiskNodeName).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return Array.Empty<DiskSnapshotInfo>();
            }
        }

        return await DiskImageService.ListSnapshotsAsync(settings.QemuDir, vm.Workload.DiskPath).ConfigureAwait(false);
    }

    public async Task<SnapshotOperationResult> CreateSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var live = _qemu.IsRunning(vm.Id);
        if (CheckApplicable(vm, live) is { } applicableError) return SnapshotOperationResult.Fail(applicableError);
        if (string.IsNullOrWhiteSpace(name)) return SnapshotOperationResult.Fail("A snapshot name is required.");

        if (live && IsUefi(vm))
            return SnapshotOperationResult.Fail("UEFI Environments can only be snapshotted while stopped (NVRAM has no live-snapshot equivalent).");

        if (CheckFreeSpaceBlock(vm, live) is { } spaceError) return SnapshotOperationResult.Fail(spaceError);

        var existing = await ListSnapshotsAsync(vm, settings).ConfigureAwait(false);
        if (existing.Any(s => s.Name == name))
            return SnapshotOperationResult.Fail($"A snapshot named \"{name}\" already exists.");

        if (live)
        {
            var port = _qemu.GetQmpPort(vm.Id);
            if (port == null) return SnapshotOperationResult.Fail("This Environment's QMP port is not available.");
            try
            {
                await using var qmp = new QmpClient();
                await qmp.ConnectAsync(port.Value).ConfigureAwait(false);
                await qmp.ExecuteJobAsync("snapshot-save", $"uhp-snapshot-save-{Guid.NewGuid():N}", new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["tag"] = name,
                    ["vmstate"] = VmProcessManager.MainDiskNodeName,
                    ["devices"] = new[] { VmProcessManager.MainDiskNodeName },
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return SnapshotOperationResult.Fail($"snapshot-save failed: {ex.Message}");
            }
        }
        else
        {
            var error = await DiskImageService.CreateSnapshotAsync(settings.QemuDir, vm.Workload.DiskPath, name).ConfigureAwait(false);
            if (error != null) return SnapshotOperationResult.Fail(error);

            if (IsUefi(vm))
            {
                var nvramPath = Path.Combine(AppPaths.NvramDir, vm.Id + ".fd");
                if (File.Exists(nvramPath))
                    File.Copy(nvramPath, NvramSidecarPath(vm.Id, name), overwrite: true);
            }
        }

        var warning = CheckFreeSpaceWarning(vm);
        var message = $"Created snapshot \"{name}\".";
        return SnapshotOperationResult.Ok(warning == null ? message : $"{message} {warning}");
    }

    public async Task<SnapshotOperationResult> RestoreSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var live = _qemu.IsRunning(vm.Id);
        if (CheckApplicable(vm, live) is { } applicableError) return SnapshotOperationResult.Fail(applicableError);

        if (live && IsUefi(vm))
            return SnapshotOperationResult.Fail("UEFI Environments can only be restored while stopped (NVRAM has no live-snapshot equivalent).");

        var existing = await ListSnapshotsAsync(vm, settings).ConfigureAwait(false);
        if (!existing.Any(s => s.Name == name))
            return SnapshotOperationResult.Fail($"No snapshot named \"{name}\" exists.");

        if (live)
        {
            var port = _qemu.GetQmpPort(vm.Id);
            if (port == null) return SnapshotOperationResult.Fail("This Environment's QMP port is not available.");
            try
            {
                await using var qmp = new QmpClient();
                await qmp.ConnectAsync(port.Value).ConfigureAwait(false);
                await qmp.ExecuteJobAsync("snapshot-load", $"uhp-snapshot-load-{Guid.NewGuid():N}", new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["tag"] = name,
                    ["vmstate"] = VmProcessManager.MainDiskNodeName,
                    ["devices"] = new[] { VmProcessManager.MainDiskNodeName },
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return SnapshotOperationResult.Fail($"snapshot-load failed: {ex.Message}");
            }
            return SnapshotOperationResult.Ok($"Restored snapshot \"{name}\".");
        }

        var error = await DiskImageService.ApplySnapshotAsync(settings.QemuDir, vm.Workload.DiskPath, name).ConfigureAwait(false);
        if (error != null) return SnapshotOperationResult.Fail(error);

        if (!IsUefi(vm)) return SnapshotOperationResult.Ok($"Restored snapshot \"{name}\".");

        var sidecar = NvramSidecarPath(vm.Id, name);
        if (!File.Exists(sidecar))
            return SnapshotOperationResult.Ok($"Restored snapshot \"{name}\" (no NVRAM sidecar was found for it - UEFI variables were left unchanged).");

        Directory.CreateDirectory(AppPaths.NvramDir);
        File.Copy(sidecar, Path.Combine(AppPaths.NvramDir, vm.Id + ".fd"), overwrite: true);
        return SnapshotOperationResult.Ok($"Restored snapshot \"{name}\" (NVRAM variables restored too).");
    }

    public async Task<SnapshotOperationResult> DeleteSnapshotAsync(EnvironmentConfig vm, AppSettings settings, string name)
    {
        var live = _qemu.IsRunning(vm.Id);
        if (CheckApplicable(vm, live) is { } applicableError) return SnapshotOperationResult.Fail(applicableError);

        var existing = await ListSnapshotsAsync(vm, settings).ConfigureAwait(false);
        if (!existing.Any(s => s.Name == name))
            return SnapshotOperationResult.Fail($"No snapshot named \"{name}\" exists.");

        if (live)
        {
            var port = _qemu.GetQmpPort(vm.Id);
            if (port == null) return SnapshotOperationResult.Fail("This Environment's QMP port is not available.");
            try
            {
                await using var qmp = new QmpClient();
                await qmp.ConnectAsync(port.Value).ConfigureAwait(false);
                await qmp.ExecuteJobAsync("snapshot-delete", $"uhp-snapshot-delete-{Guid.NewGuid():N}", new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["tag"] = name,
                    ["devices"] = new[] { VmProcessManager.MainDiskNodeName },
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return SnapshotOperationResult.Fail($"snapshot-delete failed: {ex.Message}");
            }
        }
        else
        {
            var error = await DiskImageService.DeleteSnapshotAsync(settings.QemuDir, vm.Workload.DiskPath, name).ConfigureAwait(false);
            if (error != null) return SnapshotOperationResult.Fail(error);
        }

        // The NVRAM sidecar (if any) is a plain file this app owns outright,
        // independent of whether the main disk is running or not right now -
        // deleted unconditionally rather than only when IsUefi(vm), since a
        // workload type switch after the snapshot was taken must not leave
        // an orphaned sidecar behind with nothing left pointing at it.
        var sidecar = NvramSidecarPath(vm.Id, name);
        if (File.Exists(sidecar)) File.Delete(sidecar);

        return SnapshotOperationResult.Ok($"Deleted snapshot \"{name}\".");
    }
}
