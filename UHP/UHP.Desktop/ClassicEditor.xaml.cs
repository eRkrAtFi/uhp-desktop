using System.IO;
using System.Windows;
using System.Windows.Controls;
using UHP.Core.Models;
using UHP.Core.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using UserControl = System.Windows.Controls.UserControl;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace UHP.Desktop;

/// <summary>
/// The "Operating system" editor (vision/ux-design/Classic.dc.html) -
/// UX-2 PR 4, item 2. A purpose-built layout over a curated subset of
/// IEngine.GetConfigSchema("Qemu")'s own fields (Classic is always QEMU -
/// decision 3 in the plan), not EnvironmentEditWindow's generic one-row-
/// per-field grid. Only shows what a classic hypervisor asks for; the
/// "Show advanced" section exposes the handful of fields a plain OS
/// install can still reasonably need (machine type, accelerator,
/// display, boot order, extra arguments) - Platform.Architecture itself
/// is never shown here at all, fixed to whatever CreateDraft already
/// seeded it with (x86_64).
///
/// Hosted by MainWindow's own Settings tab (UX-2 PR 4 item 4,
/// MainWindow.xaml.cs's BuildSettingsTab) for any Environment whose
/// EditorKind is Classic - both for an Environment just created (New
/// Environment opens this tab immediately instead of a separate
/// creation dialog) and for editing an existing one (Edit button/
/// context-menu item, item 5 - EnvironmentEditWindow itself is gone).
/// </summary>
public partial class ClassicEditor : UserControl
{
    private readonly EnvironmentConfig _env;
    private readonly AppSettings _settings;
    private readonly IVmService _vmService;

    public ClassicEditor(EnvironmentConfig env, AppSettings settings, IVmService vmService)
    {
        InitializeComponent();
        _env = env;
        _settings = settings;
        _vmService = vmService;

        NameBox.Text = env.Name;
        DescriptionBox.Text = env.Description;
        IsoBox.Text = env.Workload.CdromPath;
        MemoryBox.Text = env.Platform.MemoryMB.ToString();
        CpuBox.Text = env.Platform.CpuCores.ToString();
        MachineTypeBox.Text = env.Platform.MachineType;
        BootOrderBox.Text = env.Workload.BootOrder;
        ExtraArgsBox.Text = env.Workload.ExtraArgs;
        SelectComboItem(AcceleratorCombo, env.Platform.Accelerator);
        SelectComboItem(DisplayCombo, env.Debug.Display);
        NetworkCheckBox.IsChecked = env.Platform.NetworkMode != "none";

        // Checked below fires DiskModeRadio_Checked/FirmwareRadio_Checked
        // (wired in XAML) immediately, which is exactly what sets the
        // matching panel's visibility/hint - no separate call needed here.
        if (!string.IsNullOrWhiteSpace(env.Workload.DiskPath))
        {
            DiskPathBox.Text = env.Workload.DiskPath;
            DiskExistingRadio.IsChecked = true;
        }
        else
        {
            DiskNewRadio.IsChecked = true;
        }

        if (!string.IsNullOrWhiteSpace(env.Firmware.UefiProfile))
            UefiRadio.IsChecked = true;
        else
            BiosRadio.IsChecked = true;

        AcceleratorCombo.SelectionChanged += (_, _) => UpdateAutoSummary();
        DisplayCombo.SelectionChanged += (_, _) => UpdateAutoSummary();
        UpdateAutoSummary();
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

    private void UpdateAutoSummary()
    {
        var whpxAvailable = WhpxStatus.IsEnabled();
        var accelerator = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Platform.Accelerator;
        var display = (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Debug.Display;
        AutoSummaryText.Text = $"Chosen automatically: QEMU \u00b7 {_env.Platform.Architecture} \u00b7 acceleration {accelerator} ({(whpxAvailable ? "available" : "not available")} on this PC) \u00b7 display in a {display} window";
    }

    private void DiskModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        DiskNewPanel.Visibility = DiskNewRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DiskExistingPanel.Visibility = DiskExistingRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FirmwareRadio_Checked(object sender, RoutedEventArgs e)
    {
        FirmwareHintText.Text = UefiRadio.IsChecked == true
            ? "UEFI uses the OVMF firmware that comes with QEMU. Each Environment keeps its own UEFI variables."
            : "Legacy BIOS (SeaBIOS) for older operating systems.";
    }

    private void AdvancedToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = AdvancedToggle.IsChecked == true;
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AdvancedToggleLabel.Text = show ? "Hide advanced" : "Show advanced";
    }

    private void IsoBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "ISO images (*.iso)|*.iso|All files (*.*)|*.*", FileName = IsoBox.Text };
        if (dialog.ShowDialog() == true) IsoBox.Text = dialog.FileName;
    }

    private void DiskBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Disk images (*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx)|*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx|All files (*.*)|*.*",
            FileName = DiskPathBox.Text,
        };
        if (dialog.ShowDialog() == true) DiskPathBox.Text = dialog.FileName;
    }

    /// <summary>Reuses CreateDiskWindow as-is (the same dialog Storage's
    /// own "Create disk" button and EnvironmentEditWindow's "New..."
    /// button already open) rather than re-implementing its real
    /// overwrite-confirmation/qemu-img/disk-registry logic a second time
    /// here just to get an inline Size/GB field closer to the mockup's
    /// own look.</summary>
    private void DiskCreateButton_Click(object sender, RoutedEventArgs e)
    {
        var suggestedName = string.IsNullOrWhiteSpace(NameBox.Text) ? "disk" : NameBox.Text;
        var suggestedPath = Path.Combine(AppPaths.DisksDir, suggestedName + ".qcow2");
        Directory.CreateDirectory(AppPaths.DisksDir);
        var dialog = new CreateDiskWindow(_settings.QemuDir, suggestedPath, _vmService, "qcow2") { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        DiskPathBox.Text = dialog.CreatedPath;
        DiskCreatedText.Text = $"Created: {dialog.CreatedPath}";
    }

    /// <summary>Validates and writes every field back into the
    /// EnvironmentConfig passed to the constructor - the caller (not yet
    /// written - see this file's own class remarks) decides what happens
    /// next (Save and close for New Environment, Save and clear dirty
    /// state for the Settings tab). Mirrors EnvironmentEditWindow's own
    /// OkButton_Click, but only over the curated field subset this editor
    /// actually shows controls for - RequiredWhen checks for fields this
    /// editor never exposes (Firmware.UefiCodePath/UefiVarsTemplatePath,
    /// only ever auto-filled below) would otherwise be an unfixable dead
    /// end with no control to fix them from.</summary>
    public bool TryApply()
    {
        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowFieldError(NameErrorText, "Name is required.");
            return false;
        }
        if (_vmService.IsNameTaken(name, _env.Id))
        {
            ShowFieldError(NameErrorText, $"An Environment named \"{name}\" already exists - choose a different name.");
            return false;
        }
        HideFieldError(NameErrorText);

        if (!int.TryParse(MemoryBox.Text.Trim(), out var memory) || memory < 16)
        {
            ShowFieldError(MemoryErrorText, "Memory must be a number of MB, at least 16.");
            return false;
        }
        HideFieldError(MemoryErrorText);

        if (!int.TryParse(CpuBox.Text.Trim(), out var cpu) || cpu < 1)
        {
            ShowFieldError(CpuErrorText, "CPU cores must be a positive whole number.");
            return false;
        }
        HideFieldError(CpuErrorText);

        var diskPath = DiskPathBox.Text.Trim();
        if (DiskNewRadio.IsChecked == true && string.IsNullOrWhiteSpace(diskPath))
        {
            ShowFieldError(GeneralErrorText, "Create a disk, or switch to \"Use existing disk\".");
            return false;
        }
        HideFieldError(GeneralErrorText);

        _env.Name = name;
        _env.Description = DescriptionBox.Text.Trim();
        _env.Workload.CdromPath = IsoBox.Text.Trim();
        _env.Workload.DiskPath = diskPath;
        _env.Platform.MemoryMB = memory;
        _env.Platform.CpuCores = cpu;
        _env.Platform.NetworkMode = NetworkCheckBox.IsChecked == true ? "user" : "none";
        _env.Platform.MachineType = MachineTypeBox.Text.Trim();
        _env.Platform.Accelerator = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Platform.Accelerator;
        _env.Debug.Display = (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Debug.Display;
        _env.Workload.BootOrder = BootOrderBox.Text.Trim();
        _env.Workload.ExtraArgs = ExtraArgsBox.Text.Trim();

        // Same OVMF-requires-x86_64/q35 rule GetConfigSchema's own
        // Firmware.UefiProfile Hint documents, and the same
        // auto-locate-or-leave-empty behavior as
        // VmProcessManager.ApplyUefiTemplateDefaults - Classic has no
        // control of its own for UefiCodePath/UefiVarsTemplatePath (see
        // this method's own remarks), only ever auto-fills them.
        if (UefiRadio.IsChecked == true)
        {
            _env.Firmware.UefiProfile = "OVMF";
            _env.Platform.Architecture = "x86_64";
            if (string.IsNullOrWhiteSpace(_env.Platform.MachineType)) _env.Platform.MachineType = "q35";
            if (OvmfLocator.FindDefault(_settings.QemuDir, "OVMF") is { } found)
            {
                _env.Firmware.UefiCodePath = found.CodePath;
                _env.Firmware.UefiVarsTemplatePath = found.VarsPath;
            }
        }
        else
        {
            _env.Firmware.UefiProfile = "";
        }

        return true;
    }

    private static void ShowFieldError(TextBlock block, string message)
    {
        block.Text = message;
        block.Visibility = Visibility.Visible;
    }

    private static void HideFieldError(TextBlock block) => block.Visibility = Visibility.Collapsed;
}
