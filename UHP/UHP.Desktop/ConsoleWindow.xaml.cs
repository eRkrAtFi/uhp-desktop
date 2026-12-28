using System.Windows;
using UHP.Core.Models;
using UHP.Core.Services;

namespace UHP.Desktop;

/// <summary>
/// Live view of one running VM's text console - either riscv-emu's guest
/// UART (always console-only, there is no other display) or a real QEMU
/// VM whose Display is set to "console" (its serial port piped here
/// instead of opening a gtk/sdl window). Phase 5: a real terminal
/// (TerminalControl, xterm.js in WebView2) rather than a plain TextBox
/// with hand-rolled key interception - see TerminalControl's own remarks
/// for the message protocol and why input/output both go through it
/// directly now. There is deliberately no "Stop (graceful)" button when
/// the source is riscv-emu: see RiscvEmuProcessManager's class remarks for
/// why (no QMP-equivalent control channel exists there). For a real QEMU
/// VM, this window's Force Stop is still the hard-power-off fallback; the
/// main window's own Stop/Force Stop buttons remain the way to ask QEMU
/// for an ACPI shutdown instead.
/// </summary>
public partial class ConsoleWindow : Window
{
    private readonly EnvironmentConfig _vm;
    private readonly IVmService _source;

    // IVmService, not just IConsoleSource - the one extra thing this
    // window needs beyond IConsoleSource's own narrow surface is
    // GetConsoleBuffer, to seed its view with whatever Core already
    // captured before this window existed (a boot log that finished
    // scrolling by before anyone thought to open the console used to be
    // gone for good - see VmService.GetConsoleBuffer's own remarks).
    // Safe to require the wider interface: the only real caller
    // (MainWindow.OpenConsoleWindow) already has one and passes it.
    public ConsoleWindow(EnvironmentConfig vm, IVmService source)
    {
        InitializeComponent();
        _vm = vm;
        _source = source;
        var engine = vm.EngineId == "RiscvEmu" ? "riscv-emu" : "QEMU";
        TitleText.Text = $"{engine} - {vm.Name}";
        Title = $"{engine} console - {vm.Name}";

        // WebView2's own async initialization cannot happen in the
        // constructor (ShowDialog/Show must return promptly) - Loaded is
        // the first point a real HWND exists for it to attach to anyway.
        Loaded += async (_, _) =>
        {
            await Terminal.InitializeAsync();
            Terminal.Attach(_source, _vm.Id, _source.GetConsoleBuffer(_vm.Id), _vm.Debug.EnterSends, _vm.Debug.ConvertLfToCrlf);
        };
        // Phase 5: this window no longer closes itself when the VM stops
        // (TerminalControl shows a "VM stopped" banner instead, output
        // staying exactly as readable as it was) - only Detach its own
        // event subscriptions once this window itself closes. Dispose,
        // not just Detach: this window's own TerminalControl is never
        // reused once closed (unlike the detail page's single preview
        // instance), so this is the one point its WebView2 control can
        // actually be released - see TerminalControl.Dispose's own
        // remarks for why that matters beyond just tidiness.
        Closed += (_, _) =>
        {
            _source.StateChanged -= OnStateChanged;
            _source.ProcessExited -= OnProcessExited;
            _source.StatsReceived -= OnStatsReceived;
            Terminal.Detach();
            Terminal.Dispose();
        };

        // Bug: before this, ForceStopButton/SendCtrlCButton stayed
        // enabled and the terminal stayed writable forever after the VM
        // stopped - a VM that finishes on its own (e.g. baremetal-hello)
        // left this window looking exactly like a still-running one,
        // and clicking the still-enabled Force Stop produced a stray
        // Recent Tasks row ("VM is not running.", see VmService's own
        // guard against that now). RefreshState mirrors MainWindow's own
        // RefreshConsoleTab for the Console tab - same banner wording,
        // same ReadOnly logic - so this window and the tab never
        // disagree about the same VM's state. _source.StateChanged is
        // IVmService's own all-VMs-at-once event (see its own remarks on
        // IVmService), hence the vmId check only on ProcessExited, which
        // does carry one.
        _source.StateChanged += OnStateChanged;
        _source.ProcessExited += OnProcessExited;
        _source.StatsReceived += OnStatsReceived;
        RefreshState();
    }

    private void OnStateChanged() => Dispatcher.Invoke(RefreshState);

    private void OnProcessExited(string vmId)
    {
        if (vmId != _vm.Id) return;
        // LastRunStore.Save (VmService's own ProcessExited subscriber,
        // wired before this window could ever have been constructed)
        // always runs first - see MainWindow's own identical remarks on
        // its ProcessExited subscriber for why that ordering matters
        // here too (GetLastRunInfo must see the fresh file, not the
        // previous run's).
        Dispatcher.Invoke(RefreshState);
    }

    // GDB status (attach/detach while running) never flips state, so
    // OnStateChanged above never sees it - same reasoning as MainWindow's
    // own ApplyStats call into RefreshConsoleTab, this tick is what keeps
    // RefreshState's own GDB status banner live during a run.
    private void OnStatsReceived(string vmId, VmStats stats)
    {
        if (vmId != _vm.Id) return;
        Dispatcher.Invoke(RefreshState);
    }

    // Mirrors MainWindow.RefreshConsoleTab's own _detailTerminalWasRunning -
    // same reasoning: a real Stopped->Running transition clears the
    // terminal's on-screen buffer once, not every RefreshState call.
    private bool _wasRunning;

    private void RefreshState()
    {
        var running = _source.IsRunning(_vm);
        var (consoleKind, _) = _source.GetConsoleAvailability(_vm);
        var noLiveConsole = consoleKind == ConsoleAvailability.NoLiveConsole;

        if (running && !_wasRunning) Terminal.Clear();
        _wasRunning = running;
        Terminal.SetReadOnly(!running || noLiveConsole);

        ForceStopButton.IsEnabled = running;
        SendCtrlCButton.IsEnabled = running;

        // GDB status (2026-12-28, #52) - same banner doubles as the GDB
        // stub status display while running, same reasoning as
        // MainWindow.RefreshConsoleTab's own identical change.
        var gdbStatusText = running && !noLiveConsole ? _source.GetGdbStatusText(_vm) : null;
        if (running && !noLiveConsole && gdbStatusText == null)
        {
            StoppedBannerBorder.Visibility = Visibility.Collapsed;
            return;
        }

        StoppedBannerBorder.Visibility = Visibility.Visible;
        StoppedBannerText.Text = noLiveConsole
            ? "Live console is not available after reconnecting to a riscv-emu environment. Output and input resume on the next Power On."
            : gdbStatusText ?? BuildStoppedText(_source.GetLastRunInfo(_vm));
    }

    // Same wording as MainWindow.RefreshConsoleTab's own ConsoleBannerText
    // for the Stopped, live-console-capable case - the two windows showing
    // the same VM's stop should read the same, not two different texts
    // that happen to mean the same thing.
    private static string BuildStoppedText(LastRunInfo? lastRun) => lastRun != null
        ? "Stopped - showing the output of the last run (read-only). Power On starts a new run and opens here automatically."
        : "Stopped - never run yet.";

    private void SendRaw(params byte[] bytes) => _source.SendInput(_vm.Id, bytes);

    private void SendCtrlCButton_Click(object sender, RoutedEventArgs e) => SendRaw(0x03);

    private void ForceStopButton_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = ConfirmDialog.ShowYesNo(this, $"Force-terminate '{_vm.Name}'? This is equivalent to pulling the power cord.",
            "Force Stop");
        if (!confirmed) return;

        _source.ForceStop(_vm);
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e) => Terminal.Clear();
}
