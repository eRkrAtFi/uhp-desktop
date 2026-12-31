using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using UHP.Core.Editors;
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
    private string _workloadGuideFile = "kernel-bootloader-workloads.md";

    // Remembers each engine's own last-used Architecture across a
    // live EngineCombo switch - DeveloperEditorModel.ArchitectureForEngine
    // reads these (see its own remarks for the exact bug this fixes):
    // without them, switching QEMU -> riscv-emu -> QEMU left Architecture
    // on "riscv64" forever, since QEMU also ships qemu-system-riscv64.exe
    // and "whatever the combo already shows" looked like a perfectly
    // valid QEMU choice too. _lastQemuArchitecture is null until Qemu has
    // actually been visited for real in this editing session (either the
    // Environment loaded as Qemu, or the user switched to it at least
    // once) - see ArchitectureForEngine's own remarks for why that
    // distinction matters (manual test feedback, 2026-12-29: a
    // riscv-emu-only draft, like the "Bare-metal / embedded" wizard card
    // produces, switching to Qemu for the very first time used to always
    // fall back to the x86_64 placeholder below, never the riscv64 it
    // was already running).
    private string? _lastQemuArchitecture;
    private string _lastRiscvArchitecture = "riscv64";
    private string _priorEngineId = "Qemu";

    // Same manual-test report: Debug.Display defaulted to CreateDraft's
    // own "gtk" (a separate window) the first time Engine switched from
    // riscv-emu to Qemu, unlike every other real Qemu Environment's own
    // in-app serial console. _displayUserChanged, set only by a real
    // selection in DisplayCombo (never by this editor's own programmatic
    // writes - see _settingDisplayProgrammatically), is what lets the
    // auto-default below respect a choice the user already made instead
    // of overwriting it on every engine switch.
    private bool _displayUserChanged;
    private bool _settingDisplayProgrammatically;

    /// <summary>v1.0 roadmap item 3 (#67) - one entry per row currently
    /// in PortForwardRowsPanel, in display order. Read back by
    /// BuildModelFromControls; TextChanged/SelectionChanged on the
    /// controls inside each row already bubble up to this UserControl's
    /// own handlers (see the constructor's AddHandler calls below - they
    /// attach to the routed event itself, not to any specific control,
    /// so a row added after the constructor runs is covered too) -
    /// nothing row-specific needs wiring for the live Command preview to
    /// keep working.</summary>
    private sealed class PortForwardRowControls
    {
        public required FrameworkElement Row;
        public required ComboBox Protocol;
        public required TextBox HostAddress;
        public required TextBox HostPort;
        public required TextBox GuestPort;
    }

    private readonly List<PortForwardRowControls> _portForwardRows = new();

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

        // Same gap, a different control type: ArchitectureCombo,
        // AcceleratorCombo and DisplayCombo have no explicit
        // SelectionChanged handler of their own at all (manual test
        // feedback, phase 1 PR 2 - switching Display to "vnc" left the
        // preview showing "-display gtk" forever). EngineCombo and
        // UefiProfileCombo already call UpdateCommandPreview from their
        // own explicit handlers - this just adds a second, harmless call
        // for those two (no side effects, same reasoning as above).
        AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => UpdateCommandPreview()), true);

        // Load mapping lives in DeveloperEditorModel (UHP.Core.Editors,
        // no WPF dependency - see ClassicEditor's own identical remarks)
        // - this constructor only ever reads from the model below, never
        // from env directly, so the two can never drift apart.
        var model = DeveloperEditorModel.FromConfig(env);

        NameBox.Text = model.Name;
        DescriptionBox.Text = model.Description;

        EngineCombo.SelectedIndex = model.EngineId == "RiscvEmu" ? 1 : 0;
        _priorEngineId = model.EngineId;
        if (model.EngineId == "RiscvEmu") _lastRiscvArchitecture = model.Architecture;
        else _lastQemuArchitecture = model.Architecture;
        RefreshArchitectureChoices(model.EngineId, model.Architecture);
        MachineTypeBox.Text = model.MachineType;
        MemoryBox.Text = model.MemoryMB.ToString();
        CpuBox.Text = model.CpuCores.ToString();
        SelectComboItem(AcceleratorCombo, model.Accelerator);

        ElfPathBox.Text = model.ElfPath;
        EfiPathBox.Text = model.EfiAppPath;
        KernelPathBox.Text = model.KernelPath;
        InitrdPathBox.Text = model.InitrdPath;
        KernelCmdlineBox.Text = model.KernelCmdline;
        ShutdownCommandBox.Text = model.ShutdownCommand;
        DiskPathBox.Text = model.DiskPath;
        CdromPathBox.Text = model.CdromPath;
        BootOrderBox.Text = model.BootOrder;
        ExtraArgsBox.Text = model.ExtraArgs;

        FirmwarePathBox.Text = model.FirmwarePath;
        SelectComboItem(UefiProfileCombo, model.UefiProfile);
        UefiCodePathBox.Text = model.UefiCodePath;
        UefiVarsPathBox.Text = model.UefiVarsTemplatePath;
        // FirmwareOverrideEnabled (model.FromConfig's own direct read of
        // Firmware.ManualOverride, not an inferred heuristic - see that
        // field's own remarks): opened by default so TryApply's own
        // Override-enabled branch (below) sees and preserves it, rather
        // than this editor's own "automatic" default silently
        // overwriting it the moment Save is clicked.
        FirmwareOverridePanel.Visibility = model.FirmwareOverrideEnabled ? Visibility.Visible : Visibility.Collapsed;
        FirmwareOverrideToggle.IsChecked = model.FirmwareOverrideEnabled;

        SelectComboItem(DisplayCombo, model.Display);
        ConvertLfCheckBox.IsChecked = model.ConvertLfToCrlf;
        GdbPortBox.Text = model.GdbPort.ToString();
        GdbEnabledCheckBox.IsChecked = model.GdbEnabled;
        GdbWaitCheckBox.IsChecked = model.GdbWaitForDebugger;

        foreach (var rule in model.PortForwards) AddPortForwardRow(rule);

        var kindRadio = model.WorkloadKind switch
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

    /// <summary><paramref name="preferredArchitecture"/> - when given -
    /// is what gets selected once the list is repopulated, instead of
    /// whatever the combo already happened to show (the live bug this
    /// replaced: QEMU also lists "riscv64" as one of its own
    /// architectures, so "whatever is currently selected" could survive
    /// an engine switch completely unchanged even though it came from a
    /// different engine - see ArchitectureForEngine's own remarks).
    /// Omitted only by the one caller that intentionally wants the old
    /// "keep whatever's already there, falling back to index 0"
    /// behavior (none currently do; kept for callers outside an engine
    /// switch, where there is nothing more specific to prefer).</summary>
    private void RefreshArchitectureChoices(string engineId, string? preferredArchitecture = null)
    {
        var current = preferredArchitecture ?? ArchitectureCombo.SelectedItem as string;
        ArchitectureCombo.Items.Clear();
        foreach (var arch in _vmService.ListArchitectures(engineId, _settings)) ArchitectureCombo.Items.Add(arch);
        ArchitectureCombo.IsEnabled = ArchitectureCombo.Items.Count > 1;
        if (current != null) SelectComboString(ArchitectureCombo, current);
        else if (ArchitectureCombo.Items.Count > 0) ArchitectureCombo.SelectedIndex = 0;
    }

    /// <summary>Builds one row (Protocol, Host address, Host port, Guest
    /// port, Remove) and appends it to PortForwardRowsPanel - called
    /// once per existing rule in the constructor, and once per click on
    /// "+ Add rule". <paramref name="rule"/> is null for a brand-new,
    /// empty row.</summary>
    private void AddPortForwardRow(PortForward? rule)
    {
        var protocolCombo = new ComboBox { Width = 64, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        protocolCombo.Items.Add("tcp");
        protocolCombo.Items.Add("udp");
        protocolCombo.SelectedItem = string.Equals(rule?.Protocol, "udp", System.StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";

        var hostAddressBox = new TextBox { Width = 110, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Text = string.IsNullOrWhiteSpace(rule?.HostAddress) ? "127.0.0.1" : rule!.HostAddress };
        var hostPortBox = new TextBox { Width = 64, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Text = rule != null ? rule.HostPort.ToString() : "" };
        var arrowText = new TextBlock { Text = "\u2192", Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)FindResource("TextDim") };
        var guestPortBox = new TextBox { Width = 64, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Text = rule != null ? rule.GuestPort.ToString() : "" };
        var removeButton = new System.Windows.Controls.Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };

        // Manual test feedback, 2026-12-31: it was not clear why a port
        // had to be entered twice - for a brand-new row only (loading an
        // existing saved rule leaves both fields exactly as saved), Port
        // in VM mirrors whatever is typed into Port on this PC until the
        // user actually edits Port in VM themselves, at which point it
        // stops following (the two numbers are genuinely often
        // different - this is just a starting point, not a constraint).
        var guestPortEditedByUser = rule != null;
        var settingGuestPortProgrammatically = false;
        hostPortBox.TextChanged += (_, _) =>
        {
            if (guestPortEditedByUser) return;
            settingGuestPortProgrammatically = true;
            guestPortBox.Text = hostPortBox.Text;
            settingGuestPortProgrammatically = false;
        };
        guestPortBox.TextChanged += (_, _) =>
        {
            if (!settingGuestPortProgrammatically) guestPortEditedByUser = true;
        };

        // Manual test feedback, 2026-12-31: these widths must match the
        // header Grid in DeveloperEditor.xaml exactly (70/116/70/20/70,
        // i.e. each control's own Width plus its 6px right Margin) -
        // Auto-sizing both to content used to work out to the same
        // numbers by coincidence, but drifted the moment either one
        // changed independently. Explicit, shared widths make that
        // impossible instead of relying on both sides staying in sync
        // by hand.
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var width in new[] { new GridLength(70), new GridLength(116), new GridLength(70), new GridLength(20), new GridLength(70), GridLength.Auto })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var cells = new FrameworkElement[] { protocolCombo, hostAddressBox, hostPortBox, arrowText, guestPortBox, removeButton };
        for (var i = 0; i < cells.Length; i++) { Grid.SetColumn(cells[i], i); row.Children.Add(cells[i]); }

        var controls = new PortForwardRowControls { Row = row, Protocol = protocolCombo, HostAddress = hostAddressBox, HostPort = hostPortBox, GuestPort = guestPortBox };
        removeButton.Click += (_, _) =>
        {
            PortForwardRowsPanel.Children.Remove(row);
            _portForwardRows.Remove(controls);
            UpdateCommandPreview();
        };

        _portForwardRows.Add(controls);
        PortForwardRowsPanel.Children.Add(row);
    }

    private void AddPortForwardRowButton_Click(object sender, RoutedEventArgs e)
    {
        AddPortForwardRow(null);
        UpdateCommandPreview();
    }

    private string SelectedEngineId() => (EngineCombo.SelectedItem as ComboBoxItem)?.Content as string == "riscv-emu" ? "RiscvEmu" : "Qemu";

    private WorkloadKind SelectedWorkloadKind() =>
        BareMetalWorkloadRadio.IsChecked == true ? WorkloadKind.BareMetalElf :
        UefiWorkloadRadio.IsChecked == true ? WorkloadKind.UefiApplication :
        WorkloadKind.LinuxKernel;

    /// <summary>Snapshots every control's current (not necessarily
    /// validated/parsed) value into a DeveloperEditorModel - used both
    /// by the engine-switch warning banner (UnusedFieldsFor) and by
    /// TryApply (TryApplyTo), so both read the exact same field set the
    /// save mapping itself is defined against, with no second copy of
    /// "which field belongs to which engine" to keep in sync.</summary>
    private DeveloperEditorModel BuildModelFromControls() => new()
    {
        Name = NameBox.Text,
        Description = DescriptionBox.Text,
        EngineId = SelectedEngineId(),
        Architecture = ArchitectureCombo.SelectedItem as string ?? _env.Platform.Architecture,
        MachineType = MachineTypeBox.Text,
        Accelerator = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Platform.Accelerator,
        WorkloadKind = SelectedWorkloadKind(),
        ElfPath = ElfPathBox.Text,
        EfiAppPath = EfiPathBox.Text,
        KernelPath = KernelPathBox.Text,
        InitrdPath = InitrdPathBox.Text,
        KernelCmdline = KernelCmdlineBox.Text,
        ShutdownCommand = ShutdownCommandBox.Text,
        DiskPath = DiskPathBox.Text,
        CdromPath = CdromPathBox.Text,
        BootOrder = BootOrderBox.Text,
        ExtraArgs = ExtraArgsBox.Text,
        FirmwareOverrideEnabled = FirmwareOverridePanel.Visibility == Visibility.Visible,
        FirmwarePath = FirmwarePathBox.Text,
        UefiProfile = (UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "",
        UefiCodePath = UefiCodePathBox.Text,
        UefiVarsTemplatePath = UefiVarsPathBox.Text,
        Display = (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Debug.Display,
        ConvertLfToCrlf = ConvertLfCheckBox.IsChecked == true,
        GdbEnabled = GdbEnabledCheckBox.IsChecked == true,
        GdbWaitForDebugger = GdbWaitCheckBox.IsChecked == true,
        GdbPort = int.TryParse(GdbPortBox.Text.Trim(), out var gdbPort) ? gdbPort : _env.Debug.GdbPort,
        PortForwards = _portForwardRows.Select(r => new PortForward
        {
            Protocol = r.Protocol.SelectedItem as string ?? "tcp",
            HostAddress = r.HostAddress.Text.Trim(),
            HostPort = int.TryParse(r.HostPort.Text.Trim(), out var hostPort) ? hostPort : -1,
            GuestPort = int.TryParse(r.GuestPort.Text.Trim(), out var guestPort) ? guestPort : -1,
        }).ToList(),
    };

    private void EngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) { RefreshArchitectureChoices(SelectedEngineId()); return; }

        // Remember the architecture this control is leaving behind -
        // restored if the user switches back (see RefreshArchitectureChoices'
        // and DeveloperEditorModel.ArchitectureForEngine's own remarks
        // for the live bug this fixes).
        var leavingArchitecture = ArchitectureCombo.SelectedItem as string;
        var wasRiscvEmu = _priorEngineId == "RiscvEmu";
        if (leavingArchitecture != null)
        {
            if (wasRiscvEmu) _lastRiscvArchitecture = leavingArchitecture;
            else _lastQemuArchitecture = leavingArchitecture;
        }

        var engineId = SelectedEngineId();
        var kind = SelectedWorkloadKind();
        // UEFI's own Architecture requirement (always x86_64, enforced by
        // VmProcessManager.ValidateUefiCompatibility regardless) must
        // never be second-guessed by the riscv-emu-carryover case below -
        // this switch is also how WorkloadTypeRadio_Checked forces Engine
        // to Qemu when the user picks the UEFI workload radio, not just a
        // real EngineCombo click.
        var resolvedArchitecture = engineId == "Qemu" && kind != WorkloadKind.UefiApplication
            ? DeveloperEditorModel.ArchitectureForEngine(engineId, _lastQemuArchitecture, _lastRiscvArchitecture, leavingArchitecture, _vmService.ListArchitectures("Qemu", _settings))
            : DeveloperEditorModel.ArchitectureForEngine(engineId, _lastQemuArchitecture, _lastRiscvArchitecture);
        RefreshArchitectureChoices(engineId, resolvedArchitecture);

        // Manual test feedback, 2026-12-29: switching a riscv-emu-only
        // draft (e.g. the "Bare-metal / embedded" wizard card) to Qemu for
        // Kernel/Bare-metal left Debug.Display on "gtk" (a separate
        // window, never -chardev/-serial) and Machine type blank - no
        // real combination qemu-system-riscv64 can boot from, unlike
        // every hand-built riscv64 QEMU Environment, which always needs
        // "-M virt" explicitly (same reason armNoMachine/armWithMachine's
        // own SelfTest fixtures exist for aarch64 - QEMU has no default
        // machine for either). UEFI is excluded for the same reason as
        // above: it always forces x86_64/q35 on its own, never riscv64.
        if (engineId == "Qemu" && wasRiscvEmu && kind != WorkloadKind.UefiApplication)
        {
            if (!_displayUserChanged)
            {
                _settingDisplayProgrammatically = true;
                SelectComboItem(DisplayCombo, "console");
                _settingDisplayProgrammatically = false;
            }
            if (resolvedArchitecture == "riscv64" && string.IsNullOrWhiteSpace(MachineTypeBox.Text))
                MachineTypeBox.Text = "virt";
        }

        ShowEngineWarning(BuildModelFromControls().UnusedFieldsFor(engineId));
        _priorEngineId = engineId;

        UpdateSectionVisibility();
        UpdateCommandPreview();
    }

    private void DisplayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && !_settingDisplayProgrammatically) _displayUserChanged = true;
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
            // IsEnabled=false alone blocked clicks correctly but, per
            // manual test feedback (2026-12-19), still looked exactly
            // like an active combo - App.xaml's own ComboBox style
            // replaces the whole ControlTemplate and never had a
            // Disabled visual trigger at all (every other disabled
            // control in this app dims via the same Opacity="0.4"
            // trigger - see its own remarks for why that one needed
            // adding explicitly). The tooltip explains why, rather than
            // leaving a disabled control with no reason given.
            EngineCombo.ToolTip = "UEFI apps run only on QEMU - riscv-emu has no UEFI firmware.";
        }
        else
        {
            EngineCombo.IsEnabled = true;
            EngineCombo.ToolTip = null;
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
        PortForwardSection.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;

        DisplayCombo.Visibility = isQemu ? Visibility.Visible : Visibility.Collapsed;
        DisplayFixedBox.Visibility = isQemu ? Visibility.Collapsed : Visibility.Visible;

        FirmwareAutoText.Text = kind switch
        {
            WorkloadKind.BareMetalElf => "None - the ELF runs straight from reset (UHP adds -bios none).",
            WorkloadKind.UefiApplication => "OVMF (UEFI) - code/vars auto-located next to QEMU; each Environment keeps its own NVRAM.",
            _ => "Default BIOS (SeaBIOS) unless overridden below.",
        };

        var uefiSelected = IsEffectivelyUefi(kind);
        FirmwarePathPanel.Visibility = uefiSelected ? Visibility.Collapsed : Visibility.Visible;
        UefiCodePanel.Visibility = uefiSelected ? Visibility.Visible : Visibility.Collapsed;
        UefiVarsPanel.Visibility = uefiSelected ? Visibility.Visible : Visibility.Collapsed;

        (WorkloadGuideLink.Content, _workloadGuideFile) = kind switch
        {
            WorkloadKind.BareMetalElf => ("? Bare-metal workloads", "bare-metal-workloads.md"),
            WorkloadKind.UefiApplication => ("? UEFI applications", "uefi-applications.md"),
            _ => ("? Kernel and bootloader workloads", "kernel-bootloader-workloads.md"),
        };
    }

    /// <summary>Whether this Environment is actually configured for
    /// UEFI (pflash/OVMF) firmware right now - gated on whether the
    /// Override panel is even open, not just on whatever
    /// UefiProfileCombo happens to still show. Manual test feedback,
    /// 2026-12-19: without this gate, switching workload type away from
    /// UEFI application left UefiProfileCombo's own stale "OVMF"
    /// selection driving this section's visibility and Command preview
    /// indefinitely, even though Override was never actually opened for
    /// the new workload type - automatic firmware is supposed to follow
    /// kind (see FirmwareAutoText just above, and DeveloperEditorModel.
    /// TryApplyTo's own matching "else" branch on the Save side), not a
    /// leftover combo value nothing ever clears. Shared by
    /// UpdateSectionVisibility and UpdateCommandPreview so the two can
    /// never drift apart on what "is this UEFI" means.</summary>
    private bool IsEffectivelyUefi(WorkloadKind kind) =>
        FirmwareOverridePanel.Visibility == Visibility.Visible
            ? !string.IsNullOrWhiteSpace((UefiProfileCombo.SelectedItem as ComboBoxItem)?.Content as string)
            : kind == WorkloadKind.UefiApplication;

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
        // FilterIndex = 2 ("All files", every filter string here has it as
        // its own second group) is a best-effort default, not a guarantee:
        // Microsoft.Win32.OpenFileDialog's modern IFileOpenDialog backing
        // persists the LAST filter a person actually picked for a given
        // filter-string shape, in the registry, across runs of the app -
        // which can silently override this constructor's own FilterIndex
        // on a later open. Confirmed directly: FilterIndex = 2 alone looked
        // correct in one isolated manual test, then still showed the
        // Kernel filter - not "All files" - on a later run. The Kernel/
        // Initramfs filters below additionally list real extensionless
        // names directly, so the extension-restricted group matches them
        // too regardless of which group the OS actually shows.
        var dialog = new OpenFileDialog { Filter = filter, FilterIndex = 2, FileName = box.Text };
        if (dialog.ShowDialog() == true) box.Text = dialog.FileName;
    }

    private void ElfBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(ElfPathBox, "ELF files (*.elf)|*.elf|All files (*.*)|*.*");
    private void EfiBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(EfiPathBox, "EFI applications (*.efi)|*.efi|All files (*.*)|*.*");
    // Image/bzImage/zImage/uImage/KernelImage listed explicitly (not just
    // "vmlinuz*") - a bare name with no wildcard in an OpenFileDialog
    // filter is an exact-filename match, so each real-world kernel name
    // needs its own entry; a single "*." pattern does not reliably match
    // an extensionless file either (not a standard filter wildcard).
    private void KernelBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(KernelPathBox, "Kernel image (*.bin;*.elf;vmlinuz*;*.img;Image;bzImage;zImage;uImage;KernelImage)|*.bin;*.elf;vmlinuz*;*.img;Image;bzImage;zImage;uImage;KernelImage|All files (*.*)|*.*");
    private void InitrdBrowseButton_Click(object sender, RoutedEventArgs e) => BrowseInto(InitrdPathBox, "Initramfs (*.cpio.gz;*.cpio;*.img;*.gz;initramfs;initrd)|*.cpio.gz;*.cpio;*.img;*.gz;initramfs;initrd|All files (*.*)|*.*");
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
    /// <summary>Quotes <paramref name="value"/> for display/Copy if it
    /// contains a space - manual test feedback, 2026-12-19: a path like
    /// "C:\Program Files\qemu\OVMF_CODE.fd" shown bare is not a command
    /// that can actually be pasted and run, since the shell would read
    /// it as two separate arguments. Values that can never plausibly be
    /// a path/free-text field (machine type, accelerator, display
    /// backend) are left unquoted on purpose - those are always one of a
    /// handful of fixed, space-free tokens.</summary>
    private static string Q(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

    /// <summary>Phase 1 PR 2's own fix for vision/NEXT.md's command-
    /// preview open item: this used to be a second, hand-written
    /// reconstruction of VmProcessManager.BuildArguments/RiscvEmuBoot.
    /// Build's own logic, which had already silently drifted from the
    /// real thing once (it never rendered "-vnc" at all). Now built from
    /// the model's own ToPreviewConfig (the exact same field-writing
    /// code a real Save uses, minus validation) fed into the real
    /// argument builders - this can never drift from what Power On
    /// actually runs again, short of the two being changed together and
    /// still disagreeing.</summary>
    private void UpdateCommandPreview()
    {
        // Confirmed directly (2026-12-28): QEMU starts every hart/CPU at
        // the ELF entry point under -bios none - a bare-metal ELF built
        // without parking secondary harts itself runs once per hart,
        // all racing on the same UART (the actual cause of UART
        // byte-level corruption seen under -smp >= 2, not a QEMU bug).
        // Only actionable for bare-metal ELF (Linux kernel/UEFI already
        // bring up secondary CPUs properly via firmware/kernel code).
        var kind = SelectedWorkloadKind();
        var cpuCount = int.TryParse(CpuBox.Text.Trim(), out var cpu) ? cpu : 1;
        CpuSmpHintText.Visibility = kind == WorkloadKind.BareMetalElf && cpuCount > 1
            ? Visibility.Visible : Visibility.Collapsed;

        var model = BuildModelFromControls();
        model.MemoryMB = int.TryParse(MemoryBox.Text.Trim(), out var mem) ? mem : 1;
        model.CpuCores = cpuCount;
        var previewEnv = model.ToPreviewConfig(_settings.QemuDir);

        var lines = new System.Collections.Generic.List<string>();
        if (model.IsQemu)
        {
            lines.Add($"qemu-system-{previewEnv.Platform.Architecture}.exe");
            AppendArgLines(lines, VmProcessManager.PreviewArguments(previewEnv));
        }
        else
        {
            lines.Add("riscv-emu.exe");
            try
            {
                // Same "<auto>" convention as VmProcessManager.
                // PreviewArguments - real port numbers (console, GDB) are
                // resolved only once Power On actually runs, never here.
                const int placeholderConsolePort = 54320;
                const int placeholderGdbPort = 54321;
                var build = RiscvEmuBoot.Build(previewEnv, _settings.RiscvEmuDir, placeholderConsolePort, model.GdbEnabled ? placeholderGdbPort : (int?)null);
                AppendArgLines(lines, build.Arguments.Select(a =>
                    a == placeholderConsolePort.ToString() || a == placeholderGdbPort.ToString() ? "<auto>" : a).ToList());
            }
            catch (System.InvalidOperationException)
            {
                // RiscvEmuBoot.Build refuses outright (riscv-emu.exe not
                // found at this QemuDir, or neither a Bare-metal ELF nor
                // a Kernel Image set yet) - a live-updating preview must
                // still render something for a draft that is not ready
                // to Power On yet, the same way the old hand-written
                // preview silently showed an incomplete command instead
                // of throwing.
                lines.Add("  (set a Bare-metal ELF or Kernel Image to see the real command)");
            }
        }

        CommandPreviewText.Text = string.Join("\n", lines);
    }

    /// <summary>Formats a flat BuildArguments/RiscvEmuBoot.Build-style
    /// argument list (flag, value, flag, value, ...; a handful of boolean
    /// flags with no value at all) into one line per flag, matching the
    /// mockup's own display - pairs a flag with the next token unless
    /// that token itself starts with "-" (every real flag in either
    /// builder's own output does; no value ever does, short of a
    /// pathological Workload.ExtraArgs token - display-only, and
    /// CopyPreviewButton_Click flattens these lines back to one anyway,
    /// so a misgrouped line there would be cosmetic, never a wrong
    /// command).</summary>
    private static void AppendArgLines(System.Collections.Generic.List<string> lines, System.Collections.Generic.IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var line = "  " + args[i];
            if (i + 1 < args.Count && !args[i + 1].StartsWith('-'))
            {
                line += " " + Q(args[i + 1]);
                i++;
            }
            lines.Add(line);
        }
    }

    /// <summary>The displayed text is deliberately multi-line (one flag
    /// per line, matching the mockup), but a straight line-for-line
    /// copy of that is not a command a shell can actually run -
    /// continuation lines ("  -kernel ...") have no way to tell a shell
    /// they belong to the previous line, and the "# managed by UHP"
    /// comments are only meant for this on-screen display. Manual test
    /// feedback, 2026-12-19 (the other half of the same "Copy must give
    /// a command that can be run directly" complaint - Q() above fixes
    /// the missing quoting): collapsing every line into one, stripping
    /// the "# ..." comments, is what actually makes Copy paste-and-run.</summary>
    private void CopyPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        var singleLine = string.Join(" ", CommandPreviewText.Text
            .Split('\n')
            .Select(line =>
            {
                var hashIndex = line.IndexOf('#');
                return (hashIndex >= 0 ? line[..hashIndex] : line).Trim();
            })
            .Where(line => line.Length > 0));
        Clipboard.SetText(singleLine);
    }

    private void ChoosingAnEngineGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "choosing-an-engine.md");
    private void WorkloadGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, _workloadGuideFile);
    private void DebuggingGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "debugging-gdb-lldb.md");
    private void BareMetalGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "bare-metal-workloads.md");
    private void KernelBootloaderGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "kernel-bootloader-workloads.md");
    private void UefiGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "uefi-applications.md");

    public bool TryApply()
    {
        var model = BuildModelFromControls();
        var isQemu = model.IsQemu;

        if (!int.TryParse(MemoryBox.Text.Trim(), out var memory) || memory < (isQemu ? 16 : 1))
        {
            ShowFieldError(MemoryErrorText, isQemu ? "Memory must be a number of MB, at least 16." : "Memory must be a positive number of MB.");
            return false;
        }
        model.MemoryMB = memory;

        if (isQemu)
        {
            if (!int.TryParse(CpuBox.Text.Trim(), out var cpu) || cpu < 1) { ShowFieldError(CpuErrorText, "CPU cores must be a positive whole number."); return false; }
            model.CpuCores = cpu;
        }

        if (!model.TryApplyTo(_env, _vmService, _settings.QemuDir, out var errorField, out var errorMessage))
        {
            var block = errorField switch
            {
                DeveloperEditorField.Name => NameErrorText,
                DeveloperEditorField.Memory => MemoryErrorText,
                DeveloperEditorField.Cpu => CpuErrorText,
                DeveloperEditorField.Elf => ElfErrorText,
                DeveloperEditorField.Kernel => KernelErrorText,
                DeveloperEditorField.ShutdownCommand => ShutdownCommandErrorText,
                DeveloperEditorField.Disk => DiskErrorText,
                DeveloperEditorField.UefiCode => UefiCodeErrorText,
                DeveloperEditorField.UefiVars => UefiVarsErrorText,
                DeveloperEditorField.Architecture => ArchitectureErrorText,
                DeveloperEditorField.PortForwards => PortForwardsErrorText,
                _ => NameErrorText,
            };
            ShowFieldError(block, errorMessage);
            return false;
        }

        HideFieldError(NameErrorText);
        HideFieldError(MemoryErrorText);
        HideFieldError(CpuErrorText);
        HideFieldError(ElfErrorText);
        HideFieldError(KernelErrorText);
        HideFieldError(ShutdownCommandErrorText);
        HideFieldError(DiskErrorText);
        HideFieldError(UefiCodeErrorText);
        HideFieldError(UefiVarsErrorText);
        HideFieldError(ArchitectureErrorText);
        HideFieldError(PortForwardsErrorText);

        // A field just typed into already refreshed this live (see the
        // constructor's own TextChanged bubbling remarks), but a value
        // TryApplyTo just derived rather than read verbatim - the
        // "automatic" OVMF code/vars paths, MachineType forced to "q35" -
        // would otherwise only show up the next time some field actually
        // changes, not immediately on Save.
        UpdateCommandPreview();
        return true;
    }

    /// <summary>Also scrolls the error into view - see ClassicEditor's
    /// own identical ShowFieldError remarks.</summary>
    private static void ShowFieldError(TextBlock block, string message)
    {
        block.Text = message;
        block.Visibility = Visibility.Visible;
        block.BringIntoView();
    }

    private static void HideFieldError(TextBlock block) => block.Visibility = Visibility.Collapsed;
}
