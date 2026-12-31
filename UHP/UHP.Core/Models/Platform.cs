using System.Collections.Generic;

namespace UHP.Core.Models;

/// <summary>One QEMU user-mode NAT hostfwd rule (v1.0 roadmap item 3,
/// #67) - a host (address, port) that forwards into this Environment's
/// own guest on a fixed port. QEMU-only: riscv-emu's own NAT backend
/// (src/net.c) has no forwarding concept at all, so this is never read
/// for an Environment whose EngineId is "RiscvEmu" - see
/// VmProcessManager.BuildArguments's own hostfwd remarks.</summary>
public class PortForward
{
    /// <summary>"tcp" or "udp" - QEMU's own hostfwd syntax accepts
    /// nothing else. The Classic editor's own 3 presets are always tcp;
    /// the Developer editor's table offers a real choice.</summary>
    public string Protocol { get; set; } = "tcp";

    /// <summary>Defaults to loopback-only, deliberately - the same
    /// "no reason to listen on anything else unless asked" reasoning as
    /// Debug's own -gdb binding (see VmProcessManager.BuildArguments).
    /// A non-loopback value is an advanced, Developer-editor-only
    /// choice, shown with its own warning (reachable from the local
    /// network, not just this machine).</summary>
    public string HostAddress { get; set; } = "127.0.0.1";

    public int HostPort { get; set; }

    public int GuestPort { get; set; }
}

/// <summary>The emulated hardware - architecture, machine type, CPU,
/// memory, network backend - independent of what runs on it (see
/// <see cref="Workload"/>) or what boots it (see <see cref="Firmware"/>).
/// See vision/VISION.md's own data-model table. Not every engine uses
/// every field (riscv-emu has a fixed Architecture/MachineType/CpuCores
/// it does not read from here - see IEngine.GetConfigSchema for which
/// fields an engine's own editor actually shows), the same way
/// VmConfig's own fields used to apply to only one Kind or the other.</summary>
public class Platform
{
    public string Architecture { get; set; } = "x86_64";

    /// <summary>QEMU's -M/-machine value, e.g. "virt" for aarch64/arm/riscv.
    /// Empty means QEMU picks its own default machine type - fine for
    /// x86_64, but several other architectures have no usable default at
    /// all. Not used by riscv-emu (always "virt"-equivalent, fixed).</summary>
    public string MachineType { get; set; } = "";

    public int CpuCores { get; set; } = 2;

    /// <summary>For riscv-emu this becomes --mem (bytes = MemoryMB * 1024 *
    /// 1024); riscv-emu.exe's own default (see src/emu.h's MEM_SIZE) is
    /// 256 MB, but IEngine.CreateDraft fills in 512 MB here instead - see
    /// its own remarks.</summary>
    public int MemoryMB { get; set; } = 2048;

    /// <summary>"tcg" (software, always available) or "whpx" (Windows
    /// Hypervisor Platform). Not used by riscv-emu (there is only ever
    /// one way it executes - its own interpreter).</summary>
    public string Accelerator { get; set; } = "tcg";

    /// <summary>"user" for built-in NAT, or "none" for no NIC at all. For
    /// riscv-emu there is no backend choice (--net is the only one), so
    /// "user" means --net and anything else means no NIC.</summary>
    public string NetworkMode { get; set; } = "user";

    /// <summary>v1.0 roadmap item 3 (#67) - host-port -&gt; guest-port
    /// NAT forwarding rules, QEMU only (see PortForward's own remarks).
    /// Added field, not a schema-version bump - a pre-existing JSON file
    /// with no "portForwards" property just deserializes this as an
    /// empty list, same precedent as EnvironmentConfig.Description.
    /// Only meaningful when NetworkMode is "user" - ignored otherwise
    /// (there is no NAT backend for a rule to attach to with no NIC).</summary>
    public List<PortForward> PortForwards { get; set; } = new();
}
