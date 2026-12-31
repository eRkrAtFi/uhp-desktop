using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using UHP.Core.Models;
using UHP.Desktop.Models;
using UHP.Core.Services;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace UHP.Desktop;

public partial class MainWindow : Window
{
    // The one and only object this window talks to for anything VM-related
    // - no VmStore, no per-engine manager, and no
    // "if (Config.Kind == "RiscvEmu")" branching lives here any more; all
    // three now live once, inside VmService (see UHP.Core).
    private readonly IVmService _vmService = new VmService();
    private AppSettings _settings = new();
    private readonly ObservableCollection<VmListItem> _items = new();
    private readonly Dictionary<string, ConsoleWindow> _consoleWindows = new();

    // A separate view over _items for the grid, so the search box's filter
    // only hides rows from the grid - not from VirtualMachinesNode's own
    // ItemsSource further up, which is bound directly to _items. Both would
    // otherwise share WPF's one cached "default view" per source collection,
    // and filtering one would silently filter the other too.
    private readonly CollectionViewSource _vmGridSource = new();
    private double _recentTasksExpandedHeight = 104;

    // Settings tab (UX-2 PR 4 item 4) - which VM's Classic/Developer editor
    // SettingsEditorHost currently holds, and whether it has unsaved edits.
    // _settingsEditor is never torn down just because the user switched to
    // a different tab (Console/Monitor) or right-clicked something else -
    // only BuildSettingsTab (a different VM selected, or an explicit
    // Cancel/Discard) ever replaces it, so Cancel-ing out of the "unsaved
    // changes" prompt below genuinely leaves the in-progress edit intact.
    private UserControl? _settingsEditor;
    private string? _settingsHostedVmId;
    private bool _settingsDirty;

    public MainWindow()
    {
        InitializeComponent();
        _vmGridSource.Source = _items;
        _vmGridSource.Filter += VmGridFilter;
        VmList.ItemsSource = _vmGridSource.View;
        VirtualMachinesNode.ItemsSource = _items;
        HostNameText.Text = Environment.MachineName;
        // Set here, not via IsSelected="True" in XAML: a TreeViewItem fires
        // SelectedItemChanged synchronously as soon as its IsSelected setter
        // runs, which for an XAML-declared value happens mid-InitializeComponent
        // - before VirtualMachinesPage/HostPage/etc. further down in the same
        // document have been constructed yet, so the handler's very first
        // access of one of them threw a NullReferenceException and crashed
        // the app before its window ever appeared. Both fields exist by now.
        VirtualMachinesNode.IsSelected = true;

        _settings = AppSettings.Load();
        ApplyUiMode();
        RestoreColumnWidths();
        // A VM's process exiting without this window's own Power On/Shut
        // Down/Force Stop handlers having asked for it (closing a QEMU
        // gtk/sdl window directly, a crash, or a graceful ACPI shutdown
        // finally completing well after Shut Down's own task already
        // completed) used to be detected and logged right here - moved
        // into VmService itself (see its own DetectUnexpectedStop), since
        // Recent Tasks is now "history that lives in Core", Core's own history, not
        // something the WPF layer computes. This handler's only job now is
        // refreshing the grid's own Running/Stopped state.
        _vmService.StateChanged += () => Dispatcher.Invoke(RefreshRunStates);
        _vmService.TasksChanged += () => Dispatcher.Invoke(RefreshRecentTasks);
        // Replaces the DispatcherTimer this window used to own and poll
        // GetSnapshot/QueryGuestStatusAsync from every 2 seconds - that
        // loop now lives in VmService itself (a plain, non-WPF Timer), and
        // this window just reacts to what it pushes. The Dispatcher.Invoke
        // here is still correct and still necessary: VmService's timer
        // fires on a thread-pool thread, and every VmListItem property
        // write below must happen on the UI thread for WPF's bindings to
        // see it safely.
        _vmService.StatsReceived += (vmId, stats) => Dispatcher.Invoke(() => ApplyStats(vmId, stats));
        // LastRunStore.Save (VmService's own internal ProcessExited
        // subscriber, wired in its constructor - which already ran, since
        // _vmService's field initializer runs before this constructor
        // body) always fires before this one: multicast delegates invoke
        // in subscription order, and that subscription happened first.
        // RefreshConsoleTab needs that ordering - it reads GetLastRunInfo,
        // which would otherwise still be the PREVIOUS run's file for a
        // moment. RefreshRunStates' own StateChanged-triggered call below
        // still covers the Running-transition half (Clear/SetReadOnly) -
        // this one only needs to cover Stopped, once the file is fresh.
        _vmService.ProcessExited += vmId => Dispatcher.Invoke(() =>
        {
            if (vmId == _detailVmId) RefreshConsoleTab();
        });

        LoadVms();
        RefreshToolbarState();
        RefreshRecentTasks();
        QemuDirBox.Text = _settings.QemuDir;
        RiscvEmuDirBox.Text = _settings.RiscvEmuDir;

        // Both the "import legacy data" prompt and the quarantine notice
        // need a real, already-shown window to parent to - WPF's
        // Window.Owner setter throws "Cannot set Owner property to a
        // Window that has not been shown previously" for a not-yet-shown
        // owner, and this constructor still hasn't been Show()n by WPF's
        // own StartupUri mechanism at this point. ContentRendered is the
        // first point in this window's own lifecycle where that is true.
        // Confirmed directly, 2026-12-29: both dialogs crashed the whole
        // app on startup when called with `this` from here instead (see
        // fix/quarantine-owner-crash).
        ContentRendered += MainWindow_OnContentRendered;

        // Both fire-and-forget, not awaited, for the same reason
        // ConsolePreviewTerminal.InitializeAsync below already is: must
        // not block this constructor, and nothing downstream depends on
        // either having completed yet - the Engines page's own initial
        // "not found"/"-" text is what EnginesPage.xaml declares in XAML
        // for every TextBlock these calls go on to fill in once they do.
        _ = RefreshEnginesPageAsync();

        // Fire-and-forget, not awaited: WebView2's own async setup must
        // not block this constructor (ShowDialog/Show need to return
        // promptly) - Attach itself is always safe to call even before
        // this finishes (see TerminalControl's own remarks), so nothing
        // downstream actually depends on this having completed yet.
        // ShowStoppedBanner off: the Console tab shows its own, more
        // detailed WPF-level banner instead (see RefreshConsoleTab) -
        // terminal.html's internal one would just be a second, redundant
        // banner for the same stop.
        DetailConsoleTerminal.ShowStoppedBanner = false;
        _ = DetailConsoleTerminal.InitializeAsync();
    }

    /// <summary>Runs once, the first time this window has actually been
    /// shown (see the ContentRendered subscription above for why this
    /// can't run from the constructor itself). Unsubscribes immediately -
    /// ContentRendered is documented to be able to fire more than once in
    /// some WPF scenarios, and both prompts below are meant to be a
    /// one-time startup check, not something that could re-show itself
    /// later in this window's life.</summary>
    private void MainWindow_OnContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= MainWindow_OnContentRendered;

        // First-run (or an existing install with no UiMode saved yet) -
        // "How will you use UHP?" (phase 1 PR 4, vision/ROADMAP-1.0.md
        // goal 5). LoadVms() already ran in the constructor, so
        // UiModeRules.DefaultFor sees every real Environment this install
        // already has, not an empty list - an install that already has a
        // Developer-kind Environment gets Development pre-selected, not a
        // blind Classic default. Closing the dialog without clicking
        // Continue (the window's own title-bar X) leaves UiMode unset -
        // this just asks again next launch, same as never having
        // answered at all.
        if (_settings.UiMode == null)
        {
            var defaultMode = UiModeRules.DefaultFor(_items.Select(i => i.Config));
            var modeDialog = new FirstRunModeWindow(defaultMode) { Owner = this };
            if (modeDialog.ShowDialog() == true)
            {
                _settings.UiMode = modeDialog.SelectedMode;
                _settings.Save();
                ApplyUiMode();
            }
        }

        // Ask, rather than silently copying (including every disk image,
        // which the old behavior did) - see AppPaths.HasUnimportedLegacyData's
        // own remarks for why.
        if (AppPaths.HasUnimportedLegacyData())
        {
            var confirmed = ConfirmDialog.ShowYesNo(this,
                "Found existing UHP data in %APPDATA%. Import it?\n\n" +
                "Only Environment configurations are imported - disk images are not copied and stay where they already are.",
                "Import existing data?", isDestructive: false);
            if (confirmed)
            {
                var imported = AppPaths.ImportLegacyConfigs(AppContext.BaseDirectory,
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                _vmService.RecordTask("Import", "%APPDATA%", true, $"Imported {imported} Environment configuration(s).");
                // The constructor's own first LoadVms() ran before these
                // files existed - reload now so they show up without
                // requiring a restart. This also refreshes
                // LastQuarantinedFiles for ReportQuarantinedEnvironmentsIfAny
                // below, in case one of the imported files needs it too.
                LoadVms();
                RefreshToolbarState();
            }
        }

        ReportQuarantinedEnvironmentsIfAny();
    }

    /// <summary>fix/migration-quarantine: LoadVms() above just silently
    /// drops whatever IVmService.LastQuarantinedFiles lists - a config
    /// file EnvironmentStore refused to load or migrate (most
    /// importantly, a new-shape file missing SchemaVersion that the old
    /// migration path would otherwise have silently overwritten with
    /// defaults - see EnvironmentMigration.LooksLikeNewShapeMissingSchemaVersion).
    /// Without this, that Environment just does not appear in the list,
    /// with no explanation at all. Recorded as a Recent Tasks entry too
    /// (persists past this one dialog) and as a one-time startup notice -
    /// same ConfirmDialog.ShowNotice this window already uses for the
    /// "import legacy data" prompt in MainWindow_OnContentRendered above.</summary>
    private void ReportQuarantinedEnvironmentsIfAny()
    {
        var quarantined = _vmService.LastQuarantinedFiles;
        if (quarantined.Count == 0) return;

        var fileNames = string.Join(", ", quarantined.Select(Path.GetFileName));
        _vmService.RecordTask("Quarantine", fileNames, false,
            $"{quarantined.Count} Environment configuration file(s) could not be loaded safely and were left untouched on disk, not loaded: {fileNames}. A copy was made alongside each (same name with \".bak\" appended) for diagnosis.");
        ConfirmDialog.ShowNotice(this,
            $"{quarantined.Count} Environment configuration file(s) in the data folder could not be loaded safely, so they were left completely untouched (not loaded, not changed, not deleted):\n\n{fileNames}\n\n" +
            "A diagnostic copy of each (same name with \".bak\" appended) was made alongside the original. See Recent Tasks for this note, and ask for help before editing or deleting either file by hand.",
            "Environment configuration(s) quarantined");
    }

    private void LoadVms()
    {
        _items.Clear();
        // VmService.LoadAll already re-adopts any VM a previous instance of
        // this app (or this one, after a crash) left running - see
        // ARCHITECTURE_AUDIT.md's Critical Risk #1 and
        // VmProcessManager/RiscvEmuProcessManager.TryReattach.
        foreach (var vm in _vmService.LoadAll())
            _items.Add(new VmListItem(vm, _vmService));
        RefreshRunStates();
    }

    private static readonly SolidColorBrush EngineFoundBrush = new(Color.FromRgb(0x3F, 0xB9, 0x50));
    private static readonly SolidColorBrush EngineErrorBrush = new(Color.FromRgb(0xE0, 0xA5, 0x30));
    private static readonly SolidColorBrush EngineNotFoundBrush = new(Color.FromRgb(0x9A, 0x9A, 0x9A));

    /// <summary>Re-queries both engines' own install status (IVmService.
    /// GetEngineStatusesAsync - path found/not found, --version,
    /// architectures, how many Environments use each) and fills in the
    /// Engines page. Called on startup, whenever the Engines node is
    /// selected, and after QemuDirBox/RiscvEmuDirBox actually change -
    /// not cached, since this page's whole point is "what is actually
    /// there right now," the same reason IVmService's own doc comment on
    /// GetEngineStatusesAsync gives for never caching it.</summary>
    private async Task RefreshEnginesPageAsync()
    {
        var statuses = await _vmService.GetEngineStatusesAsync(_settings);
        foreach (var status in statuses)
        {
            var (dot, statusText, versionText, archText, countText) = status.EngineId == "Qemu"
                ? (QemuStatusDot, QemuStatusText, QemuVersionText, QemuArchitecturesText, QemuEnvironmentCountText)
                : (RiscvEmuStatusDot, RiscvEmuStatusText, RiscvEmuVersionText, RiscvEmuArchitecturesText, RiscvEmuEnvironmentCountText);

            dot.Fill = status.Status switch
            {
                EngineStatus.Found => EngineFoundBrush,
                EngineStatus.Error => EngineErrorBrush,
                _ => EngineNotFoundBrush,
            };
            statusText.Text = status.Status switch
            {
                EngineStatus.Found => "Found",
                EngineStatus.Error => "Found, but --version failed",
                _ => "Not found",
            };
            versionText.Text = status.VersionText ?? "-";
            archText.Text = status.SupportedArchitectures.Count > 0 ? string.Join(", ", status.SupportedArchitectures) : "-";
            countText.Text = status.EnvironmentCount.ToString();
        }

        // Only QEMU can actually use WHPX (Platform.Accelerator == "whpx")
        // - riscv-emu has no accelerator choice of its own (always its
        // own interpreter) - so this note lives on QEMU's own card, not
        // duplicated on riscv-emu's or hoisted to the page as a whole.
        QemuWhpxText.Text = WhpxStatus.IsEnabled()
            ? "Enabled - QEMU Environments with Accelerator set to WHPX can use it."
            : "Not available - QEMU Environments with Accelerator set to WHPX will fail to start; use TCG instead.";
    }

    private async void QemuBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select the folder containing qemu-system-*.exe",
            SelectedPath = QemuDirBox.Text,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        QemuDirBox.Text = dialog.SelectedPath;
        await SaveQemuDirAsync();
    }

    private async void QemuDirBox_LostFocus(object sender, RoutedEventArgs e) => await SaveQemuDirAsync();

    private async Task SaveQemuDirAsync()
    {
        var path = QemuDirBox.Text.Trim();
        if (path == _settings.QemuDir) return; // unchanged - avoid a redundant re-query/save on every unrelated LostFocus
        _settings.QemuDir = path;
        _settings.Save();
        await RefreshEnginesPageAsync();
    }

    private async void RiscvEmuBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select the riscv-emu folder (contains riscv-emu.exe and boot\\firmware.bin)",
            SelectedPath = RiscvEmuDirBox.Text,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        RiscvEmuDirBox.Text = dialog.SelectedPath;
        await SaveRiscvEmuDirAsync();
    }

    private async void RiscvEmuDirBox_LostFocus(object sender, RoutedEventArgs e) => await SaveRiscvEmuDirAsync();

    private async Task SaveRiscvEmuDirAsync()
    {
        var path = RiscvEmuDirBox.Text.Trim();
        if (path == _settings.RiscvEmuDir) return;
        _settings.RiscvEmuDir = path;
        _settings.Save();
        await RefreshEnginesPageAsync();
    }

    /// <summary>Host page's own facts (IVmService.GetHostInfo) - cheap
    /// and synchronous (no process spawned, unlike the Engines page), so
    /// this also doubles as part of RefreshSummary's own per-stats-tick
    /// refresh, keeping the running-count/CPU/memory totals live while
    /// the page happens to be open, not just on first navigating to it.</summary>
    private void RefreshHostPage()
    {
        var host = _vmService.GetHostInfo();
        HostOsText.Text = host.OperatingSystem;
        HostCpuText.Text = host.CpuDescription;
        HostMemoryText.Text = host.MemoryDescription;
        HostFreeDiskText.Text = host.FreeDiskSpaceDescription;
        HostWhpxText.Text = host.WhpxEnabled ? "Enabled" : "Not available";
        HostRunningCountText.Text = $"{host.RunningEnvironments} / {host.TotalEnvironments}";
        HostTotalCpuText.Text = $"{host.TotalCpuPercent:0.#}%";
        HostTotalMemoryText.Text = $"{host.TotalMemoryBytes / (1024.0 * 1024):0} MB";
    }

    /// <summary>Storage page's own list (IVmService.GetDiskInventoryAsync)
    /// - re-read every time the Storage node is selected or an action on
    /// this page changes something, not kept continuously live the way
    /// Host/the Environment grid are (nothing here changes on its own
    /// between user actions the way a running VM's CPU% does).</summary>
    private async Task RefreshStoragePageAsync()
    {
        var disks = await _vmService.GetDiskInventoryAsync(_settings);
        DiskList.ItemsSource = disks.Select(d => new DiskListItem(d)).ToList();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => RefreshStarColumnWidths(DiskList)));
        RefreshStorageToolbarState();

        var trashBytes = GetDirectorySizeBytes(AppPaths.TrashDir);
        foreach (var disk in disks)
        {
            var localTrash = Path.Combine(Path.GetDirectoryName(disk.Path) ?? "", ".uhp-trash");
            trashBytes += GetDirectorySizeBytes(localTrash);
        }
        AppTrashSizeText.Text = $"{trashBytes / (1024.0 * 1024):0.#} MB";
        EmptyAppTrashButton.IsEnabled = trashBytes > 0;
    }

    /// <summary>Sums every file under dir, recursively - 0 for a dir that
    /// does not exist yet (AppPaths.TrashDir and every disk's own local
    /// .uhp-trash only ever get created lazily, by RecycleBin.Delete's own
    /// fallback, the first time it is actually needed - most installs have
    /// neither). A file that vanishes mid-scan just does not count, same
    /// as RecycleBin's own GetDirectorySizeBytes this mirrors (kept local
    /// to Desktop rather than exposed from UHP.Core for one UI-only read).</summary>
    private static long GetDirectorySizeBytes(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (Exception) { /* a file that vanished mid-scan just does not count */ }
        }
        return total;
    }

    /// <summary>Every dated subfolder under AppPaths.TrashDir, plus every
    /// disk's own local <folder>\.uhp-trash - the same set
    /// RefreshStoragePageAsync just summed.</summary>
    private IEnumerable<string> AllAppTrashRoots()
    {
        yield return AppPaths.TrashDir;
        foreach (var disk in DiskList.ItemsSource is IEnumerable<DiskListItem> items ? items : Enumerable.Empty<DiskListItem>())
            yield return Path.Combine(Path.GetDirectoryName(disk.Path) ?? "", ".uhp-trash");
    }

    private void OpenAppTrashButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(AppPaths.TrashDir))
        {
            ConfirmDialog.ShowNotice(this, "Nothing has been trashed yet - App trash is only created the first time it is actually needed.", "App trash");
            return;
        }
        try { Process.Start("explorer.exe", $"\"{AppPaths.TrashDir}\""); }
        catch (Exception ex) { ConfirmDialog.ShowNotice(this, $"Could not open folder: {ex.Message}", "Open folder"); }
    }

    /// <summary>Permanently deletes every dated subfolder under every App
    /// trash root - this really is gone outright afterward, no Recycle Bin
    /// for the Recycle Bin's own fallback, which the confirmation below
    /// says explicitly.</summary>
    private async void EmptyAppTrashButton_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = ConfirmDialog.ShowYesNo(this,
            "Permanently delete everything in App trash?\n\nThis cannot be undone - App trash is itself the Recycle Bin's own fallback, so there is nowhere else for these files to go.",
            "Empty App trash");
        if (!confirmed) return;

        foreach (var root in AllAppTrashRoots())
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dated in Directory.EnumerateDirectories(root))
            {
                try { Directory.Delete(dated, recursive: true); }
                catch (Exception) { /* best-effort - a locked file just stays, the next Empty try can clean it up */ }
            }
        }
        await RefreshStoragePageAsync();
    }

    private DiskListItem? SelectedDisk => DiskList.SelectedItem as DiskListItem;

    private void DiskList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshStorageToolbarState();

    private void RefreshStorageToolbarState()
    {
        var disk = SelectedDisk;
        OpenDiskFolderButton.IsEnabled = disk != null;
        RemoveDiskButton.IsEnabled = disk != null && disk.CanRemove;
    }

    private async void CreateDiskButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DisksDir);
        // The first available "disk.qcow2"/"disk-2.qcow2"/... - a real
        // bug otherwise (two different disks created with the same
        // suggested default path, the second silently overwriting the
        // first with no warning at all) - on top of (not instead of)
        // CreateDiskWindow's own refusal to overwrite regardless.
        var suggestedPath = DiskImageService.SuggestUniquePath(AppPaths.DisksDir, "disk", ".qcow2");
        var dialog = new CreateDiskWindow(_settings.QemuDir, suggestedPath, _vmService) { Owner = this };
        // CreateDiskWindow itself registers CreatedPath on success (see
        // its own CreateButton_Click) - every disk made this way is
        // recorded regardless of which entry point opened the dialog,
        // not just the Storage page's own.
        if (dialog.ShowDialog() == true) await RefreshStoragePageAsync();
    }

    private async void AddExistingDiskButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Disk image (*.img;*.raw;*.qcow2)|*.img;*.raw;*.qcow2|All files (*.*)|*.*", FilterIndex = 2 };
        if (dialog.ShowDialog() != true) return;
        await _vmService.RegisterDiskAsync(dialog.FileName);
        await RefreshStoragePageAsync();
    }

    private void OpenDiskFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var disk = SelectedDisk;
        if (disk == null) return;
        // explorer.exe /select highlights the file itself rather than
        // just opening its containing folder - a plain OS-shell action,
        // the same kind of UI-layer-only concern ConsoleWindow's own
        // window already is, nothing for UHP.Core to own.
        try { Process.Start("explorer.exe", $"/select,\"{disk.Path}\""); }
        catch (Exception ex) { ConfirmDialog.ShowNotice(this, $"Could not open folder: {ex.Message}", "Open folder"); }
    }

    /// <summary>Un-registers the disk from the list - never deletes the
    /// actual file (PR #7 feedback: an earlier version of this deleted
    /// an unused disk's file, which is a far more dangerous default than
    /// this page actually needs - Open folder is there for anyone who
    /// genuinely wants to delete it themselves).</summary>
    private async void RemoveDiskButton_Click(object sender, RoutedEventArgs e)
    {
        var disk = SelectedDisk;
        if (disk == null || !disk.CanRemove) return;
        await _vmService.RemoveDiskFromListAsync(disk.Path);
        await RefreshStoragePageAsync();
    }

    /// <summary>Networking page's own list (IVmService.GetNetworkInventory)
    /// - read-only, no toolbar, so unlike Storage this never needs its
    /// own explicit re-read beyond selecting the node (Platform.NetworkMode
    /// cannot change while this page is open - that only happens in the
    /// editor, which always returns to the grid, not this page, on Save).</summary>
    private void RefreshNetworkingPage()
    {
        NetworkList.ItemsSource = _vmService.GetNetworkInventory().Select(n => new NetworkListItem(n)).ToList();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => RefreshStarColumnWidths(NetworkList)));
    }

    /// <summary>Manual test feedback, 2026-12-31: on the user's own real,
    /// long-running instance (never reproduced in isolated testing despite
    /// many attempts - fresh launches, both builds, synthetic and copied
    /// real data, several window-resize orderings), a DataGrid's star (*)
    /// columns came out clamped to each column's own MinWidth, with the
    /// real available width left unused on the right - confirmed via a
    /// read-only PrintWindow capture of that actual window, pixel-matching
    /// every column to its own MinWidth. The exact trigger inside WPF's
    /// star-width distribution was not isolated to a minimal repro, but the
    /// shape of the bug (a width baked in once and never revisited) is a
    /// known class of DataGrid issue - toggling each star column's Width
    /// (0, then back) forces a fresh distribution using whatever width is
    /// actually current, regardless of what went stale. Deferred to Loaded
    /// priority so it runs after the triggering layout pass has actually
    /// completed, not synchronously while Visibility/ItemsSource are still
    /// being set. Applied to all three star-column grids in this window
    /// (NetworkList, DiskList, RecentTasksList) since all three share the
    /// same risk, even though only Networking was actually reported.</summary>
    private static void RefreshStarColumnWidths(DataGrid grid)
    {
        foreach (var column in grid.Columns)
        {
            if (!column.Width.IsStar) continue;
            var width = column.Width;
            column.Width = new DataGridLength(0, DataGridLengthUnitType.Pixel);
            column.Width = width;
        }
    }

    /// <summary>Full, selectable/copyable text for one Storage row - a
    /// tooltip alone cannot be selected or copied (PR #7 feedback).</summary>
    private void DiskList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DiskList.SelectedItem is not DiskListItem disk) return;
        var dialog = new RowDetailWindow("Disk: " + disk.FileName, new[]
        {
            ("Path", disk.Path),
            ("Format", disk.Format),
            ("Virtual size", disk.VirtualSizeText),
            ("Size on disk", disk.ActualSizeText),
            ("Used by", disk.UsedByText),
            ("Exists", disk.ExistsText),
        }) { Owner = this };
        dialog.ShowDialog();
    }

    /// <summary>Same as DiskList_MouseDoubleClick, for one Networking row.</summary>
    private void NetworkList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (NetworkList.SelectedItem is not NetworkListItem net) return;
        var dialog = new RowDetailWindow("Network: " + net.EnvironmentName, new[]
        {
            ("Environment", net.EnvironmentName),
            ("Engine", net.EngineDisplayName),
            ("Mode", net.Mode),
            ("Guest address", net.GuestAddressText),
            ("Gateway", net.GatewayAddressText),
            ("Port forwarding", net.PortForwardsText),
        }) { Owner = this };
        dialog.ShowDialog();
    }

    private VmListItem? SelectedItem => VmList.SelectedItem as VmListItem;

    private void VmGridFilter(object sender, FilterEventArgs e)
    {
        var text = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) { e.Accepted = true; return; }
        var vi = (VmListItem)e.Item;
        e.Accepted = vi.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                  || vi.Kind.Contains(text, StringComparison.OrdinalIgnoreCase)
                  || vi.Architecture.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _vmGridSource.View.Refresh();

    private void VmList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshToolbarState();

    /// <summary>Opens the VM's own detail page - previously opened Edit
    /// (and only while stopped), which conflated "I want to look at this
    /// VM" with "I want to change its configuration". Edit is still one
    /// click away (its own button, in the grid toolbar and on the detail
    /// page itself) for whoever actually wants that.</summary>
    private void VmList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        OpenDetailPageFor(item);
    }

    /// <summary>Selects this VM's own node under "Virtual Machines" in the
    /// Navigator tree, which is what actually opens its detail page (see
    /// NavigatorTree_SelectedItemChanged) - the one mechanism both the
    /// table's own double-click and the Console button (when no detail
    /// page is open yet for this VM) use to get there, so Power On never
    /// needs to pick between "open a separate window" and "there's already
    /// a tab showing this" - there's only ever the one tab. Requires the
    /// TreeViewItem's own container to already exist - true in practice,
    /// since VirtualMachinesNode is IsExpanded="True" by default, but not
    /// guaranteed if it were ever collapsed by hand; does nothing in that
    /// case rather than throwing.</summary>
    private void OpenDetailPageFor(VmListItem item)
    {
        if (VirtualMachinesNode.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem container)
            container.IsSelected = true;
    }

    // Set by VmList_PreviewMouseRightButtonDown (which runs first) and read
    // by VmList_ContextMenuOpening (which runs right after, before the
    // menu is actually shown) - WPF's DataGrid does not select a row on
    // right-click the way a left-click does, so without this a right-click
    // on a row other than the currently-selected one would open a menu
    // whose Power On/Shut Down/.../Delete all still act on whatever was
    // selected before, not the row the user just right-clicked.
    private bool _rightClickHitRow;

    private void VmList_PreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        _rightClickHitRow = row != null;
        if (row?.Item is VmListItem item) VmList.SelectedItem = item;
    }

    private void VmList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Right-clicking empty space below the last row only offers
        // Create VM - Power On/Shut Down/Force Stop/Console/Edit/Delete
        // all need a specific VM, which nothing under the cursor there is.
        var showVmActions = _rightClickHitRow;
        CtxSeparator1.Visibility = CtxStartItem.Visibility = CtxStopItem.Visibility = CtxForceStopItem.Visibility =
            CtxConsoleItem.Visibility = CtxSeparator2.Visibility = CtxEditItem.Visibility = CtxDeleteItem.Visibility =
            showVmActions ? Visibility.Visible : Visibility.Collapsed;
        // Same condition as the General card's own ResetUefiVariablesButton
        // (VmListItem.HasUefiProfile) - not every Environment has UEFI
        // variables to reset.
        CtxResetUefiItem.Visibility = showVmActions && SelectedItem?.HasUefiProfile == true
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshToolbarState();
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null && node is not T) node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        return node as T;
    }

    private async void NewButton_Click(object sender, RoutedEventArgs e)
    {
        var kindDialog = new NewEnvironmentTypeWindow(_settings.UiMode == UiMode.Classic) { Owner = this };
        if (kindDialog.ShowDialog() != true) return;

        // Missing/unfound engine (vision/ROADMAP-1.0.md goal 5): warn
        // right away, but non-blocking - the chosen template's own engine
        // not being installed yet doesn't stop the user from configuring
        // this Environment now and fixing the engine install before the
        // first Power On, which is where EngineStatus.NotFound is
        // checked again, this time blocking (see StartButton_Click).
        var engineStatuses = await _vmService.GetEngineStatusesAsync(_settings);
        var newEngineStatus = engineStatuses.FirstOrDefault(s => s.EngineId == kindDialog.SelectedEngineId);
        if (newEngineStatus?.Status == EngineStatus.NotFound)
        {
            ConfirmDialog.ShowNotice(this,
                $"{newEngineStatus.DisplayName} was not found at \"{newEngineStatus.Path}\". " +
                $"You can still configure this Environment, but it won't Power On until {newEngineStatus.DisplayName} is installed there, " +
                "or its path is changed on the Engines page (switch to Development mode from the gear icon -> Settings first if Engines isn't shown in the navigator).",
                "Engine not found");
        }

        var vm = _vmService.CreateDraft(kindDialog.SelectedEngineId);
        vm.EditorKind = kindDialog.SelectedEditorKind;
        // The card's own display text ("Operating system", not a
        // WorkloadKind/EditorKind enum name) - avoids every new draft
        // defaulting to the same already-taken "New Environment"
        // (EnvironmentConfig's own class default) the moment a second one
        // is ever created, and groups suggestions by which card actually
        // created them ("Operating system 2", not "New Environment 2").
        vm.Name = _vmService.SuggestEnvironmentName(kindDialog.SuggestedBaseName);
        if (kindDialog.IsBareMetal)
        {
            // The "Bare-metal / embedded" card's own defaults - every
            // other field stays whatever CreateDraft already gives
            // riscv-emu (e.g. Platform.MemoryMB = 512). Kind is what
            // actually switches EnvironmentEditWindow over to the bare-
            // metal subset of fields (see GetConfigSchema's own
            // VisibleWhen/RequiredWhen); network defaults off - a bare
            // ELF this project ships an example of has no driver stack
            // to ever use virtio-net anyway, and leaving it on would
            // just be one more thing to explain was never doing anything.
            vm.Workload.Kind = WorkloadKind.BareMetalElf;
            vm.Platform.NetworkMode = "none";
            vm.Debug.GdbEnabled = true;
            vm.Debug.EnterSends = "LF";
        }
        else if (kindDialog.IsUefiDevelopment)
        {
            // The "UEFI development" card's own defaults (phase 1 PR 3,
            // vision/FEATURE-AUDIT.md item 5) - the whole combination a
            // UEFI application actually needs, not just the workload-type
            // radio: Architecture/MachineType are what
            // VmProcessManager.ValidateUefiCompatibility requires together
            // with OVMF, and UefiProfile is set directly here (rather than
            // left for WriteTo's own "automatic" resolution to fill in on
            // first Save) purely so the Developer editor already shows
            // "OVMF" the moment it opens, instead of blank until Save.
            // ManualOverride stays false - this is the automatic case
            // ResolveEffectiveFirmware already resolves to exactly this
            // profile for a UefiApplication workload, same as Save would
            // produce; EfiAppPath is left blank (falls back to a real
            // UEFI Shell, same as every other UEFI Environment with none
            // configured - see PrepareUefiState's own remarks), and
            // UefiCodePath/UefiVarsTemplatePath are filled in by WriteTo's
            // existing OvmfLocator.FindDefault call on first Save, not here.
            vm.Workload.Kind = WorkloadKind.UefiApplication;
            vm.Platform.Architecture = "x86_64";
            vm.Platform.MachineType = "q35";
            vm.Firmware.UefiProfile = "OVMF";
            // User-reported (2026-12-29, PR 3's own manual test): without
            // this, Debug.Display stayed at CreateDraft's own "gtk"
            // default, so command preview showed a separate QEMU window
            // instead of this app's own serial console - every existing
            // real UEFI Environment (created by hand, workload-type radio
            // switched after the fact) already uses "console" instead.
            // The Kernel/bootloader and Bare-metal cards need no
            // equivalent fix: both are riscv-emu, whose
            // RiscvEmuProcessManager.GetConsoleAvailability never reads
            // Debug.Display at all - riscv-emu has no separate-window
            // concept to default into regardless of this field's value.
            vm.Debug.Display = "console";
        }

        // No second, separate "configure before it exists" dialog any more
        // (EnvironmentEditWindow, removed in UX-2 PR 4 item 5) - its
        // Settings tab (the same Classic/Developer editor Edit uses)
        // opens immediately so filling it in still feels like one
        // continuous action. Not actually saved yet, though (user-
        // reported 2026-12-18: picking a card used to write a file right
        // away, so Cancel/navigating away without ever saving still left
        // a stray Environment behind) - IsNewUnsaved makes
        // ConfirmLeavingDirtySettings's own Discard case remove this item
        // outright instead of rebuilding its Settings tab, and
        // TryApplySettingsEditor's first successful Save is what actually
        // calls IVmService.Save and records the "created" task for the
        // first time.
        var newItem = new VmListItem(vm, _vmService) { IsNewUnsaved = true };
        _items.Add(newItem);
        RefreshSummary();

        // VirtualMachinesNode.UpdateLayout() forces its new TreeViewItem
        // container to actually exist before OpenDetailPageFor looks for
        // it - every other OpenDetailPageFor caller triggers from a click
        // on an already-rendered row, so its container is already there;
        // this is the one caller where the item was only just added.
        VirtualMachinesNode.IsExpanded = true;
        VirtualMachinesNode.UpdateLayout();
        OpenDetailPageFor(newItem);
        SettingsTabItem.IsSelected = true;
        // Deliberately NOT forced dirty here (an earlier version of this
        // fix did exactly that) - WireSettingsDirtyTracking's own real
        // TextChanged/SelectionChanged/Checked handlers are what mark it,
        // same as for an existing Environment, so a draft nobody has
        // actually touched yet stays "not dirty." That matters: leaving
        // (or Cancelling) an untouched new draft is supposed to discard it
        // silently, with no Save/Discard/Cancel prompt at all - only a
        // draft someone has actually typed into needs that decision (see
        // NavigatorTree_SelectedItemChanged's and SettingsCancelButton_
        // Click's own remarks).
    }

    /// <summary>Opens this VM's Settings tab (the same Classic/Developer
    /// editor New Environment now uses too, see NewButton_Click) instead
    /// of the old EnvironmentEditWindow modal - UX-2 PR 4 item 5. No
    /// longer gated on "not running"/"not newer-schema" here: the tab
    /// itself shows current settings read-only with an explanatory banner
    /// for either case (RefreshSettingsReadOnlyState) rather than refusing
    /// to even look, which is why RefreshToolbarState enables this
    /// whenever something is selected, full stop.</summary>
    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        OpenDetailPageFor(item);
        SettingsTabItem.IsSelected = true;
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        if (_vmService.IsRunning(item.Config))
        {
            _vmService.RecordTask("Delete Environment", item.Config.Name, false, "Stop the Environment before deleting it.");
            return;
        }

        var confirmed = ConfirmDialog.ShowYesNo(this, $"Delete '{item.Config.Name}'? This removes its configuration, not any disk image.",
            "Delete Environment");
        if (!confirmed) return;

        _vmService.Delete(item.Config);
        _items.Remove(item);
        RefreshSummary();
        _vmService.RecordTask("Delete Environment", item.Config.Name, true, $"Deleted Environment '{item.Config.Name}'.");
    }

    /// <summary>"Reset UEFI variables" (General card, roadmap item 4) -
    /// only offered while stopped (VmService.ResetUefiVariables refuses
    /// otherwise too - this is the UI's own earlier, friendlier check,
    /// not the only one) and only after an explicit confirmation: this
    /// deletes the Environment's own NVRAM file outright, and whatever
    /// boot order/Secure Boot keys/other state OVMF itself had written
    /// into it is gone the moment the next Start copies a fresh one from
    /// the vars template again.</summary>
    private void ResetUefiVariablesButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        if (_vmService.IsRunning(item.Config))
        {
            _vmService.RecordTask("Reset UEFI variables", item.Config.Name, false, "Stop the Environment before resetting its UEFI variables.");
            return;
        }

        var confirmed = ConfirmDialog.ShowYesNo(this,
            $"Reset UEFI variables for '{item.Config.Name}'? This discards whatever OVMF itself has stored (boot order, Secure Boot keys, ...) - the next start copies a fresh copy from the vars template again.",
            "Reset UEFI variables");
        if (!confirmed) return;

        var message = _vmService.ResetUefiVariables(item.Config);
        _vmService.RecordTask("Reset UEFI variables", item.Config.Name, true, message);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;

        // Missing/unfound engine (vision/ROADMAP-1.0.md goal 5): blocks
        // here, before StartAsync even tries - checked proactively
        // instead of just letting StartAsync's own "No qemu-system-...
        // found" StartResult surface silently into Recent Tasks only
        // (which a newcomer has no reason to look at), in both UiModes.
        var engineStatuses = await _vmService.GetEngineStatusesAsync(_settings);
        var engineStatus = engineStatuses.FirstOrDefault(s => s.EngineId == item.Config.EngineId);
        if (engineStatus?.Status == EngineStatus.NotFound)
        {
            ConfirmDialog.ShowNotice(this,
                $"{engineStatus.DisplayName} was not found at \"{engineStatus.Path}\". " +
                $"Install it there, or change its path on the Engines page (switch to Development mode from the gear icon -> Settings first if Engines isn't shown in the navigator).",
                "Engine not found");
            return;
        }

        // StartAsync claims VmService's own per-VM "action in progress"
        // guard synchronously, before its first await - by the time this
        // line returns a Task to await, IsActionInProgress is already
        // true, so refreshing the toolbar right here (not only after the
        // await completes) is what actually disables the button for the
        // duration of the call, closing the double-click race a disabled-
        // only-after-the-fact button would not. StartAsync already records
        // its own "Power On" task (Running the instant it begins, via
        // TasksChanged - no separate "Starting..." line needed here any
        // more) and completes it with the real result below.
        var startTask = _vmService.StartAsync(item.Config, _settings);
        RefreshToolbarState();
        var startResult = await startTask;

        // Manual test feedback, 2026-12-31: a Power On refused by
        // VmService (e.g. #67's own port-forward collision/trial-bind
        // block) used to show nothing at all here - Recent Tasks was the
        // only place it ever surfaced, and this handler never looked
        // there itself. A clear dialog for any refusal, not just the
        // engine-not-found pre-check above, matches what #67's own
        // agreed design actually asked for ("zrozumiteľná správa").
        if (startResult.Outcome == StartOutcome.Failed)
        {
            ConfirmDialog.ShowNotice(this, startResult.Message, "Power On failed");
        }

        // Never auto-opens a console window - the Console button/context-
        // menu item is the one way to reach it from the list (opens the
        // detail page with the Console tab selected, see ConsoleButton_Click);
        // the detail page's own Console tab, when already open, already
        // picks up the fresh run's output on its own regardless of which
        // tab is active. Power On used to pop a separate ConsoleWindow here
        // when no detail page was open yet for this VM - removed so Power
        // On always behaves the same way no matter which part of the UI it
        // was clicked from.
        RefreshRunStates();
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;

        var shutdownTask = _vmService.ShutdownAsync(item.Config, _settings);
        RefreshToolbarState(); // see StartButton_Click's own remarks
        var result = await shutdownTask;
        RefreshRunStates();

        // Point 3: a timed-out graceful shutdown offers Force Stop - it
        // never happens on its own. Only riscv-emu's own leg can set
        // TimedOut (see ShutdownAsync's own remarks), and only while the
        // VM the user is looking at is still the same one this result is
        // actually about - SelectedItem could have changed during the
        // (up to RiscvShutdownTimeoutSeconds-long) wait.
        if (result.TimedOut && SelectedItem == item)
        {
            var offerForceStop = ConfirmDialog.ShowYesNo(this,
                $"'{item.Config.Name}' did not shut down within the configured timeout.\n\nForce-terminate it now? This is equivalent to pulling the power cord.",
                "Shut Down timed out");
            if (offerForceStop)
            {
                _vmService.ForceStop(item.Config);
                RefreshRunStates();
            }
        }
    }

    private void ForceStopButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;

        var confirmed = ConfirmDialog.ShowYesNo(this, $"Force-terminate '{item.Config.Name}'? This is equivalent to pulling the power cord.",
            "Force Stop");
        if (!confirmed) return;

        _vmService.ForceStop(item.Config);
        RefreshRunStates();
    }

    private void ConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;

        var (kind, detail) = _vmService.GetConsoleAvailability(item.Config);
        switch (kind)
        {
            case ConsoleAvailability.NotRunning:
                return;
            case ConsoleAvailability.Stream:
                // Opens the detail page (same mechanism as double-clicking
                // the row) and selects its Console tab, instead of popping
                // a separate ConsoleWindow - the one predictable place a
                // console ends up, whether reached from here or from Power
                // On's own detail page. ConsolePopOutButton (on the
                // Console tab itself) is still the one deliberate way to
                // get a second, separate window.
                OpenDetailPageFor(item);
                ConsoleTabItem.IsSelected = true;
                break;
            case ConsoleAvailability.Vnc:
                _vmService.RecordTask("Console", item.Config.Name, detail != null,
                    detail != null ? $"VNC at {detail} - connect with any VNC client." : "VNC endpoint not available.");
                break;
            case ConsoleAvailability.ExternalWindow:
                _vmService.RecordTask("Console", item.Config.Name, false,
                    "Display is gtk/sdl - it shows its own window, not a console here. Edit the Environment and set Display to 'console' to change that.");
                break;
        }
    }

    private void GdbCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item?.GdbAttachCommand is not { } command) return;
        System.Windows.Clipboard.SetText(command);
    }

    /// <summary>v1.0 roadmap item 3 (#67) - the Summary tab's own Port
    /// forwarding card, one "Copy" button per row. DataContext on a
    /// Button inside an ItemsControl's own DataTemplate is the bound
    /// item itself (one of Hardware.PortForwardSummaries' own strings),
    /// not SelectedItem - same reasoning as every other per-row button
    /// in a templated list.</summary>
    private void CopyPortForwardSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is string summary) System.Windows.Clipboard.SetText(summary);
    }

    /// <summary>Opens this VM's own engine diagnostic log (EngineLogService)
    /// directly in notepad.exe - not UseShellExecute's own .log
    /// association, confirmed directly to pop Windows' "How do you want to
    /// open this file?" picker on a machine with no such association
    /// (this machine's own), which is a dead end for a log a person just
    /// wants to glance at. notepad.exe ships with every supported Windows
    /// version, so this is a safe fixed choice, not a format assumption -
    /// the file is always plain UTF-8 text (EngineLogService.AppendLine).
    /// The file may not exist yet (never started, or started but nothing
    /// has been written to it yet) - told, not silently ignored, same as
    /// every other "Could not open" notice in this file.</summary>
    private void OpenEngineLogButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        var path = _vmService.GetEngineLogPath(item.Config.Id);
        if (!File.Exists(path))
        {
            ConfirmDialog.ShowNotice(this, "This Environment has not written to its own engine log yet.", "Open engine log");
            return;
        }
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ConfirmDialog.ShowNotice(this, $"Could not open log: {ex.Message}", "Open engine log"); }
    }

    /// <summary>Explorer with the log file itself highlighted (same
    /// /select pattern as OpenDiskFolderButton_Click) - the escape hatch
    /// for anything notepad.exe's own fixed choice above does not cover
    /// (a different editor, checking the sibling .log.old rotation file,
    /// copying the path). Same "not written yet" guard as the Open button
    /// - nothing to show in a folder for a log that was never created.</summary>
    private void ShowEngineLogInFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        var path = _vmService.GetEngineLogPath(item.Config.Id);
        if (!File.Exists(path))
        {
            ConfirmDialog.ShowNotice(this, "This Environment has not written to its own engine log yet.", "Show in folder");
            return;
        }
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception ex) { ConfirmDialog.ShowNotice(this, $"Could not open folder: {ex.Message}", "Show in folder"); }
    }

    /// <summary>Whole-buffer copy of whatever the Console tab currently
    /// shows - live buffer while Running, last-run output while Stopped.
    /// No selection tracking (consistent with the mockup's own Copy button,
    /// which has no visible selection state either) - this is new, there
    /// is no existing Copy mechanism anywhere else in the app to match.</summary>
    private void ConsoleCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        var text = _vmService.IsRunning(item.Config)
            ? _vmService.GetConsoleBuffer(item.Config.Id)
            : _vmService.GetLastRunInfo(item.Config)?.Output ?? "";
        if (text.Length > 0) System.Windows.Clipboard.SetText(text);
    }

    /// <summary>Clears only the on-screen xterm display - never touches
    /// LastRunStore's own persisted file (TerminalControl.Clear only ever
    /// talks to the WebView2/JS side). Reselecting this VM (or switching
    /// away and back) still redraws the same last-run output from disk,
    /// exactly as before Clear was clicked.</summary>
    private void ConsoleClearButton_Click(object sender, RoutedEventArgs e) => DetailConsoleTerminal.Clear();

    /// <summary>Same idempotent path the list page's own Console button
    /// uses - a second, independent TerminalControl/ConsoleWindow instance
    /// fed from the same IVmService, coexisting with DetailConsoleTerminal
    /// exactly like today's list-view Console button already coexists
    /// with the old preview.</summary>
    private void ConsolePopOutButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        OpenConsoleWindow(item.Config);
    }

    /// <summary>Idempotent: if a console for this VM is already open,
    /// activates it instead of opening a second one. _consoleWindows alone
    /// (a plain WPF dictionary, check-then-assign on the UI thread) should
    /// already guarantee that by itself - TryBeginConsoleSession is a real
    /// second, Core-level guard underneath it, not a cosmetic one; see
    /// VmService's own remarks for why it exists regardless.</summary>
    private void OpenConsoleWindow(EnvironmentConfig vm)
    {
        if (_consoleWindows.TryGetValue(vm.Id, out var existing))
        {
            existing.Activate();
            return;
        }
        if (!_vmService.TryBeginConsoleSession(vm.Id)) return; // a session is already claimed for this vmId elsewhere - do nothing rather than open a second window

        var window = new ConsoleWindow(vm, _vmService) { Owner = this };
        _consoleWindows[vm.Id] = window;
        window.Closed += (_, _) =>
        {
            _consoleWindows.Remove(vm.Id);
            _vmService.EndConsoleSession(vm.Id);
        };
        window.Show();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings.RiscvShutdownTimeoutSeconds, _settings.UiMode ?? UiMode.Classic) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _settings.RiscvShutdownTimeoutSeconds = dialog.RiscvShutdownTimeoutSeconds;
            _settings.UiMode = dialog.SelectedUiMode;
            _settings.Save();
            ApplyUiMode();
        }
    }

    /// <summary>Navigator-wide half of UiMode (phase 1 PR 4,
    /// vision/ROADMAP-1.0.md goal 5) - Networking/Engines stay hidden in
    /// Classic mode (both are advanced/engine-specific, per
    /// FEATURE-AUDIT.md), regardless of which Environment, if any, is
    /// currently selected. Called once at startup (after _settings loads)
    /// and again whenever the gear-icon Settings window saves a changed
    /// mode - never needs the app restarted to take effect.</summary>
    private void ApplyUiMode()
    {
        var hideAdvancedNav = _settings.UiMode == UiMode.Classic;
        NetworkingNode.Visibility = hideAdvancedNav ? Visibility.Collapsed : Visibility.Visible;
        EnginesNode.Visibility = hideAdvancedNav ? Visibility.Collapsed : Visibility.Visible;
        ApplyUiModeToDetailPage(_detailVmId != null ? _items.FirstOrDefault(i => i.Config.Id == _detailVmId) : null);
    }

    /// <summary>Per-Environment half of UiMode - unlike the Navigator
    /// nodes above, this depends on the selected VM's own EditorKind too
    /// (see UiModeRules.HidesAdvancedDetailsFor's own remarks: a
    /// Developer-kind Environment keeps its full detail page, Monitor/GDB
    /// tab included, in Classic UiMode). Called from
    /// NavigatorTree_SelectedItemChanged (a different VM, or none,
    /// selected) and from ApplyUiMode above (the mode itself just
    /// changed, for whichever VM is currently shown).</summary>
    private void ApplyUiModeToDetailPage(VmListItem? vm)
    {
        var hideAdvanced = vm != null && UiModeRules.HidesAdvancedDetailsFor(_settings.UiMode, vm.Config.EditorKind);
        ConfigFileLabel.Visibility = hideAdvanced ? Visibility.Collapsed : Visibility.Visible;
        ConfigFileValue.Visibility = hideAdvanced ? Visibility.Collapsed : Visibility.Visible;
        MonitorTabItem.Visibility = hideAdvanced ? Visibility.Collapsed : Visibility.Visible;
        // A collapsed TabItem does not auto-reselect another one - left
        // alone, Monitor would stay the WPF-selected tab (just with no
        // visible header to click back from) if the user was already on
        // it when this VM's own EditorKind/UiMode combination hides it.
        if (hideAdvanced && MonitorTabItem.IsSelected) SummaryTabItem.IsSelected = true;
    }

    private void RefreshRunStates()
    {
        foreach (var item in _items)
        {
            item.State = _vmService.GetState(item.Config);
            if (!item.IsRunning) item.ClearResourceUsage();
        }
        RefreshSummary();
        RefreshToolbarState();
        RefreshConsoleTab();
    }

    private void RefreshSummary()
    {
        // The navigator card this used to live in is gone (Phase 1 fix) -
        // the VM count moves to a small badge on the node itself, and the
        // running/total summary moves to the Host page's own "Running /
        // Total" tile (RefreshHostPage) - no longer duplicated here as a
        // second, separate line above it (PR #7 feedback).
        VmCountBadge.Text = _items.Count.ToString();
        RefreshHostPage();
    }

    /// <summary>Toolbar buttons (and their context-menu mirrors) enable or
    /// disable from the current selection, its run state, and whether an
    /// action is already in flight for it - instead of a click producing a
    /// "Select a VM first" message, or a double-click running Power On/
    /// Shut Down/Force Stop/Delete twice concurrently. Call after any
    /// change to any of those three (selection, a VM's Running/Stopped
    /// state, or VmService.IsActionInProgress). Console is deliberately
    /// not gated on "busy" - opening/activating it is instantaneous and has
    /// its own, separate idempotency guard (see OpenConsoleWindow).</summary>
    private void RefreshToolbarState()
    {
        var item = SelectedItem;
        var running = item != null && _vmService.IsRunning(item.Config);
        var busy = item != null && _vmService.IsActionInProgress(item.Config.Id);
        var selected = item != null;

        // Workload.SupportsGracefulShutdown is false for a bare-metal ELF
        // on either engine - there is no OS/shell to type
        // Workload.ShutdownCommand into (riscv-emu) and no ACPI handler
        // to react to a QMP power button event either (QEMU), so "Shut
        // Down" would just silently do nothing; Force Stop is the only
        // real way to stop one.
        var canShutDownGracefully = item != null && item.Config.Workload.SupportsGracefulShutdown;
        StartButton.IsEnabled = CtxStartItem.IsEnabled = DetailStartButton.IsEnabled = selected && !running && !busy;
        StopButton.IsEnabled = CtxStopItem.IsEnabled = DetailStopButton.IsEnabled = selected && running && !busy && canShutDownGracefully;
        ForceStopButton.IsEnabled = CtxForceStopItem.IsEnabled = DetailForceStopButton.IsEnabled = selected && running && !busy;

        // Explains Shut Down's own disabled state specifically for the
        // reason above (no graceful shutdown for this workload) - not
        // shown for every other reason it could also be disabled (nothing
        // selected, not running, busy), since those are already obvious
        // from the rest of the UI.
        var noGracefulShutdownTip = selected && !canShutDownGracefully
            ? "This workload has no graceful shutdown - use Force Stop."
            : null;
        StopButton.ToolTip = CtxStopItem.ToolTip = DetailStopButton.ToolTip = noGracefulShutdownTip;
        // DetailConsoleButton no longer exists - Console is its own tab,
        // not a header button, on the detail page (see VmDetailPage in
        // MainWindow.xaml). The list page's own ConsoleButton is unrelated.
        ConsoleButton.IsEnabled = CtxConsoleItem.IsEnabled = selected && running;
        // Unlike Start/Stop/Delete, Edit now only opens the Settings tab
        // (UX-2 PR 4 item 5) - viewing current settings is always fine, so
        // this no longer gates on running/busy the way the old
        // EnvironmentEditWindow-opening version did. The tab itself still
        // shows everything read-only with a banner while running or newer-
        // schema (RefreshSettingsReadOnlyState) - that is where "can't
        // actually change this right now" is enforced.
        EditButton.IsEnabled = CtxEditItem.IsEnabled = DetailEditButton.IsEnabled = selected;
        DeleteButton.IsEnabled = CtxDeleteItem.IsEnabled = DetailDeleteButton.IsEnabled = selected && !running && !busy;
        if (item != null && item.Config.Id == _settingsHostedVmId) RefreshSettingsReadOnlyState(item);
        // ResetUefiVariablesButton_Click already refuses while running
        // (records a failed task instead) - this is the same "disable,
        // don't just silently no-op" treatment every other action here
        // already gets, now on both the General card's own button and
        // the context-menu item (ResetUefiVariablesButton_Click reads
        // SelectedItem, not sender, so it works unchanged from either).
        ResetUefiVariablesButton.IsEnabled = CtxResetUefiItem.IsEnabled = selected && !running && !busy;
        // Same "explain the disabled state" treatment Shut Down's own
        // ToolTip already got (#38) - both controls already have
        // ToolTipService.ShowOnDisabled="True" set in XAML.
        var resetUefiTip = selected && running ? "Stop the Environment before resetting its UEFI variables." : null;
        ResetUefiVariablesButton.ToolTip = CtxResetUefiItem.ToolTip = resetUefiTip;
    }

    /// <summary>Applies one VmService.StatsReceived push to the matching
    /// VmListItem - CPU%/memory/uptime/guest detail for either engine, plus
    /// MIPS/instruction count when the push came with a riscv-emu sample
    /// (see VmStats's own remarks on why that is not every single tick).
    /// Already marshaled onto the UI thread by the caller.</summary>
    private void ApplyStats(string vmId, VmStats stats)
    {
        var item = _items.FirstOrDefault(i => i.Config.Id == vmId);
        if (item == null) return;
        item.CpuPercent = stats.CpuPercent;
        item.MemoryBytes = stats.MemoryBytes;
        item.Uptime = stats.Uptime;
        item.GuestDetail = stats.GuestDetail;
        item.Mips = stats.Mips;
        item.Instructions = stats.Instructions;
        item.IsWaitingForDebugger = stats.IsWaitingForDebugger;

        // Live update for the detail page's own Performance graph, but
        // only while it is actually showing this specific VM - redrawing
        // a graph nobody can see on every ~2s tick for every VM would
        // just be wasted work. The console preview needs no equivalent
        // call here - ConsolePreviewTerminal streams live on its own via
        // OutputReceived once Attach wires it, independent of this timer.
        if (vmId == _detailVmId)
        {
            RedrawCpuHistory(vmId);
            // GDB status (attach/detach while running) never flips
            // RiscvEmuRunState, so RefreshRunStates' own StateChanged
            // trigger never sees it - this tick is the only thing that
            // keeps the Console tab's GDB status banner (RefreshConsoleTab's
            // own GetGdbStatusText read) live during a run.
            RefreshConsoleTab();
        }
    }

    // Which VM (if any) the detail page is currently showing - set by
    // NavigatorTree_SelectedItemChanged, read by ApplyStats above to
    // decide whether a live update needs the Performance graph/Console
    // preview redrawn right now.
    private string? _detailVmId;

    // Whether _detailVmId was running the last time RefreshConsoleTab
    // looked - so it can tell a real Stopped->Running transition (which
    // needs the terminal's own on-screen buffer cleared once) apart from
    // being called again while nothing changed (StateChanged/ProcessExited
    // fire once per real transition, but RefreshConsoleTab is also called
    // from NavigatorTree_SelectedItemChanged, where DetailConsoleTerminal's
    // own Attach already clears unconditionally - this flag must not also
    // clear a second time there). Set directly (not via this same clearing
    // logic) whenever the selected VM itself changes.
    private bool _detailTerminalWasRunning;

    /// <summary>Keeps the Console tab's own toolbar text/banner/ReadOnly
    /// state in sync with whatever VM the detail page is currently
    /// showing - called after every state-affecting event (selection
    /// change, StateChanged, ProcessExited), not just once. See
    /// _detailTerminalWasRunning's own remarks for why a real
    /// Stopped->Running transition also clears the terminal's own
    /// on-screen buffer here, once, rather than every call.</summary>
    private void RefreshConsoleTab()
    {
        if (_detailVmId == null) return;
        var item = _items.FirstOrDefault(i => i.Config.Id == _detailVmId);
        if (item == null) return;

        var running = _vmService.IsRunning(item.Config);
        if (running && !_detailTerminalWasRunning) DetailConsoleTerminal.Clear();
        _detailTerminalWasRunning = running;
        DetailConsoleTerminal.SetReadOnly(!running);

        var lastRun = _vmService.GetLastRunInfo(item.Config);
        ConsoleLastRunText.Text = BuildLastRunText(lastRun);
        ConsoleLastRunText.Visibility = !running && lastRun != null ? Visibility.Visible : Visibility.Collapsed;

        // GDB status (2026-12-28, #52): while running, this banner also
        // doubles as the one place riscv-emu's own GDB stub state is shown -
        // see RiscvEmuProcessManager.ReadStderrAsync's own remarks for why
        // that state is never written into DetailConsoleTerminal's own
        // buffer directly (it used to be, and raced with the guest's own
        // UART output there).
        var gdbStatusText = running ? _vmService.GetGdbStatusText(item.Config) : null;
        ConsoleBannerBorder.Visibility = running && gdbStatusText == null ? Visibility.Collapsed : Visibility.Visible;
        ConsoleBannerText.Text = running ? gdbStatusText ?? "" : lastRun != null
            ? "Stopped - showing the output of the last run (read-only). Power On starts a new run and opens here automatically."
            : "Stopped - never run yet.";
    }

    /// <summary>"Last run {time} - ran {duration} - exit code {code}", or
    /// the StartedAt-less variant ("Last run: unknown start") for a VM this
    /// VmService instance never saw start (reattached already-running, or
    /// the app restarted mid-run) - see LastRunInfo's own remarks. Never
    /// guesses or backfills a start time.</summary>
    private static string BuildLastRunText(LastRunInfo? info)
    {
        if (info == null) return "";
        var exitCodeText = info.ExitCode is { } code ? $"exit code {code}" : "exit code unknown";
        if (info.StartedAt is not { } startedAt) return $"Last run: unknown start · {exitCodeText}";
        var started = startedAt.ToLocalTime().ToString("HH:mm:ss");
        var duration = info.CompletedAt - startedAt;
        return $"Last run {started} · ran {FormatRunDuration(duration)} · {exitCodeText}";
    }

    private static string FormatRunDuration(TimeSpan duration)
    {
        if (duration.TotalMinutes < 1) return $"{Math.Max(duration.TotalSeconds, 0):0.#} s";
        if (duration.TotalHours < 1) return $"{duration.Minutes}m {duration.Seconds}s";
        return $"{(int)duration.TotalHours}h {duration.Minutes}m";
    }

    private void RedrawCpuHistory(string vmId)
    {
        var history = _vmService.GetCpuHistory(vmId);
        var width = CpuHistoryCanvas.ActualWidth;
        var height = CpuHistoryCanvas.ActualHeight;
        if (width <= 0 || height <= 0 || history.Count < 2)
        {
            CpuHistoryLine.Points = new PointCollection();
            CpuHistoryMaxLabel.Text = "-";
            CpuHistoryStartLabel.Text = "";
            CpuHistoryEndLabel.Text = "";
            return;
        }
        var minTime = history[0].TimestampUtc;
        var maxTime = history[^1].TimestampUtc;
        var spanSeconds = (maxTime - minTime).TotalSeconds;
        // The Y-axis top is the actual peak of this sample set, not a
        // fixed 100% - floored at 1% so a VM sitting at ~0% the whole
        // time still gets a sane, non-zero scale instead of a
        // divide-by-zero flat line. Clamped to 100 at the high end:
        // CpuPercent is already per-core-normalized (see VmListItem's
        // own remarks), so a genuine excursion above 100% is not
        // expected, and a transient spike should not alone decide the
        // whole axis if it ever does happen.
        var maxCpu = Math.Clamp(history.Max(s => s.CpuPercent), 1.0, 100.0);
        var points = new PointCollection(history.Count);
        foreach (var sample in history)
        {
            var x = spanSeconds > 0 ? (sample.TimestampUtc - minTime).TotalSeconds / spanSeconds * width : width;
            var clampedCpu = Math.Clamp(sample.CpuPercent, 0, maxCpu);
            var y = height - clampedCpu / maxCpu * height;
            points.Add(new Point(x, y));
        }
        CpuHistoryLine.Points = points;
        CpuHistoryMaxLabel.Text = $"{maxCpu:0.#}%";
        CpuHistoryStartLabel.Text = minTime.ToLocalTime().ToString("HH:mm:ss");
        CpuHistoryEndLabel.Text = maxTime.ToLocalTime().ToString("HH:mm:ss");
    }

    /// <summary>Covers the one gap RedrawCpuHistory's own call sites
    /// cannot: the very first time CpuHistoryCanvas is laid out, its
    /// ActualWidth/Height are still 0 at the moment the detail page's
    /// own selection-changed handler calls RedrawCpuHistory, so that
    /// call draws nothing. Once a real size arrives, redraw with
    /// whatever VM is currently showing.</summary>
    private void CpuHistoryCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_detailVmId != null) RedrawCpuHistory(_detailVmId);
    }

    /// <summary>Phase 4: Recent Tasks is now VmService's own persisted
    /// history (see ITaskHistory), not this window's free-text feed - this
    /// just re-reads it and rebinds, on TasksChanged firing (any task
    /// began, completed, or was recorded) and once at startup. A full
    /// rebind rather than patching one row of an already-bound collection
    /// in place: at most 200 rows, cheap enough that there is no real
    /// reason to build the incremental-update machinery that would avoid
    /// it.</summary>
    // Every resizable grid this window owns, paired with the key its own
    // column widths are saved under in AppSettings.ColumnWidths (PR #7
    // feedback: a column resized by hand used to reset to this app's own
    // hardcoded default ratio on every single restart).
    private IEnumerable<(DataGrid Grid, string Key)> ResizableGrids()
    {
        yield return (VmList, "Environments");
        yield return (DiskList, "Storage");
        yield return (NetworkList, "Networking");
        yield return (RecentTasksList, "RecentTasks");
    }

    private void RestoreColumnWidths()
    {
        foreach (var (grid, key) in ResizableGrids())
            foreach (var column in grid.Columns)
                if (_settings.ColumnWidths.TryGetValue($"{key}.{column.Header}", out var width) && width > 0)
                    column.Width = new DataGridLength(width);
    }

    private void SaveColumnWidths()
    {
        foreach (var (grid, key) in ResizableGrids())
            foreach (var column in grid.Columns)
                _settings.ColumnWidths[$"{key}.{column.Header}"] = column.ActualWidth;
        _settings.Save();
    }

    /// <summary>Explicit cleanup, not just letting the process exit and
    /// hoping finalizers catch up: confirmed directly that without
    /// this, this app's own process took noticeably longer than the
    /// ~1-2s it should to actually finish exiting after this window
    /// closes (a plain app-restart test showed the "already running"
    /// behavior on an immediate second launch, because the previous
    /// process had not quite finished yet - see
    /// SingleInstanceGuard.TryAcquireWaitingForExit's own remarks for
    /// the other half of that fix). _vmService.Dispose stops its own
    /// background VM-status polling (a System.Threading.Timer ticking
    /// every 2s forever, otherwise, still doing real QMP/process work
    /// against whatever VMs are running); DetailConsoleTerminal.Dispose
    /// releases its own WebView2 control's native resources, which WPF
    /// does not cascade through its visual tree automatically the way
    /// WinForms would. Any VM still running keeps running regardless -
    /// both of these only ever touch this app's own in-process state,
    /// never a VM's own separate OS process.</summary>
    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // UX-2 PR 4 item 4's own explicit requirement: closing the app
        // while the Settings tab has unsaved edits prompts the same
        // Save/Discard/Cancel choice leaving it any other way does -
        // Cancel keeps the app open (and whatever page was on screen),
        // not just the Settings tab itself.
        if (!ConfirmLeavingDirtySettings())
        {
            e.Cancel = true;
            return;
        }
        SaveColumnWidths();
        DetailConsoleTerminal.Detach();
        DetailConsoleTerminal.Dispose();
        _vmService.Dispose();
    }

    private void RefreshRecentTasks()
    {
        RecentTasksList.ItemsSource = _vmService.GetRecentTasks();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => RefreshStarColumnWidths(RecentTasksList)));
    }

    private void RecentTasksToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var collapsing = RecentTasksList.Visibility == Visibility.Visible;
        if (collapsing)
        {
            _recentTasksExpandedHeight = RecentTasksRow.ActualHeight > 0 ? RecentTasksRow.ActualHeight : _recentTasksExpandedHeight;
            RecentTasksList.Visibility = Visibility.Collapsed;
            RecentTasksSplitter.IsEnabled = false;
            RecentTasksSplitter.Visibility = Visibility.Collapsed;
            // MinHeight only bounds a splitter drag (MainWindow.xaml's own
            // remarks on RecentTasksRow) - this is the one deliberate way
            // to go all the way down to just the header, so it is lifted
            // only for exactly as long as the panel is actually collapsed.
            RecentTasksRow.MinHeight = 0;
            RecentTasksRow.Height = GridLength.Auto;
        }
        else
        {
            RecentTasksList.Visibility = Visibility.Visible;
            RecentTasksSplitter.IsEnabled = true;
            RecentTasksSplitter.Visibility = Visibility.Visible;
            RecentTasksRow.MinHeight = 90;
            RecentTasksRow.Height = new GridLength(_recentTasksExpandedHeight);
        }
        RecentTasksToggleButton.Content = collapsing ? "Show" : "Hide";
    }

    /// <summary>Full, selectable/copyable text for one Recent Tasks row -
    /// the grid's own cells truncate a long Target/Result, and a tooltip
    /// alone cannot be selected or copied (PR #7 feedback).</summary>
    private void RecentTasksList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RecentTasksList.SelectedItem is not TaskRecord task) return;
        var dialog = new RowDetailWindow("Task: " + task.Name, new[]
        {
            ("Task", task.Name),
            ("Target", task.Target),
            ("Started", task.Started.ToString("yyyy-MM-dd HH:mm:ss")),
            ("Completed", task.Completed?.ToString("yyyy-MM-dd HH:mm:ss") ?? "(still running)"),
            ("Status", task.Status),
            ("Result", task.Result),
        }) { Owner = this };
        dialog.ShowDialog();
    }

    private void NavigatorTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // A VM row under "Virtual Machines" is a VmListItem, not a
        // TreeViewItem - selecting one shows the same VM page the
        // "Virtual Machines" node itself shows (a per-VM detail page is
        // Phase 3's job, not Phase 2's). Every other node carries its page
        // identity in Tag, not Header - Header is now icon+text markup, not
        // a plain string.
        var tag = (e.NewValue as TreeViewItem)?.Tag as string;
        var selectedVm = e.NewValue as VmListItem;

        // UX-2 PR 4 item 4's own explicit requirement, checked before
        // anything else below touches any state: leaving the VM whose
        // Settings tab has unsaved edits - for a different VM, or away
        // from VM pages entirely - prompts Save/Discard/Cancel. Every
        // path that changes the tree's own selection (this handler's own
        // callers: VmList_MouseDoubleClick/OpenDetailPageFor, the Console/
        // Edit buttons, a plain sidebar click) funnels through here, so
        // one check covers all of them. Cancel re-selects the still-dirty
        // VM's own container - which reenters this handler with the
        // *same* selectedVm, so the dirty check below is skipped the
        // second time and the method runs its normal body for it, leaving
        // SettingsEditorHost's actual control instance (and whatever the
        // user had typed into it) completely untouched throughout.
        var leavingHostedVm = _settingsHostedVmId != null && selectedVm?.Config.Id != _settingsHostedVmId;
        if (leavingHostedVm && _settingsDirty)
        {
            if (!ConfirmLeavingDirtySettings())
            {
                var stillDirtyItem = _items.FirstOrDefault(i => i.Config.Id == _settingsHostedVmId);
                if (stillDirtyItem != null && VirtualMachinesNode.ItemContainerGenerator.ContainerFromItem(stillDirtyItem) is TreeViewItem revert)
                    revert.IsSelected = true;
                return;
            }
        }
        else if (leavingHostedVm)
        {
            // Not dirty - but if the hosted item is a new draft that was
            // never saved and never even edited, leaving it is exactly
            // the "unchanged draft" case the user's own 2026-12-18
            // follow-up spells out: discard silently, no prompt at all
            // (nothing was ever typed, so there is nothing to ask about).
            // An existing Environment with no edits needs no such cleanup
            // - BuildSettingsTab further below already handles picking up
            // whatever is selected next.
            var leftoverDraft = _items.FirstOrDefault(i => i.Config.Id == _settingsHostedVmId);
            if (leftoverDraft is { IsNewUnsaved: true })
            {
                _items.Remove(leftoverDraft);
                RefreshSummary();
            }
            _settingsHostedVmId = null;
            _settingsEditor = null;
        }

        VirtualMachinesPage.Visibility = tag == "VirtualMachines" ? Visibility.Visible : Visibility.Collapsed;
        // A specific VM's own node: its detail page (Phase 3), bound live
        // via DataContext rather than a one-shot copy of its current
        // values - see VmDetailPage's own remarks in MainWindow.xaml.
        // VmList.SelectedItem is also set to it (even though the grid
        // itself is not visible right now) so the toolbar's shared Click
        // handlers - which all read from SelectedItem, not from sender -
        // and RefreshToolbarState both act on the VM this page is
        // actually showing.
        VmDetailPage.Visibility = selectedVm != null ? Visibility.Visible : Visibility.Collapsed;
        _detailVmId = selectedVm?.Config.Id;
        // Always detached first - leaving a VM's detail page (or
        // switching to a different VM) must stop that VM's own
        // OutputReceived subscription, not leave DetailConsoleTerminal
        // silently still wired to whatever it last showed.
        DetailConsoleTerminal.Detach();
        if (selectedVm != null)
        {
            VmDetailPage.DataContext = selectedVm;
            VmList.SelectedItem = selectedVm;
            ApplyUiModeToDetailPage(selectedVm);
            // An immediate draw, so switching to an already-running VM's
            // detail page shows its graph right away rather than waiting
            // for the next ~2s StatsReceived tick - best-effort only
            // (CpuHistoryCanvas.ActualWidth can still be 0 here if this is
            // the very first time VmDetailPage has ever been laid out;
            // CpuHistoryCanvas_SizeChanged below covers that case, and the
            // next stats tick covers everything else). The Console tab
            // needs no equivalent "redraw now" call - Attach itself seeds
            // it immediately below, then OutputReceived keeps it live on
            // its own, not tied to the ~2s stats cadence at all.
            RedrawCpuHistory(selectedVm.Config.Id);

            var running = _vmService.IsRunning(selectedVm.Config);
            // Running: the live, in-memory buffer (freshest). Stopped: the
            // persisted last-run file when one exists - the live buffer
            // alone would be empty for a VM that was already stopped before
            // this app instance even started, even though its last run's
            // output is still sitting on disk. Falls back to the live
            // buffer if there is no last-run file at all (never run, or
            // deleted) - never a hard error either way.
            var seedBuffer = running
                ? _vmService.GetConsoleBuffer(selectedVm.Config.Id)
                : _vmService.GetLastRunInfo(selectedVm.Config)?.Output ?? _vmService.GetConsoleBuffer(selectedVm.Config.Id);
            DetailConsoleTerminal.Attach(_vmService, selectedVm.Config.Id, seedBuffer, selectedVm.Config.Debug.EnterSends, selectedVm.Config.Debug.ConvertLfToCrlf);
            // Attach() always clears first on its own - this flag only
            // needs to reflect "what RefreshConsoleTab should compare
            // against next", not trigger a second clear here too.
            _detailTerminalWasRunning = running;
            RefreshConsoleTab();

            // Only rebuilds when this is actually a different VM than
            // whatever Settings already has open - the dirty-prompt above
            // already guarantees that's only reached once it's safe to
            // discard/replace whatever was there (same-VM reselection
            // after a Cancel never reaches this far down with a different
            // id, see this method's own remarks above).
            if (_settingsHostedVmId != selectedVm.Config.Id) BuildSettingsTab(selectedVm);
            else RefreshSettingsReadOnlyState(selectedVm);
        }
        HostPage.Visibility = tag == "Host" ? Visibility.Visible : Visibility.Collapsed;
        EnginesPage.Visibility = tag == "Engines" ? Visibility.Visible : Visibility.Collapsed;
        StorageDiskPage.Visibility = tag == "Storage" ? Visibility.Visible : Visibility.Collapsed;
        NetworkingPage.Visibility = tag == "Networking" ? Visibility.Visible : Visibility.Collapsed;
        // Each re-read fresh on arrival rather than kept continuously live
        // in the background - see each page's own refresh method for why.
        if (tag == "Host") RefreshHostPage();
        else if (tag == "Engines") _ = RefreshEnginesPageAsync();
        else if (tag == "Storage") _ = RefreshStoragePageAsync();
        else if (tag == "Networking") RefreshNetworkingPage();
        RefreshToolbarState();
    }

    /// <summary>Returns from a VM's detail page to the grid - re-selecting
    /// the "Virtual Machines" node itself is enough: TreeView's own
    /// SelectedItemChanged does the rest via the handler above, the same
    /// path any other sidebar click already takes.</summary>
    private void DetailBackButton_Click(object sender, RoutedEventArgs e) => VirtualMachinesNode.IsSelected = true;

    /// <summary>Replaces SettingsEditorHost's content with a fresh Classic
    /// or Developer editor (per item.Config.EditorKind) bound directly to
    /// the live EnvironmentConfig - both editors only ever write into it
    /// from inside their own TryApply(), never as a side effect of typing,
    /// so nothing here needs a separate working-copy/clone to protect the
    /// real config from an edit the user has not actually saved yet
    /// (Cancel/Discard just means "never called TryApply", not "restore
    /// something"). Resets the dirty flag - call this only once it is
    /// already known to be safe to replace whatever was there before
    /// (ConfirmLeavingDirtySettings already returned true, or there was
    /// nothing dirty to begin with).</summary>
    private void BuildSettingsTab(VmListItem item)
    {
        _settingsEditor = item.Config.EditorKind == EditorKind.Classic
            ? new ClassicEditor(item.Config, _settings, _vmService)
            : new DeveloperEditor(item.Config, _settings, _vmService);
        SettingsEditorHost.Content = _settingsEditor;
        _settingsHostedVmId = item.Config.Id;
        _settingsDirty = false;
        WireSettingsDirtyTracking(_settingsEditor);
        RefreshSettingsReadOnlyState(item);
    }

    /// <summary>Marks _settingsDirty on any real field change anywhere
    /// inside the editor, via routed-event bubbling instead of a new
    /// event ClassicEditor/DeveloperEditor would both need to add and
    /// raise from every single one of their own field writes - attached
    /// only after the editor's constructor (which populates its own
    /// controls from the current config and so fires these same events
    /// itself) has already returned, so that initial population is never
    /// mistaken for a real edit. Click is deliberately not watched here -
    /// every real value change already also fires one of these three
    /// (TextChanged, SelectionChanged, or a RadioButton/CheckBox's own
    /// Checked/Unchecked), whereas Click alone would wrongly flag e.g.
    /// opening (and cancelling) a Browse dialog, or DeveloperEditor's own
    /// "Copy" preview button, which change nothing.</summary>
    private void WireSettingsDirtyTracking(UserControl editor)
    {
        void MarkDirty(object sender, RoutedEventArgs e) => _settingsDirty = true;
        // Each routed event's handler delegate type must match exactly -
        // AddHandler throws otherwise (TextChangedEvent/SelectionChangedEvent
        // are not plain RoutedEventHandler, unlike ToggleButton's own
        // Checked/Unchecked).
        editor.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((s, e) => _settingsDirty = true), true);
        editor.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((s, e) => _settingsDirty = true), true);
        editor.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(MarkDirty), true);
        editor.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(MarkDirty), true);
    }

    /// <summary>Grays out (not hides - the plan's own explicit requirement,
    /// so current settings stay visible) the hosted editor and the Save/
    /// Cancel buttons while running or saved by a newer schema version,
    /// with a banner explaining which. Called right after BuildSettingsTab
    /// and again from RefreshToolbarState whenever the Settings tab's own
    /// VM is the one currently selected, so starting/stopping it while its
    /// Settings tab is open updates this without needing its own rebuild.</summary>
    private void RefreshSettingsReadOnlyState(VmListItem item)
    {
        if (_settingsEditor == null || _settingsHostedVmId != item.Config.Id) return;
        var readOnlyNewer = _vmService.IsReadOnlyNewerSchema(item.Config);
        var readOnly = readOnlyNewer || _vmService.IsRunning(item.Config);
        _settingsEditor.IsEnabled = !readOnly;
        SettingsSaveButton.IsEnabled = SettingsCancelButton.IsEnabled = !readOnly;
        SettingsReadOnlyBanner.Visibility = readOnly ? Visibility.Visible : Visibility.Collapsed;
        SettingsReadOnlyBannerText.Text = readOnlyNewer
            ? $"'{item.Config.Name}' was saved by a newer version of this app and is read-only here until this app is upgraded."
            : "Stop this Environment to change its settings.";
    }

    /// <summary>Validates and writes through VmService - the Settings
    /// tab's own equivalent of the old EnvironmentEditWindow.OkButton_Click.
    /// Returns false (leaving the editor's own inline errors on screen,
    /// and _settingsDirty still true) on a validation failure - the caller
    /// decides what that means for whatever triggered it.</summary>
    private bool TryApplySettingsEditor(VmListItem item)
    {
        var applied = _settingsEditor switch
        {
            ClassicEditor classic => classic.TryApply(),
            DeveloperEditor developer => developer.TryApply(),
            _ => false,
        };
        if (!applied) return false;

        // v1.0 roadmap item 3 (#67): Save-time port-forward collision
        // check is a warning, not a block (see VmService.
        // FindPortForwardWarnings's own remarks - another Environment
        // might never actually run at the same time as this one), but
        // still asked BEFORE committing, with a real choice, not as an
        // OK-only notice after the Save already happened. Manual test
        // feedback, 2026-12-31: the original after-the-fact OK-only
        // dialog read like an error report with no way to tell the
        // change had already been saved - "Save anyway"/"Go back" makes
        // both the choice and its consequence explicit. Follow-up
        // feedback the same day: this used to append its own "only
        // matters if both run at the same time" sentence on top of
        // FindPortForwardWarnings' own, nearly identical one, reading
        // as a duplicated warning - the message already says this once.
        var portForwardWarnings = _vmService.FindPortForwardWarnings(item.Config);
        if (portForwardWarnings.Count > 0)
        {
            var saveAnyway = ConfirmDialog.ShowChoice(this,
                string.Join("\n", portForwardWarnings),
                "Port forwarding conflict", "Save anyway", "Go back");
            if (!saveAnyway) return false;
        }

        _vmService.Save(item.Config);
        item.RefreshFromConfig();

        if (item.IsNewUnsaved)
        {
            item.IsNewUnsaved = false;
            _vmService.RecordTask("Create Environment", item.Config.Name, true, $"Created Environment '{item.Config.Name}'.");
        }
        else
        {
            _vmService.RecordTask("Edit Environment", item.Config.Name, true, $"Saved Environment '{item.Config.Name}'.");
        }
        _settingsDirty = false;
        return true;
    }

    private void SettingsSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null || _settingsHostedVmId != item.Config.Id) return;
        TryApplySettingsEditor(item);
    }

    /// <summary>The Settings tab's own Cancel button. For an existing
    /// Environment: discards whatever is currently typed into it by
    /// rebuilding fresh from the untouched live config (see
    /// BuildSettingsTab's own remarks on why there is nothing else to
    /// "restore"), without leaving the tab at all. For a draft that has
    /// never been saved (VmListItem.IsNewUnsaved): there is no "saved
    /// config" to rebuild from at all, so Cancel here means the same
    /// thing Discard means everywhere else for such a draft - abandon it
    /// outright and return to the list (user's own explicit requirement,
    /// 2026-12-18 follow-up: rebuilding the still-default form just made
    /// Cancel look like it silently did nothing, while the draft itself
    /// stayed behind, unsaved, until the app restarted).</summary>
    private void SettingsCancelButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;
        if (item.IsNewUnsaved)
        {
            _items.Remove(item);
            RefreshSummary();
            _settingsHostedVmId = null;
            _settingsEditor = null;
            _settingsDirty = false;
            VirtualMachinesNode.IsSelected = true;
            return;
        }
        BuildSettingsTab(item);
    }

    /// <summary>UX-2 PR 4 item 4's own explicit requirement: never silently
    /// discard in-progress Settings edits, whether the user is switching
    /// to a different Environment, leaving the detail page entirely, or
    /// closing the app. Returns true once it is safe for the caller to
    /// proceed (nothing was dirty, or the user chose Save/Discard and that
    /// succeeded) and false if the caller must abort whatever it was about
    /// to do (Cancel, or Save but validation failed).</summary>
    private bool ConfirmLeavingDirtySettings()
    {
        if (!_settingsDirty || _settingsHostedVmId == null) return true;
        var hostedItem = _items.FirstOrDefault(i => i.Config.Id == _settingsHostedVmId);
        var name = hostedItem?.Config.Name ?? "this Environment";
        var message = hostedItem?.IsNewUnsaved == true
            ? $"'{name}' has not been created yet. Save it now, or discard it?"
            : $"'{name}' has unsaved Settings changes. Save them before leaving?";
        var result = SaveDiscardCancelDialog.Show(this, message, "Unsaved changes");
        switch (result)
        {
            case SaveDiscardCancelResult.Cancel:
                return false;
            case SaveDiscardCancelResult.Discard:
                if (hostedItem is { IsNewUnsaved: true })
                {
                    // Never actually saved (NewButton_Click's own
                    // remarks) - nothing on disk to "go back to," so
                    // Discard removes it outright instead of rebuilding
                    // its Settings tab.
                    _items.Remove(hostedItem);
                    RefreshSummary();
                    _settingsHostedVmId = null;
                    _settingsEditor = null;
                    _settingsDirty = false;
                }
                else if (hostedItem != null)
                {
                    // Rebuilds fresh rather than just clearing the flag -
                    // the controls themselves still show whatever was
                    // typed in otherwise, which would reappear the next
                    // time this same VM's Settings tab is shown even
                    // though the user just chose to discard it.
                    BuildSettingsTab(hostedItem);
                }
                return true;
            case SaveDiscardCancelResult.Save:
                if (hostedItem == null) return false;
                if (TryApplySettingsEditor(hostedItem)) return true;
                // Validation failed - make sure the inline error that just
                // appeared is actually visible, regardless of where this
                // prompt was triggered from (Window_Closing could be
                // showing a completely different page right now).
                if (VirtualMachinesNode.ItemContainerGenerator.ContainerFromItem(hostedItem) is TreeViewItem container)
                    container.IsSelected = true;
                SettingsTabItem.IsSelected = true;
                return false;
            default:
                return false;
        }
    }
}
