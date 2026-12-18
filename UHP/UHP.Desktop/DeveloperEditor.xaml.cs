using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using UHP.Core.Models;
using UHP.Core.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using UserControl = System.Windows.Controls.UserControl;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using Clipboard = System.Windows.Clipboard;

namespace UHP.Desktop;

/// <summary>
/// The "Kernel / bootloader" and "Bare-metal / embedded" editor
/// (vision/ux-design/Developer.dc.html) - UX-2 PR 4, item 3. Unlike
/// ClassicEditor, the engine (QEMU/riscv-emu) and workload type (Linux
/// kernel / Bare-metal ELF / UEFI app) are both real, changeable
/// choices here (plan decision 3) - UEFI app is forced to QEMU (riscv-emu
/// has no UEFI firmware at all), the other two workload types offer a
/// free engine choice. Switching Engine never clears a field the new
/// engine does not use (plan's own explicit requirement) - every write
/// happens in TryApply, gated on which section is currently visible, so
/// a field just hidden by a different Engine/workload choice keeps
/// whatever value EnvironmentConfig already had. A short warning banner
/// lists any already-set field a just-chosen Engine will not use, so
/// this is not a silent trap either.
///
/// Hosted by MainWindow's own Settings tab (see ClassicEditor's own
/// identical remarks on BuildSettingsTab) for any Environment whose
/// EditorKind is Developer.
/// </summary>
public partial class DeveloperEditor : UserControl
{
    private readonly EnvironmentConfig _env;
    private readonly AppSettings _settings;
    private readonly IVmService _vmService;
    private bool _initialized;

    public DeveloperEditor(EnvironmentConfig env, AppSettings settings, IVmService vmService)
    {
        InitializeComponent();
        _env = env;
        _settings = settings;
        _vmService = vmService;

        // Live preview (user-reported, 2026-12-18): typing into NameBox
        // (or any other text field - Memory, paths, boot order, extra
        // args, ...) never refreshed Command preview at all, since only
        // the handful of ComboBox/RadioButton change handlers below ever
        // called UpdateCommandPreview explicitly. Bubbling catches every
        // TextBox in this control in one place instead of a
        // TextChanged="..." attribute on each of the ~20 of them, and
        // needs no _initialized guard the way MainWindow's own dirty-
        // tracking does - a few extra calls while this constructor is
        // still populating its own controls below are harmless
        // (UpdateCommandPreview only rebuilds display text, no side
        // effects).
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateCommandPreview()), true);

        NameBox.Text = env.Name;
        DescriptionBox.Text = env.Description;

        EngineCombo.SelectedIndex = env.EngineId == "RiscvEmu" ? 1 : 0;
        RefreshArchitectureChoices(env.EngineId);
        SelectComboString(ArchitectureCombo, env.Platform.Architecture);
        MachineTypeBox.Text = env.Platform.MachineType;
        MemoryBox.Text = env.Platform.MemoryMB.ToString();
        CpuBox.Text = env.Platform.CpuCores.ToString();
        SelectComboItem(AcceleratorCombo, env.Platform.Accelerator);

        ElfPathBox.Text = env.Workload.ElfPath;
        EfiPathBox.Text = env.Workload.EfiAppPath;
        KernelPathBox.Text = env.Workload.KernelPath;
        InitrdPathBox.Text = env.Workload.InitrdPath;
        KernelCmdlineBox.Text = env.Workload.KernelCmdline;
        ShutdownCommandBox.Text = string.IsNullOrWhiteSpace(env.Workload.ShutdownCommand) ? "poweroff" : env.Workload.ShutdownCommand;
        DiskPathBox.Text = env.Workload.DiskPath;
        CdromPathBox.Text = env.Workload.CdromPath;
        BootOrderBox.Text = env.Workload.BootOrder;
        ExtraArgsBox.Text = env.Workload.ExtraArgs;

        FirmwarePathBox.Text = env.Firmware.FirmwarePath;
        SelectComboItem(UefiProfileCombo, env.Firmware.UefiProfile);
        UefiCodePathBox.Text = env.Firmware.UefiCodePath;
        UefiVarsPathBox.Text = env.Firmware.UefiVarsTemplatePath;
        // Any already-set firmware field means a previous session (or a
        // loaded, pre-existing Environment) made a deliberate manual
        // choice here - opened by default so TryApply's own
        // Override-panel-visible branch (below) sees and preserves it,
        // rather than this editor's own "automatic" default silently
        // overwriting it the moment Save is clicked.
        var hasManualFirmware = !string.IsNullOrWhiteSpace(env.Firmware.FirmwarePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiProfile)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiCodePath)
            || !string.IsNullOrWhiteSpace(env.Firmware.UefiVarsTemplatePath);
        FirmwareOverridePanel.Visibility = hasManualFirmware ? Visibility.Visible : Visibility.Collapsed;
        FirmwareOverrideToggle.IsChecked = hasManualFirmware;

        SelectComboItem(DisplayCombo, env.Debug.Display);
        GdbPortBox.Text = env.Debug.GdbPort.ToString();
        GdbEnabledCheckBox.IsChecked = env.Debug.GdbEnabled;
        GdbWaitCheckBox.IsChecked = env.Debug.GdbWaitForDebugger;

        var kindRadio = env.Workload.Kind switch
        {
            WorkloadKind.BareMetalElf => BareMetalWorkloadRadio,
            WorkloadKind.UefiApplication => UefiWorkloadRadio,
            _ => KernelWorkloadRadio,
        };
        kindRadio.IsChecked = true;

        UpdateSectionVisibility();
        UpdateCommandPreview();
        _initialized = true;
    }

    private static void SelectComboItem(ComboBox combo, string value)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (!string.Equals(item.Content as string, value, System.StringComparison.OrdinalIgnoreCase)) continue;
            combo.SelectedItem = item;
            return;
        }
        combo.SelectedIndex = 0;
    }

    private static void SelectComboString(ComboBox combo, string value)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (!string.Equals(combo.Items[i] as string, value, System.StringComparison.OrdinalIgnoreCase)) continue;
            combo.SelectedIndex = i;
            return;
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void RefreshArchitectureChoices(string engineId)
    {
        var current = ArchitectureCombo.SelectedItem as string;
        ArchitectureCombo.Items.Clear();
        foreach (var arch in _vmService.ListArchitectures(engineId, _settings)) ArchitectureCombo.Items.Add(arch);
        ArchitectureCombo.IsEnabled = ArchitectureCombo.Items.Count > 1;
        if (current != null) SelectComboString(ArchitectureCombo, current);
        else if (ArchitectureCombo.Items.Count > 0) ArchitectureCombo.SelectedIndex = 0;
    }

    private string SelectedEngineId() => (EngineCombo.SelectedItem as ComboBoxItem)?.Content as string == "riscv-emu" ? "RiscvEmu" : "Qemu";

    private WorkloadKind SelectedWorkloadKind() =>
        BareMetalWorkloadRadio.IsChecked == true ? WorkloadKind.BareMetalElf :
        UefiWorkloadRadio.IsChecked == true ? WorkloadKind.UefiApplication :
        WorkloadKind.LinuxKernel;

    private void EngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) { RefreshArchitectureChoices(SelectedEngineId()); return; }

        var engineId = SelectedEngineId();
        RefreshArchitectureChoices(engineId);

        if (engineId == "RiscvEmu")
        {
            var lost = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(MachineTypeBox.Text)) lost.Add("Machine type");
            if ((AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string == "whpx") lost.Add("Accelerator (whpx)");
            if (!string.IsNullOrWhiteSpace(FirmwarePathBox.Text) || !string.IsNullOrWhiteSpace(((ComboBoxItem?)UefiProfileCombo.SelectedItem)?.Content as string))
                lost.Add("Firmware");
            if (!string.IsNullOrWhiteSpace(CdromPathBox.Text)) lost.Add("CD-ROM / ISO");
            if (!string.IsNullOrWhiteSpace(ExtraArgsBox.Text)) lost.Add("Extra arguments");
            ShowEngineWarning(lost);
        }
        else
        {
            EngineWarningBanner.Visibility = Visibility.Collapsed;
        }

        UpdateSectionVisibility();
        UpdateCommandPreview();
    }

    private void ShowEngineWarning(System.Collections.Generic.List<string> lostFields)
    {
        if (lostFields.Count == 0) { EngineWarningBanner.Visibility = Visibility.Collapsed; return; }
        EngineWarningText.Text = $"Not used by riscv-emu: {string.Join(", ", lostFields)} - kept in this Environment's config in case you switch back.";
        EngineWarningBanner.Visibility = Visibility.Visible;
    }

    private void WorkloadTypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (UefiWorkloadRadio.IsChecked == true)
        {
            EngineCombo.SelectedIndex = 0;
            EngineCombo.IsEnabled = false;
        }
        else
        {
            EngineCombo.IsEnabled = true;
        }
        if (!_initialized) return;
        UpdateSectionVisibility();
        UpdateCommandPreview();
    }

    private void UpdateSectionVisibility()
    {
        var isQemu = SelectedEngineId() == "Qemu";
        var kind = SelectedWorkloadKind();
        var isLinux = kind == WorkloadKind.LinuxKernel;

        MachineTypePanel.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        CpuPanel.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        AcceleratorCombo.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        AcceleratorFixedBox.Visibility = isQemu ? Visibility.Collapsed : Visibility.Visible;

        ElfPanel.Visibility = kind == WorkloadKind.BareMetalElf ? Visibility.Visible : Visibility.Collapsed;
        EfiPanel.Visibility = kind == WorkloadKind.UefiApplication ? Visibility.Visible : Visibility.Collapsed;
        KernelPanel.Visibility = isLinux ? Visibility.Visible : Visibility.Collapsed;
        InitrdPanel.Visibility = isLinux ? Visibility.Visible : Visibility.Collapsed;
        KernelCmdlinePanel.Visibility = isLinux ? Visibility.Visible : Visibility.Collapsed;
        ShutdownCommandPanel.Visibility = isLinux && !isQemu ? Visibility.Visible : Visibility.Collapsed;

        CdromPanel.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        BootOrderPanel.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;

        FirmwareSection.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        ExtraArgsPanel.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;

        DisplayCombo.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        DisplayFixedBox.Visibility = isQemu ? Visibility.Collapsed : Visibility.Visible;

        FirmwareAutoText.Text = kind switch
        {
            WorkloadKind.BareMetalElf => "None - the ELF runs straight from reset (UHP adds -bios none).",
            WorkloadKind.UefiApplication => "OVMF (UEFI) - code/vars auto-located next to QEMU; each Environment keeps its own NVRAM.",
            _ => "Default BIOS (SeaBIOS) unless overridden below.",
        };

        var uefiSelected = !string.IsNullOrWhiteSpace((UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string);
        FirmwarePathPanel.Visibility = uefiSelected ? Visibility.Collapsed : Visibility.Visible;
        UefiCodePanel.Visibility = uefiSelected ? Visibility.Visible : Visibility.Collapsed;
        UefiVarsPanel.Visibility = uefiSelected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FirmwareOverrideToggle_Click(object sender, RoutedEventArgs e)
    {
        FirmwareOverridePanel.Visibility = FirmwareOverrideToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateCommandPreview();
    }

    private void UefiProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        UpdateSectionVisibility();
        // Same auto-locate-or-leave-empty behavior as Classic/
        // ApplyUefiTemplateDefaults - only offered when the code/vars
        // fields are still empty, never overwriting a path the user
        // already typed or browsed to here.
        var profile = (UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "";
        if (!string.IsNullOrWhiteSpace(profile) && string.IsNullOrWhiteSpace(UefiCodePathBox.Text) && string.IsNullOrWhiteSpace(UefiVarsPathBox.Text)
            && OvmfLocator.FindDefault(_settings.QemuDir, profile) is { } found)
        {
            UefiCodePathBox.Text = found.CodePath;
            UefiVarsPathBox.Text = found.VarsPath;
        }
        UpdateCommandPreview();
    }

    private static void BrowseInto(TextBox box, string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, FileName = box.Text };
        if (dialog.ShowDialog() == true) box.Text = dialog.FileName;
    }

    private void ElfBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(ElfPathBox, "ELF files (*.elf)|*.elf|All files (*.*)|*.*");
    private void EfiBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(EfiPathBox, "EFI applications (*.efi)|*.efi|All files (*.*)|*.*");
    private void KernelBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(KernelPathBox, "Kernel image (*.bin;*.elf;vmlinuz*;*.img;Image)|*.bin;*.elf;vmlinuz*;*.img;Image|All files (*.*)|*.*");
    private void InitrdBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(InitrdPathBox, "Initramfs (*.cpio.gz;*.cpio;*.img;*.gz)|*.cpio.gz;*.cpio;*.img;*.gz|All files (*.*)|*.*");
    private void DiskBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(DiskPathBox, "Disk images (*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx)|*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx|All files (*.*)|*.*");
    private void CdromBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(CdromPathBox, "ISO images (*.iso)|*.iso|All files (*.*)|*.*");
    private void FirmwarePathBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(FirmwarePathBox, "Firmware/BIOS images (*.fd;*.bin;*.rom;*.elf)|*.fd;*.bin;*.rom;*.elf|All files (*.*)|*.*");
    private void UefiCodeBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(UefiCodePathBox, "OVMF code (*.fd)|*.fd|All files (*.*)|*.*");
    private void UefiVarsBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(UefiVarsPathBox, "OVMF vars (*.fd)|*.fd|All files (*.*)|*.*");

    /// <summary>Read-only, best-effort reconstruction of the real
    /// argument list - NOT a call into VmProcessManager.BuildArguments,
    /// which needs a running process's own already-allocated ports and
    /// (for UEFI) files it actively creates/copies as a side effect
    /// (PrepareUefiState) - neither of which a live-as-you-type preview
    /// may trigger. Ports/paths only known once a process actually
    /// starts are shown as "&lt;auto&gt;", matching the mockup's own
    /// convention. Deliberately simple rather than exhaustive - unifying
    /// this with the real argument builder (the plan's own suggested
    /// fallback when no side-effect-free version of it exists) is left
    /// as a follow-up, noted in vision/NEXT.md, not attempted here.</summary>
    private void UpdateCommandPreview()
    {
        var isQemu = SelectedEngineId() == "Qemu";
        var kind = SelectedWorkloadKind();
        var lines = new System.Collections.Generic.List<string>();

        if (isQemu)
        {
            var arch = ArchitectureCombo.SelectedItem as string ?? "x86_64";
            lines.Add($"qemu-system-{arch}.exe");
            lines.Add($"  -name {NameBox.Text}");
            var machine = MachineTypeBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(machine)) lines.Add($"  -M {machine}");
            var accel = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "tcg";
            lines.Add($"  -m {MemoryBox.Text.Trim()} -smp {CpuBox.Text.Trim()} -accel {accel}");
            var uefiSelected = !string.IsNullOrWhiteSpace((UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string);
            if (kind == WorkloadKind.BareMetalElf)
                lines.Add("  -bios none");
            else if (uefiSelected)
                lines.Add($"  -drive if=pflash,readonly=on,file={UefiCodePathBox.Text}\n  -drive if=pflash,file=<this Environment's own NVRAM>");
            else if (!string.IsNullOrWhiteSpace(FirmwarePathBox.Text))
                lines.Add($"  -bios {FirmwarePathBox.Text}");

            if (kind == WorkloadKind.BareMetalElf && !string.IsNullOrWhiteSpace(ElfPathBox.Text))
                lines.Add($"  -kernel {ElfPathBox.Text}");
            if (kind == WorkloadKind.LinuxKernel)
            {
                if (!string.IsNullOrWhiteSpace(KernelPathBox.Text)) lines.Add($"  -kernel {KernelPathBox.Text}");
                if (!string.IsNullOrWhiteSpace(InitrdPathBox.Text)) lines.Add($"  -initrd {InitrdPathBox.Text}");
                if (!string.IsNullOrWhiteSpace(KernelCmdlineBox.Text)) lines.Add($"  -append \"{KernelCmdlineBox.Text}\"");
            }
            if (!string.IsNullOrWhiteSpace(DiskPathBox.Text)) lines.Add($"  -drive file={DiskPathBox.Text}");
            if (!string.IsNullOrWhiteSpace(CdromPathBox.Text)) lines.Add($"  -cdrom {CdromPathBox.Text}");
            if (!string.IsNullOrWhiteSpace(BootOrderBox.Text)) lines.Add($"  -boot order={BootOrderBox.Text}");
            var display = (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "gtk";
            lines.Add(display == "console" ? "  -display none" : $"  -display {display}");
            if (GdbEnabledCheckBox.IsChecked == true) lines.Add("  -gdb tcp:127.0.0.1:<auto>");
            if (GdbWaitCheckBox.IsChecked == true) lines.Add("  -S                      # managed by UHP");
            lines.Add("  -qmp tcp:127.0.0.1:<auto>  # managed by UHP");
            if (!string.IsNullOrWhiteSpace(ExtraArgsBox.Text)) lines.Add($"  {ExtraArgsBox.Text.Trim()}");
        }
        else
        {
            lines.Add("riscv-emu.exe");
            if (kind == WorkloadKind.BareMetalElf && !string.IsNullOrWhiteSpace(ElfPathBox.Text)) lines.Add($"  --elf {ElfPathBox.Text}");
            if (kind == WorkloadKind.LinuxKernel)
            {
                if (!string.IsNullOrWhiteSpace(KernelPathBox.Text)) lines.Add($"  --kernel {KernelPathBox.Text}");
                if (!string.IsNullOrWhiteSpace(InitrdPathBox.Text)) lines.Add($"  --initrd {InitrdPathBox.Text}");
                lines.Add($"  --append \"console=ttyS0 earlycon=sbi {KernelCmdlineBox.Text.Trim()}\"".TrimEnd());
            }
            lines.Add($"  --mem {MemoryBox.Text.Trim()}M");
            if (!string.IsNullOrWhiteSpace(DiskPathBox.Text)) lines.Add($"  --disk {DiskPathBox.Text}");
            if (GdbEnabledCheckBox.IsChecked == true) lines.Add("  --gdb tcp:127.0.0.1:<auto>");
            if (GdbWaitCheckBox.IsChecked == true) lines.Add("  --gdb-wait              # managed by UHP");
        }

        CommandPreviewText.Text = string.Join("\n", lines);
    }

    private void CopyPreviewButton_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(CommandPreviewText.Text);

    public bool TryApply()
    {
        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) { ShowFieldError(NameErrorText, "Name is required."); return false; }
        if (_vmService.IsNameTaken(name, _env.Id)) { ShowFieldError(NameErrorText, $"An Environment named \"{name}\" already exists - choose a different name."); return false; }
        HideFieldError(NameErrorText);

        var isQemu = SelectedEngineId() == "Qemu";
        var kind = SelectedWorkloadKind();

        if (!int.TryParse(MemoryBox.Text.Trim(), out var memory) || memory < (isQemu ? 16 : 1))
        {
            ShowFieldError(MemoryErrorText, isQemu ? "Memory must be a number of MB, at least 16." : "Memory must be a positive number of MB.");
            return false;
        }
        HideFieldError(MemoryErrorText);

        var cpu = _env.Platform.CpuCores;
        if (isQemu)
        {
            if (!int.TryParse(CpuBox.Text.Trim(), out cpu) || cpu < 1) { ShowFieldError(CpuErrorText, "CPU cores must be a positive whole number."); return false; }
            HideFieldError(CpuErrorText);
        }

        if (kind == WorkloadKind.BareMetalElf && string.IsNullOrWhiteSpace(ElfPathBox.Text))
        {
            ShowFieldError(ElfErrorText, "Bare-metal ELF is required for this workload type.");
            return false;
        }
        HideFieldError(ElfErrorText);

        if (kind == WorkloadKind.LinuxKernel && !isQemu && string.IsNullOrWhiteSpace(KernelPathBox.Text))
        {
            ShowFieldError(KernelErrorText, "Kernel Image is required for riscv-emu.");
            return false;
        }
        HideFieldError(KernelErrorText);

        if (kind == WorkloadKind.LinuxKernel && !isQemu && string.IsNullOrWhiteSpace(ShutdownCommandBox.Text))
        {
            ShowFieldError(ShutdownCommandErrorText, "Shutdown command is required.");
            return false;
        }
        HideFieldError(ShutdownCommandErrorText);

        var diskPath = DiskPathBox.Text.Trim();
        if (!isQemu && !string.IsNullOrWhiteSpace(diskPath))
        {
            var riscvDiskField = _vmService.GetConfigSchema("RiscvEmu").First(f => f.Key == "Workload.DiskPath");
            var diskError = riscvDiskField.Validate?.Invoke(diskPath);
            if (diskError != null) { ShowFieldError(DiskErrorText, diskError); return false; }
        }
        HideFieldError(DiskErrorText);

        string? uefiCodeError = null, uefiVarsError = null;
        if (isQemu && FirmwareOverridePanel.Visibility == Visibility.Visible)
        {
            var profile = (UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "";
            if (!string.IsNullOrWhiteSpace(profile))
            {
                if (string.IsNullOrWhiteSpace(UefiCodePathBox.Text)) uefiCodeError = "UEFI code is required when a UEFI profile is set.";
                if (string.IsNullOrWhiteSpace(UefiVarsPathBox.Text)) uefiVarsError = "UEFI vars template is required when a UEFI profile is set.";
            }
        }
        if (uefiCodeError != null) { ShowFieldError(UefiCodeErrorText, uefiCodeError); return false; }
        HideFieldError(UefiCodeErrorText);
        if (uefiVarsError != null) { ShowFieldError(UefiVarsErrorText, uefiVarsError); return false; }
        HideFieldError(UefiVarsErrorText);

        _env.Name = name;
        _env.Description = DescriptionBox.Text.Trim();
        _env.EngineId = isQemu ? "Qemu" : "RiscvEmu";
        _env.Workload.Kind = kind;
        _env.Platform.Architecture = ArchitectureCombo.SelectedItem as string ?? _env.Platform.Architecture;
        _env.Platform.MemoryMB = memory;
        if (isQemu)
        {
            _env.Platform.CpuCores = cpu;
            _env.Platform.MachineType = MachineTypeBox.Text.Trim();
            _env.Platform.Accelerator = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Platform.Accelerator;
            _env.Workload.CdromPath = CdromPathBox.Text.Trim();
            _env.Workload.BootOrder = BootOrderBox.Text.Trim();
            _env.Workload.ExtraArgs = ExtraArgsBox.Text.Trim();
        }

        _env.Workload.ElfPath = kind == WorkloadKind.BareMetalElf ? ElfPathBox.Text.Trim() : _env.Workload.ElfPath;
        if (kind == WorkloadKind.UefiApplication && isQemu) _env.Workload.EfiAppPath = EfiPathBox.Text.Trim();
        if (kind == WorkloadKind.LinuxKernel)
        {
            _env.Workload.KernelPath = KernelPathBox.Text.Trim();
            _env.Workload.InitrdPath = InitrdPathBox.Text.Trim();
            _env.Workload.KernelCmdline = KernelCmdlineBox.Text.Trim();
            if (!isQemu) _env.Workload.ShutdownCommand = ShutdownCommandBox.Text.Trim();
        }
        _env.Workload.DiskPath = diskPath;

        if (isQemu)
        {
            if (FirmwareOverridePanel.Visibility == Visibility.Visible)
            {
                _env.Firmware.FirmwarePath = FirmwarePathBox.Text.Trim();
                _env.Firmware.UefiProfile = (UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "";
                _env.Firmware.UefiCodePath = UefiCodePathBox.Text.Trim();
                _env.Firmware.UefiVarsTemplatePath = UefiVarsPathBox.Text.Trim();
                if (!string.IsNullOrWhiteSpace(_env.Firmware.UefiProfile))
                {
                    _env.Platform.Architecture = "x86_64";
                    if (string.IsNullOrWhiteSpace(_env.Platform.MachineType)) _env.Platform.MachineType = "q35";
                }
            }
            else if (kind == WorkloadKind.UefiApplication)
            {
                // Automatic (the "Automatic" badge's own promise) - same
                // OVMF-requires-x86_64/q35 rule and auto-locate-or-leave-
                // empty behavior as ApplyUefiTemplateDefaults/ClassicEditor.
                _env.Firmware.UefiProfile = "OVMF";
                _env.Platform.Architecture = "x86_64";
                if (string.IsNullOrWhiteSpace(_env.Platform.MachineType)) _env.Platform.MachineType = "q35";
                if (OvmfLocator.FindDefault(_settings.QemuDir, "OVMF") is { } found)
                {
                    _env.Firmware.UefiCodePath = found.CodePath;
                    _env.Firmware.UefiVarsTemplatePath = found.VarsPath;
                }
            }
            // Else (Bare-metal ELF or Linux kernel, Override never
            // opened): Firmware fields are left exactly as they already
            // were - never force-cleared, per this file's own class
            // remarks.
        }

        _env.Debug.Display = isQemu ? (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Debug.Display : "console";
        _env.Debug.GdbEnabled = GdbEnabledCheckBox.IsChecked == true;
        _env.Debug.GdbWaitForDebugger = GdbWaitCheckBox.IsChecked == true;
        if (int.TryParse(GdbPortBox.Text.Trim(), out var gdbPort)) _env.Debug.GdbPort = gdbPort;

        // A field just typed into already refreshed this live (see the
        // constructor's own TextChanged bubbling remarks), but a value
        // this method itself just derived rather than read verbatim - the
        // "automatic" OVMF code/vars paths just above, MachineType forced
        // to "q35" - would otherwise only show up the next time some
        // field actually changes, not immediately on Save.
        UpdateCommandPreview();
        return true;
    }

    private static void ShowFieldError(TextBlock block, string message)
    {
        block.Text = message;
        block.Visibility = Visibility.Visible;
    }

    private static void HideFieldError(TextBlock block) => block.Visibility = Visibility.Collapsed;
}
