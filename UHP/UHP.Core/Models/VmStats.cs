using System;

namespace UHP.Core.Models;

/// <summary>One push of live data for one VM - see Services.IVmService's
/// StatsReceived event. CpuPercent/MemoryBytes/Uptime/GuestDetail apply to
/// either engine (GuestDetail is always null for riscv-emu - no QMP-
/// equivalent channel exists there); Instructions/Mips are only ever
/// non-null for a riscv-emu VM, straight from its own "riscv-emu: stats
/// ..." stderr line (see riscv-emu/src/main.c), not estimated.
/// IsWaitingForDebugger is true while this run's own GDB stub is blocking
/// guest execution until a debugger connects - see
/// IEngine.IsWaitingForDebugger's own remarks for why this is always false
/// for QEMU (already visible via GuestDetail's own "paused").</summary>
public readonly record struct VmStats(
    VmState State,
    double CpuPercent,
    long MemoryBytes,
    TimeSpan? Uptime,
    string? GuestDetail,
    ulong? Instructions,
    double? Mips,
    bool IsWaitingForDebugger);
