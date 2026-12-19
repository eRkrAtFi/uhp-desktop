using System;

namespace UHP.Core.Models;

/// <summary>Which hand-built editor UserControl a Settings tab (and New
/// Environment) shows for this Environment - set once, by whichever New
/// Environment card created it (Classic for "Operating system", Developer
/// for "Kernel / bootloader" and "Bare-metal / embedded"), and never
/// re-derived from Workload.Kind afterward. Workload.Kind alone cannot
/// tell "Operating system" apart from "Kernel / bootloader" - both are
/// WorkloadKind.LinuxKernel - only the template chosen at creation time
/// knows which; EditorKind is what remembers that choice.</summary>
public enum EditorKind
{
    /// <summary>The "Operating system" template's own editor - only what
    /// a classic hypervisor asks for (name, media, disk, memory, CPU,
    /// network), nothing engine- or workload-internals-specific.</summary>
    Classic,

    /// <summary>The "Kernel / bootloader" and "Bare-metal / embedded"
    /// templates' own editor - the full schema, including Engine,
    /// Workload.Kind, Firmware, and Debug (GDB) fields Classic never
    /// shows. Also the default for any Environment saved before this
    /// field existed (see EnvironmentMigration.MigrateV3ToV4) - the
    /// superset editor has nothing that would be wrong to show for an
    /// Environment that used to only have the one generic dialog.</summary>
    Developer,
}

/// <summary>
/// The whole runnable setup the user creates, opens, and runs - see
/// vision/VISION.md's own data-model table. Replaces the single flat
/// <c>VmConfig</c> class (see Services.EnvironmentMigration's own
/// LegacyVmConfig, which is what that old shape is called now that it
/// only exists to be migrated away from) with the Platform/Firmware/
/// Workload/Debug split the vision calls for - not called "Environment"
/// directly because that name collides with System.Environment
/// everywhere this would otherwise need qualifying.
///
/// Persisted as one JSON file per Environment under
/// %APPDATA%\UHP\vms\&lt;Id&gt;.json by
/// <see cref="Services.EnvironmentStore"/> - same folder/naming VmStore
/// already used; only the shape inside each file changed, which
/// EnvironmentStore's own migration handles transparently on load.
/// </summary>
public class EnvironmentConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Environment";

    /// <summary>Free-form user notes - purely informational, nothing
    /// else in this app reads it. Added field, not a schema-version bump
    /// (see SchemaVersion's own remarks) - a pre-existing JSON file with
    /// no "description" property just deserializes this as "".</summary>
    public string Description { get; set; } = "";

    /// <summary>Which IEngine runs this - matches IEngine.Id exactly
    /// ("Qemu" or "RiscvEmu" today). Was VmConfig.Kind; renamed because
    /// "which engine" is what this has always actually meant, and every
    /// IEngine member already calls it that (see EngineRegistry.GetFor).</summary>
    public string EngineId { get; set; } = "Qemu";

    public Platform Platform { get; set; } = new();
    public Firmware Firmware { get; set; } = new();
    public Workload Workload { get; set; } = new();
    public DebugConfiguration Debug { get; set; } = new();

    /// <summary>See <see cref="EditorKind"/>'s own remarks. Defaults to
    /// Developer here too (not just via EnvironmentMigration.MigrateV3ToV4)
    /// since that is also the right value for a brand-new EnvironmentConfig
    /// nothing has set this on yet - EditorKind is normally overwritten
    /// immediately after construction by whichever New Environment card
    /// the caller actually picked (see NewEnvironmentTypeWindow).</summary>
    public EditorKind EditorKind { get; set; } = EditorKind.Developer;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Bumped only when this shape changes in a way old JSON
    /// cannot just deserialize straight into (a renamed/restructured
    /// field, not an added one with a sensible default) - see
    /// Services.EnvironmentMigration.CurrentSchemaVersion. A pre-
    /// migration VmConfig-shaped file has no such property at all, which
    /// JSON deserializes as 0 here - EnvironmentStore's own load treats
    /// that as "this still needs migrating," not a corrupt file.</summary>
    public int SchemaVersion { get; set; } = Services.EnvironmentMigration.CurrentSchemaVersion;
}
