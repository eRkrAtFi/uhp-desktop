using System.Windows;
using UHP.Core.Models;

namespace UHP.Desktop;

/// <summary>
/// Template picker for a new Environment - UX-2 PR 4, item 1
/// (vision/ux-design/Main.dc.html), plus the fourth "UEFI development"
/// card decided in vision/FEATURE-AUDIT.md item 5 (phase 1 PR 3).
/// Replaces NewEnvironmentWindow's own four-button picker ("Operating
/// System"/"Firmware / UEFI"/"Kernel / Bootloader"/"Bare-metal /
/// Embedded") with a four-card one of its own - not the mockup's
/// original three cards plus a standalone "Firmware / UEFI" card;
/// see this file's own XAML comment for why the fourth card here is
/// "UEFI development", not that one.
/// </summary>
public partial class NewEnvironmentTypeWindow : Window
{
    /// <summary>"Qemu" or "RiscvEmu" (matches IEngine.Id exactly), set
    /// only when the dialog closes with DialogResult true.</summary>
    public string SelectedEngineId { get; private set; } = "Qemu";

    /// <summary>True only for the "Bare-metal / embedded" card -
    /// MainWindow's own NewButton_Click uses this to pre-set
    /// Workload.ElfPath-related defaults (Debug.GdbEnabled,
    /// Debug.EnterSends = "LF") that the other cards should not get.</summary>
    public bool IsBareMetal { get; private set; }

    /// <summary>True only for the "UEFI development" card -
    /// MainWindow's own NewButton_Click uses this to pre-set the whole
    /// combination a UEFI application actually needs (Workload.Kind,
    /// Platform.Architecture/MachineType, Firmware.UefiProfile), not
    /// just the workload-type radio - see vision/FEATURE-AUDIT.md item 5
    /// for why a description tweak on "Bare-metal / embedded" alone was
    /// rejected in favor of this dedicated card.</summary>
    public bool IsUefiDevelopment { get; private set; }

    /// <summary>Classic for "Operating system", Developer for the other
    /// two - see EditorKind's own remarks. Never Firmware/UEFI-specific
    /// here (see this file's own class remarks).</summary>
    public EditorKind SelectedEditorKind { get; private set; } = EditorKind.Developer;

    /// <summary>The exact card title text the user picked ("Operating
    /// system", "Kernel / bootloader", "Bare-metal / embedded") - fed
    /// into VmService.SuggestEnvironmentName by the caller, so a second
    /// Environment created from the same card becomes e.g. "Operating
    /// system 2", not "New Environment 2" (EnvironmentConfig's own class
    /// default). Not a WorkloadKind/EditorKind enum name - the card's own
    /// display text, deliberately.</summary>
    public string SuggestedBaseName { get; private set; } = "New Environment";

    /// <param name="classicMode">True for AppSettings.UiMode.Classic -
    /// collapses the wizard to just the "Operating system" card plus a
    /// "More options..." link (vision/ROADMAP-1.0.md goal 5); false (the
    /// default, used by every call site before this parameter existed)
    /// shows all four cards from the start.</param>
    public NewEnvironmentTypeWindow(bool classicMode = false)
    {
        InitializeComponent();
        if (classicMode)
        {
            KernelBootloaderButton.Visibility = Visibility.Collapsed;
            BareMetalButton.Visibility = Visibility.Collapsed;
            UefiDevelopmentButton.Visibility = Visibility.Collapsed;
            MoreOptionsButton.Visibility = Visibility.Visible;
        }
    }

    private void MoreOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        KernelBootloaderButton.Visibility = Visibility.Visible;
        BareMetalButton.Visibility = Visibility.Visible;
        UefiDevelopmentButton.Visibility = Visibility.Visible;
        MoreOptionsButton.Visibility = Visibility.Collapsed;
    }

    private void OperatingSystemButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedEngineId = "Qemu";
        SelectedEditorKind = EditorKind.Classic;
        SuggestedBaseName = "Operating system";
        DialogResult = true;
    }

    private void KernelBootloaderButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedEngineId = "RiscvEmu";
        SelectedEditorKind = EditorKind.Developer;
        SuggestedBaseName = "Kernel / bootloader";
        DialogResult = true;
    }

    private void BareMetalButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedEngineId = "RiscvEmu";
        IsBareMetal = true;
        SelectedEditorKind = EditorKind.Developer;
        SuggestedBaseName = "Bare-metal / embedded";
        DialogResult = true;
    }

    private void UefiDevelopmentButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedEngineId = "Qemu";
        IsUefiDevelopment = true;
        SelectedEditorKind = EditorKind.Developer;
        SuggestedBaseName = "UEFI development";
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
