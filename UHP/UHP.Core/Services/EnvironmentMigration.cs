using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>The pre-Environment/Platform/Workload shape every VM config
/// on disk used to be (was simply called "VmConfig") - kept only so
/// <see cref="EnvironmentMigration"/> has something to deserialize an old
/// file into. Nothing outside this file should ever reference this class;
/// every current caller wants <see cref="EnvironmentConfig"/> instead.
/// Field-for-field identical to the original VmConfig, since its only job
/// now is to accurately parse exactly what that class used to write.</summary>
public class LegacyVmConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "New VM";
    public string Kind { get; set; } = "Qemu";
    public string Architecture { get; set; } = "x86_64";
    public int MemoryMB { get; set; } = 2048;
    public int CpuCores { get; set; } = 2;
    public string DiskPath { get; set; } = "";
    public string CdromPath { get; set; } = "";
    public string Accelerator { get; set; } = "tcg";
    public string NetworkMode { get; set; } = "user";
    public string Display { get; set; } = "gtk";
    public string BootOrder { get; set; } = "c";
    public string MachineType { get; set; } = "";
    public string FirmwarePath { get; set; } = "";
    public string ExtraArgs { get; set; } = "";
    public string KernelPath { get; set; } = "";
    public string InitrdPath { get; set; } = "";
    public string ShutdownCommand { get; set; } = "poweroff";
    public string EnterSends { get; set; } = "CR";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Converts a pre-Environment/Platform/Workload VM config file (see
/// <see cref="LegacyVmConfig"/>) into an <see cref="EnvironmentConfig"/> -
/// vision/VISION.md's own data model, built step by step from the single
/// flat VmConfig class this replaces. See <see cref="EnvironmentStore"/>
/// for where this gets called (on load, transparently) and how the
/// original file is backed up first.
/// </summary>
public static class EnvironmentMigration
{
    /// <summary>Bumped only when EnvironmentConfig's own shape changes in
    /// a way old JSON cannot just deserialize straight into any more. A
    /// file with no SchemaVersion property at all (every pre-Environment
    /// VmConfig-shaped file) deserializes that as 0 - less than this -
    /// which is exactly the signal NeedsMigration checks for.
    ///
    /// 1: the original Environment/Platform/Workload/Debug split.
    /// 2 (v0.4.1): Workload.KernelPath/InitrdPath/KernelCmdline became
    /// real fields for QEMU too (see VmProcessManager's own
    /// GetConfigSchema) - see MigrateV1ToV2 for what a v1 file needs.
    /// 3 (UEFI development, roadmap item 4): Firmware.UefiProfile/
    /// UefiCodePath/UefiVarsTemplatePath and Workload.EfiAppPath added -
    /// see MigrateV2ToV3. No field transformation needed (an old v2 file
    /// simply has none of these yet, and their own C# defaults already
    /// cover that), only the version number itself moves forward - the
    /// whole reason this bump exists at all is IsFromNewerSchema below,
    /// not any migration step actually doing something.
    /// 4 (UX-2 PR 4, New Environment type picker): EnvironmentConfig.EditorKind
    /// added - see MigrateV3ToV4. Same shape as the v2-to-v3 bump: every
    /// pre-v4 Environment gets EditorKind.Developer explicitly (the
    /// superset editor), via a visible/auditable migration step rather
    /// than relying on EditorKind's own C# property default to quietly
    /// produce the same value.
    /// 5 (UX-2 PR 4 follow-up, manual test feedback 2026-12-19):
    /// Firmware.ManualOverride added - see MigrateV4ToV5 for why a v4
    /// UEFI-application Environment does NOT just get this field's own
    /// C# default (false for every other workload type, but not safe to
    /// assume blindly for this one - see that method's own remarks).
    ///
    /// #71 (v1.0: a stable, migration-tested data format): from v1.0
    /// onward, no field on EnvironmentConfig/Platform/Firmware/Workload/
    /// DebugConfiguration is ever removed or repurposed (given a
    /// different meaning under the same name) - only added, with a
    /// default that makes an old file's genuine absence of it
    /// unambiguous (see EnvironmentConfig.Description's own remarks for
    /// the pattern every addition since has already followed: an added
    /// field needs no SchemaVersion bump at all, only a bump changes
    /// what already exists in a way plain JSON deserialization cannot
    /// paper over by itself). A real historical file for every version
    /// in this comment is exercised end-to-end (load, save, reload,
    /// never quarantined) by UHP.SelfTest's own "#71: a real on-disk
    /// fixture for every schema version ever shipped" test - extend that
    /// fixture set, not just this comment, the next time a version is
    /// added here.</summary>
    public const int CurrentSchemaVersion = 5;

    /// <summary>True if the raw JSON for one config file predates this
    /// schema version and needs converting before use - checked directly
    /// against the parsed document rather than "do the new fields happen
    /// to look empty", since an EnvironmentConfig genuinely saved with
    /// default-looking values must not be re-migrated every load.</summary>
    public static bool NeedsMigration(JsonElement root) =>
        !root.TryGetProperty(nameof(EnvironmentConfig.SchemaVersion), out var v)
        || v.ValueKind != JsonValueKind.Number
        || v.GetInt32() < CurrentSchemaVersion;

    /// <summary>True if this EnvironmentConfig was saved by a build newer
    /// than this one (SchemaVersion ahead of what this build's own model
    /// knows about) - confirmed directly as a real risk, not hypothetical:
    /// System.Text.Json's default deserialization silently drops unknown
    /// JSON properties rather than failing, so an older build can load a
    /// newer-schema file (e.g. one with UEFI fields) without error and
    /// then, on the very next Save, silently write it back out missing
    /// everything it did not recognize. EnvironmentStore.Save refuses to
    /// write such a config at all - this predicate is what callers (the
    /// UI's own Edit flow in particular) should check first, so the
    /// refusal shows up as a clear message rather than an exception from
    /// deep inside Save.</summary>
    public static bool IsFromNewerSchema(EnvironmentConfig env) => env.SchemaVersion > CurrentSchemaVersion;

    /// <summary>fix/migration-quarantine: true when a config file's raw
    /// JSON already has the current Environment shape (a top-level
    /// Platform/Firmware/Workload/Debug object) but SchemaVersion is
    /// missing entirely - a file MigrateFromJson must never be allowed
    /// to touch. NeedsMigration/EnvironmentStore.LoadOne treat "no
    /// SchemaVersion property" as schemaVersion 0 and hand the whole
    /// file to MigrateFromJson, which deserializes it as the old flat
    /// LegacyVmConfig - on a file that is actually already new-shaped,
    /// that does not fail, it just leaves every LegacyVmConfig property
    /// at its own hardcoded default (no top-level "Architecture"/
    /// "DiskPath"/... property in this file for it to bind to), and
    /// Migrate(legacy) then builds a brand-new EnvironmentConfig almost
    /// entirely out of those wrong defaults and overwrites the real file
    /// with it - silent, total data loss for every field, confirmed by
    /// inspection rather than assumed.
    ///
    /// A genuine pre-Environment VmConfig file can never trip this: that
    /// shape is flat and has no "Platform"/"Firmware"/"Workload"/"Debug"
    /// property at all, so checking for any one of them is a safe,
    /// specific signal - this does not flag every SchemaVersion-less
    /// file, only one that could not possibly be the shape
    /// MigrateFromJson is about to assume it is.</summary>
    public static bool LooksLikeNewShapeMissingSchemaVersion(JsonElement root) =>
        !root.TryGetProperty(nameof(EnvironmentConfig.SchemaVersion), out _) &&
        (root.TryGetProperty(nameof(EnvironmentConfig.Platform), out _)
            || root.TryGetProperty(nameof(EnvironmentConfig.Firmware), out _)
            || root.TryGetProperty(nameof(EnvironmentConfig.Workload), out _)
            || root.TryGetProperty(nameof(EnvironmentConfig.Debug), out _));

    /// <summary>The actual field-by-field conversion - every
    /// LegacyVmConfig field lands in exactly one place in the v1 shape,
    /// nothing dropped, nothing invented - then immediately brought up to
    /// CurrentSchemaVersion via MigrateV1ToV2/MigrateV2ToV3/MigrateV3ToV4,
    /// same as a v1 file loaded directly would be. (Fixed as part of
    /// adding MigrateV3ToV4: this previously called only MigrateV1ToV2,
    /// leaving a from-scratch legacy file one version behind
    /// CurrentSchemaVersion until its *second* load - EnvironmentStore's
    /// own "migration genuinely only ever happens once per file" doc
    /// comment was not actually true for this one path.)</summary>
    public static EnvironmentConfig Migrate(LegacyVmConfig legacy) => MigrateV4ToV5(MigrateV3ToV4(MigrateV2ToV3(MigrateV1ToV2(new EnvironmentConfig
    {
        Id = legacy.Id,
        Name = legacy.Name,
        EngineId = legacy.Kind,
        Platform = new Platform
        {
            Architecture = legacy.Architecture,
            MachineType = legacy.MachineType,
            CpuCores = legacy.CpuCores,
            MemoryMB = legacy.MemoryMB,
            Accelerator = legacy.Accelerator,
            NetworkMode = legacy.NetworkMode,
        },
        Firmware = new Firmware
        {
            FirmwarePath = legacy.FirmwarePath,
        },
        Workload = new Workload
        {
            DiskPath = legacy.DiskPath,
            CdromPath = legacy.CdromPath,
            KernelPath = legacy.KernelPath,
            InitrdPath = legacy.InitrdPath,
            BootOrder = legacy.BootOrder,
            ExtraArgs = legacy.ExtraArgs,
            ShutdownCommand = legacy.ShutdownCommand,
        },
        Debug = new DebugConfiguration
        {
            Display = legacy.Display,
            EnterSends = legacy.EnterSends,
        },
        CreatedUtc = legacy.CreatedUtc,
        SchemaVersion = 1,
    }))));

    /// <summary>Parses raw JSON as the old flat shape and migrates it all
    /// the way to CurrentSchemaVersion - what EnvironmentStore.LoadAll
    /// calls for a file with no SchemaVersion property at all. Preserves
    /// VmStore's own historical "a riscv-emu VM saved before MemoryMB
    /// existed gets riscv-emu's own 512 MB default, not QEMU's 2048"
    /// fix-up, checked the same way it always was: against the raw JSON
    /// actually having the property, not against whatever value ended up
    /// in the deserialized object.</summary>
    public static EnvironmentConfig MigrateFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var legacy = JsonSerializer.Deserialize<LegacyVmConfig>(json)
            ?? throw new InvalidDataException("Could not parse legacy VM config JSON.");

        if (legacy.Kind == "RiscvEmu" && !doc.RootElement.TryGetProperty(nameof(LegacyVmConfig.MemoryMB), out _))
            legacy.MemoryMB = 512;

        return Migrate(legacy);
    }

    /// <summary>v0.4.1: Workload.KernelPath/InitrdPath/KernelCmdline
    /// became real, first-class fields for QEMU too (see
    /// VmProcessManager.GetConfigSchema) - previously the only way to
    /// boot a kernel directly under QEMU was to hand-type
    /// "-kernel ... -initrd ... -append ..." into Workload.ExtraArgs.
    /// Brings a v1 EnvironmentConfig (every one saved under v0.4.0) up to
    /// date two different ways depending on engine:
    ///
    /// - riscv-emu: ExtraArgs only ever meant "the kernel command line"
    ///   for this engine (see RiscvEmuBoot's own --append) - its value
    ///   moves to KernelCmdline outright, and ExtraArgs is cleared (it
    ///   has no other meaning for riscv-emu to preserve).
    /// - QEMU: ExtraArgs is parsed with the same quoting rules
    ///   BuildArguments itself already used (see ArgumentTokenizer) for a
    ///   "-kernel X", "-initrd Y", and/or "-append Z" pair anywhere in
    ///   it - each one found is extracted into its own new field and
    ///   removed from ExtraArgs, leaving any other flags exactly as they
    ///   were. A QEMU Environment with none of those three flags in its
    ///   own ExtraArgs is unaffected beyond the version bump.</summary>
    public static EnvironmentConfig MigrateV1ToV2(EnvironmentConfig env)
    {
        if (env.SchemaVersion >= 2) return env;

        if (env.EngineId == "RiscvEmu")
        {
            if (string.IsNullOrWhiteSpace(env.Workload.KernelCmdline))
                env.Workload.KernelCmdline = env.Workload.ExtraArgs;
            env.Workload.ExtraArgs = "";
        }
        else if (env.EngineId == "Qemu" && !string.IsNullOrWhiteSpace(env.Workload.ExtraArgs))
        {
            var tokens = ArgumentTokenizer.Split(env.Workload.ExtraArgs);
            var remaining = new List<string>();
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == "-kernel" && i + 1 < tokens.Count && string.IsNullOrWhiteSpace(env.Workload.KernelPath))
                { env.Workload.KernelPath = tokens[++i]; continue; }
                if (tokens[i] == "-initrd" && i + 1 < tokens.Count && string.IsNullOrWhiteSpace(env.Workload.InitrdPath))
                { env.Workload.InitrdPath = tokens[++i]; continue; }
                if (tokens[i] == "-append" && i + 1 < tokens.Count && string.IsNullOrWhiteSpace(env.Workload.KernelCmdline))
                { env.Workload.KernelCmdline = tokens[++i]; continue; }
                remaining.Add(tokens[i]);
            }
            env.Workload.ExtraArgs = ArgumentTokenizer.Join(remaining);
        }

        env.SchemaVersion = 2;
        return env;
    }

    /// <summary>UEFI development (roadmap item 4): Firmware.UefiProfile/
    /// UefiCodePath/UefiVarsTemplatePath and Workload.EfiAppPath are new
    /// fields, not a reshaping of anything that already existed - a v2
    /// file simply never had them, and their own property defaults ("")
    /// are exactly what a v2 Environment should get. Nothing to move or
    /// rewrite, only the version number itself needs to move forward.</summary>
    public static EnvironmentConfig MigrateV2ToV3(EnvironmentConfig env)
    {
        if (env.SchemaVersion >= 3) return env;
        env.SchemaVersion = 3;
        return env;
    }

    /// <summary>UX-2 PR 4 (New Environment type picker):
    /// EnvironmentConfig.EditorKind is new - a v3 file simply never had
    /// it. EditorKind.Developer (the superset editor - nothing it can
    /// show is wrong for an Environment that used to only have the one
    /// generic EnvironmentEditWindow dialog) is the right value for every
    /// pre-v4 Environment, same as EditorKind's own C# property default
    /// already is - this step exists so that choice is a visible,
    /// auditable migration step instead of only ever being implied by the
    /// property declaration, same reasoning as MigrateV2ToV3 above.</summary>
    public static EnvironmentConfig MigrateV3ToV4(EnvironmentConfig env)
    {
        if (env.SchemaVersion >= 4) return env;
        env.EditorKind = EditorKind.Developer;
        env.SchemaVersion = 4;
        return env;
    }

    /// <summary>UX-2 PR 4 follow-up (manual test feedback, 2026-12-19):
    /// Firmware.ManualOverride is new - before it existed, Developer
    /// editor's own "is Firmware manually overridden" check was "are any
    /// of these fields non-empty", which cannot tell a UEFI-application
    /// workload's own automatic UefiProfile="OVMF" apart from someone
    /// having actually opened Override and chosen it by hand - both look
    /// identical in the saved data. For Bare-metal ELF/Linux kernel,
    /// where automatic firmware has always meant "nothing set at all",
    /// that old check was never ambiguous - true is kept, so nothing
    /// about those Environments changes. For UEFI application, every
    /// pre-v5 Environment in this project's own history only ever got
    /// its Firmware fields from that same automatic branch (the
    /// Developer editor - the only place that ever wrote them for this
    /// workload type - did not exist before this PR), so defaulting to
    /// "automatic" (false) here is not a guess, it is what already
    /// happened to be true for all of them; a real manual choice only
    /// becomes possible, and gets recorded accurately, from here on via
    /// DeveloperEditorModel.TryApplyTo.</summary>
    public static EnvironmentConfig MigrateV4ToV5(EnvironmentConfig env)
    {
        if (env.SchemaVersion >= 5) return env;
        var hasFirmwareSet = !string.IsNullOrWhiteSpace(env.Firmware.FirmwarePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiProfile)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiCodePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiVarsTemplatePath);
        env.Firmware.ManualOverride = hasFirmwareSet && env.Workload.Kind != WorkloadKind.UefiApplication;
        env.SchemaVersion = 5;
        return env;
    }
}
