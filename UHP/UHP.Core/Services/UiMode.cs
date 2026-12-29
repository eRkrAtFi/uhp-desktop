using System.Collections.Generic;
using System.Linq;
using UHP.Core.Models;

namespace UHP.Core.Services;

/// <summary>App-wide "how will you use UHP?" choice (phase 1 PR 4,
/// vision/ROADMAP-1.0.md goal 5) - decides what the Navigator and the
/// New Environment wizard show. Stored on AppSettings, never on any one
/// EnvironmentConfig: it is a preference about the app's own UI, not a
/// property of any Environment (contrast EditorKind, which is set once
/// per Environment and never changes with this).</summary>
public enum UiMode
{
    Classic,
    Development,
}

/// <summary>Pure, WPF-free decision logic for UiMode - kept testable by
/// UHP.SelfTest the same way DeveloperEditorModel.ArchitectureForEngine
/// already is, rather than living only inside MainWindow.xaml.cs.</summary>
public static class UiModeRules
{
    /// <summary>Classic UiMode hides the Monitor tab and the Summary
    /// General card's Config file row - but only for a Classic-editor
    /// ("Operating system") Environment. A Developer-kind Environment
    /// (Kernel/bootloader, Bare-metal, UEFI development) keeps its full
    /// detail page, Monitor/GDB tab included, regardless of the app-wide
    /// UiMode (approved amendment, 2026-12-29) - UiMode only ever
    /// affects the Navigator, the wizard, and this first-run default,
    /// never an Environment's own already-chosen EditorKind.</summary>
    public static bool HidesAdvancedDetailsFor(UiMode? mode, EditorKind editorKind) =>
        mode == UiMode.Classic && editorKind == EditorKind.Classic;

    /// <summary>What the first-run "How will you use UHP?" dialog
    /// defaults to, for an existing install with no UiMode saved yet -
    /// Development, not a blind Classic default, if any Developer-kind
    /// Environment already exists (approved amendment, 2026-12-29).</summary>
    public static UiMode DefaultFor(IEnumerable<EnvironmentConfig> existingEnvironments) =>
        existingEnvironments.Any(e => e.EditorKind == EditorKind.Developer) ? UiMode.Development : UiMode.Classic;
}
