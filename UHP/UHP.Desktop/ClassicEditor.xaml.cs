using System.IO;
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

        // Load mapping lives in ClassicEditorModel (UHP.Core.Editors, no
        // WPF dependency - UHP.SelfTest's own backward-compatibility
        // test exercises the exact same FromConfig/TryApplyTo this
        // control just binds to) - this constructor only ever reads from
        // the model below, never from env directly, so the two can never
        // drift apart.
        var model = ClassicEditorModel.FromConfig(env);

        NameBox.Text = model.Name;
        DescriptionBox.Text = model.Description;
        IsoBox.Text = model.IsoPath;
        MemoryBox.Text = model.MemoryMB.ToString();
        CpuBox.Text = model.CpuCores.ToString();
        MachineTypeBox.Text = model.MachineType;
        BootOrderBox.Text = model.BootOrder;
        ExtraArgsBox.Text = model.ExtraArgs;
        SelectComboItem(AcceleratorCombo, model.Accelerator);
        SelectComboItem(DisplayCombo, model.Display);
        NetworkCheckBox.IsChecked = model.NetworkEnabled;

        // Checked below fires DiskModeRadio_Checked/FirmwareRadio_Checked
        // (wired in XAML) immediately, which is exactly what sets the
        // matching panel's visibility/hint - no separate call needed here.
        DiskPathBox.Text = model.DiskPath;
        if (model.UseExistingDisk) DiskExistingRadio.IsChecked = true;
        else DiskNewRadio.IsChecked = true;

        if (model.UseUefi) UefiRadio.IsChecked = true;
        else BiosRadio.IsChecked = true;

        SshForwardCheckBox.IsChecked = model.SshForwardEnabled;
        SshHostPortBox.Text = model.SshHostPort.ToString();
        HttpForwardCheckBox.IsChecked = model.HttpForwardEnabled;
        HttpHostPortBox.Text = model.HttpHostPort.ToString();
        RdpForwardCheckBox.IsChecked = model.RdpForwardEnabled;
        RdpHostPortBox.Text = model.RdpHostPort.ToString();
        NetworkCheckBox.Checked += (_, _) => UpdatePortForwardingVisibility();
        NetworkCheckBox.Unchecked += (_, _) => UpdatePortForwardingVisibility();
        UpdatePortForwardingVisibility();

        AcceleratorCombo.SelectionChanged += (_, _) => UpdateAutoSummary();
        DisplayCombo.SelectionChanged += (_, _) => UpdateAutoSummary();
        UpdateAutoSummary();
    }

    private void UpdatePortForwardingVisibility() =>
        PortForwardingSection.Visibility = NetworkCheckBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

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

    private void GettingStartedGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "getting-started.md");
    private void InstallFromIsoGuideLink_Click(object sender, RoutedEventArgs e) => GuideLinks.Open(this, "install-os-from-iso.md");

    private void IsoBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        // Default to "All files" (its own second filter group) - same
        // reasoning as DeveloperEditor's own BrowseInto: a fixed extension
        // list can never cover every real file a user might actually have.
        var dialog = new OpenFileDialog { Filter = "ISO images (*.iso)|*.iso|All files (*.*)|*.*", FilterIndex = 2, FileName = IsoBox.Text };
        if (dialog.ShowDialog() == true) IsoBox.Text = dialog.FileName;
    }

    private void DiskBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Disk images (*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx)|*.qcow2;*.img;*.raw;*.vmdk;*.vdi;*.vhdx|All files (*.*)|*.*",
            FilterIndex = 2,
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
        var model = new ClassicEditorModel
        {
            Name = NameBox.Text,
            Description = DescriptionBox.Text,
            IsoPath = IsoBox.Text,
            DiskPath = DiskPathBox.Text,
            UseExistingDisk = DiskExistingRadio.IsChecked == true,
            Accelerator = (AcceleratorCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Platform.Accelerator,
            Display = (DisplayCombo.SelectedItem as ComboBoxItem)?.Content as string ?? _env.Debug.Display,
            MachineType = MachineTypeBox.Text,
            BootOrder = BootOrderBox.Text,
            ExtraArgs = ExtraArgsBox.Text,
            NetworkEnabled = NetworkCheckBox.IsChecked == true,
            UseUefi = UefiRadio.IsChecked == true,
            SshForwardEnabled = SshForwardCheckBox.IsChecked == true,
            HttpForwardEnabled = HttpForwardCheckBox.IsChecked == true,
            RdpForwardEnabled = RdpForwardCheckBox.IsChecked == true,
        };

        if (!int.TryParse(MemoryBox.Text.Trim(), out var memory) || memory < 16)
        {
            ShowFieldError(MemoryErrorText, "Memory must be a number of MB, at least 16.");
            return false;
        }
        model.MemoryMB = memory;

        if (!int.TryParse(CpuBox.Text.Trim(), out var cpu) || cpu < 1)
        {
            ShowFieldError(CpuErrorText, "CPU cores must be a positive whole number.");
            return false;
        }
        model.CpuCores = cpu;

        if (model.SshForwardEnabled && (!int.TryParse(SshHostPortBox.Text.Trim(), out var sshPort) || sshPort < 1 || sshPort > 65535))
        {
            ShowFieldError(PortForwardsErrorText, "SSH host port must be a number from 1 to 65535.");
            return false;
        }
        model.SshHostPort = int.TryParse(SshHostPortBox.Text.Trim(), out var sshHostPort) ? sshHostPort : model.SshHostPort;

        if (model.HttpForwardEnabled && (!int.TryParse(HttpHostPortBox.Text.Trim(), out var httpPort) || httpPort < 1 || httpPort > 65535))
        {
            ShowFieldError(PortForwardsErrorText, "HTTP host port must be a number from 1 to 65535.");
            return false;
        }
        model.HttpHostPort = int.TryParse(HttpHostPortBox.Text.Trim(), out var httpHostPort) ? httpHostPort : model.HttpHostPort;

        if (model.RdpForwardEnabled && (!int.TryParse(RdpHostPortBox.Text.Trim(), out var rdpPort) || rdpPort < 1 || rdpPort > 65535))
        {
            ShowFieldError(PortForwardsErrorText, "RDP host port must be a number from 1 to 65535.");
            return false;
        }
        model.RdpHostPort = int.TryParse(RdpHostPortBox.Text.Trim(), out var rdpHostPort) ? rdpHostPort : model.RdpHostPort;

        if (!model.TryApplyTo(_env, _vmService, _settings.QemuDir, out var errorField, out var errorMessage))
        {
            var block = errorField switch
            {
                ClassicEditorField.Name => NameErrorText,
                ClassicEditorField.Memory => MemoryErrorText,
                ClassicEditorField.Cpu => CpuErrorText,
                ClassicEditorField.PortForwards => PortForwardsErrorText,
                _ => GeneralErrorText,
            };
            ShowFieldError(block, errorMessage);
            return false;
        }

        HideFieldError(NameErrorText);
        HideFieldError(MemoryErrorText);
        HideFieldError(CpuErrorText);
        HideFieldError(PortForwardsErrorText);
        HideFieldError(GeneralErrorText);
        return true;
    }

    /// <summary>Also scrolls the error into view (user's explicit
    /// request, 2026-12-18: a Save failure must not look like it silently
    /// did nothing just because the one field the error applies to
    /// happens to be scrolled out of the Settings tab's own ScrollViewer
    /// at the time) - BringIntoView walks up to the nearest scrollable
    /// ancestor on its own, so this needs no reference to that
    /// ScrollViewer here.</summary>
    private static void ShowFieldError(TextBlock block, string message)
    {
        block.Text = message;
        block.Visibility = Visibility.Visible;
        block.BringIntoView();
    }

    private static void HideFieldError(TextBlock block) => block.Visibility = Visibility.Collapsed;
}
