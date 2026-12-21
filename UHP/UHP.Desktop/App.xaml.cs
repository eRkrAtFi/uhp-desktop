using System;
using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using UHP.Core.Services;
using Application = System.Windows.Application;

namespace UHP.Desktop;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    private const int SW_RESTORE = 9;

    private IDisposable? _singleInstanceLock;

    /// <summary>Every unhandled-exception channel .NET/WPF has, wired to
    /// the same CrashLogger (see UHP.Core) - a crash on any one of these
    /// used to mean the user's only information was the window silently
    /// disappearing, with every running VM's status gone from view along
    /// with it even though the VMs themselves kept running untouched.</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Before any window exists (including the single-instance
        // failure path's own ConfirmDialog, below) - see DarkTitleBar's
        // own remarks for why every Window subclass gets this for free.
        DarkTitleBar.Register();

        // Single instance, scoped to this run's own data folder (see
        // SingleInstanceGuard's own remarks) - a second launch for the
        // SAME data never gets its own window at all; it just raises
        // the real instance's window and exits. Deliberately before
        // MainWindow (StartupUri in App.xaml) is ever created - calling
        // Shutdown() here, during Startup, keeps that from happening,
        // rather than flashing a second window briefly before closing
        // it.
        //
        // WaitingForExit (not plain TryAcquire): a just-closed previous
        // instance can take a few seconds to actually finish exiting
        // (draining its own background VM-status polling, WebView2's
        // own native teardown, ... - see VmService.Dispose/TerminalControl.
        // Dispose's own remarks for what this app now disposes
        // explicitly on Closing specifically to keep that window short).
        // Reported directly: closing this app and immediately starting
        // it again showed the "already running" behavior instead of
        // just starting, because the previous process's own window was
        // already gone but it had not quite finished exiting yet.
        // legacyDir is non-null only for a real, non-portable,
        // non-overridden %APPDATA% install (see AppPaths's own remarks) -
        // the one case where an old, QemuManager-branded build could
        // still be running against a sibling data folder this build is
        // about to migrate from. Passing it makes TryAcquireWaitingForExit
        // check AND hold that old mutex too, so a QemuManager build
        // started later also sees "already running" (refactor/rename-uhp).
        var legacyDir = AppPaths.LegacyAppDataDirForSingleInstanceCheck;
        var singleInstance = SingleInstanceGuard.TryAcquireWaitingForExit(AppPaths.AppDataDir, TimeSpan.FromSeconds(5), legacyDir);
        if (!singleInstance.Acquired)
        {
            BringToForeground(singleInstance.OtherInstancePid);
            Shutdown();
            return;
        }
        _singleInstanceLock = singleInstance.Handle;
        Exit += (_, _) => _singleInstanceLock?.Dispose();

        // Only now, after confirming no QemuManager-branded build is
        // still running against legacyDir - never from a static field
        // initializer, which could otherwise race a still-running old
        // build's own writes to its data folder. No-op after the first
        // run on any given machine (see AppPaths's own remarks).
        if (legacyDir != null) AppPaths.MigrateLegacyBrandDataIfNeeded();

        // Exceptions that escape a UI-thread event handler (a Button.Click
        // handler, for instance) - the one a double-click-triggered race
        // would actually surface through. Handled = true tells WPF the
        // crash was dealt with and the app may keep running; set it only
        // after logging, and only because by this point the exception has
        // already unwound out of whatever it was doing - nothing further
        // down that call stack still expects to run.
        DispatcherUnhandledException += (_, args) =>
        {
            var path = CrashLogger.LogException(args.Exception, "DispatcherUnhandledException");
            ShowCrashMessage(args.Exception, path);
            args.Handled = true;
        };

        // Exceptions on any other thread (a background Task that was not
        // awaited, a Timer callback, ...) - .NET terminates the process for
        // these regardless of anything a handler does; this exists only so
        // the log file still gets written before that happens.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashLogger.LogException(args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown non-Exception object"), "AppDomain.UnhandledException");

        // A Task whose exception nobody ever observed (no one awaited it
        // or checked .Exception) - finalized long after the fact, on the
        // finalizer thread. Marking it observed here keeps that (separate,
        // older runtime behavior) finalizer-thread crash from ever
        // happening at all, not just from going unlogged.
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashLogger.LogException(args.Exception, "TaskScheduler.UnobservedTaskException");
            args.SetObserved();
        };
    }

    /// <summary>Best-effort: restores the other instance's window if it
    /// is minimized, then asks Windows to bring it to the foreground.
    /// Silently does nothing for a null pid (SingleInstanceGuard
    /// could not read it - see its own remarks), a pid that is no
    /// longer a running process (the other instance exited in the
    /// narrow window between losing the Mutex race and this read), or
    /// one with no main window yet (still starting up) - none of these
    /// are reasons for this launch to show an error of its own; it is
    /// exiting regardless.</summary>
    private static void BringToForeground(int? pid)
    {
        if (pid == null) return;
        try
        {
            var process = Process.GetProcessById(pid.Value);
            // Same reasoning as SingleInstanceGuard.HasVisibleWindow: a
            // recycled pid could belong to an unrelated process by now -
            // cheap to rule out before touching its window at all.
            if (!string.Equals(process.ProcessName, "UHP.Desktop", StringComparison.OrdinalIgnoreCase)) return;
            var hwnd = process.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return;
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        catch (Exception)
        {
            // ArgumentException (no such process) is the expected case;
            // anything else here is equally not worth failing this
            // launch's own clean exit over.
        }
    }

    private static void ShowCrashMessage(Exception ex, string logPath)
    {
        var where = string.IsNullOrEmpty(logPath) ? "" : $"\n\nDetails were logged to:\n{logPath}";
        // No owner - a crash can happen before any window exists, or the
        // window that crashed is itself gone.
        ConfirmDialog.ShowNotice(null,
            $"Something went wrong: {ex.Message}\n\nThe application will try to keep running - your VMs are unaffected.{where}",
            "Unexpected error");
    }
}
