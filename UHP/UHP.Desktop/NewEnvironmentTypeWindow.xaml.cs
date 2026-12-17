using System.Windows;
using UHP.Core.Models;

namespace UHP.Desktop;

/// <summary>
/// Template picker for a new Environment - UX-2 PR 4, item 1
/// (vision/ux-design/Main.dc.html). Replaces NewEnvironmentWindow's own
/// four-button picker ("Operating System"/"Firmware / UEFI"/
/// "Kernel / Bootloader"/"Bare-metal / Embedded") with the mockup's
/// three-card one - "Firmware / UEFI" becomes a workload-type choice
/// under "Bare-metal / embedded" once the Developer editor (PR 4, item 3)
/// exists, not a card of its own here; see this file's own XAML comment
/// for what that means in the meantime.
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

    public NewEnvironmentTypeWindow()
    {
        InitializeComponent();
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

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
