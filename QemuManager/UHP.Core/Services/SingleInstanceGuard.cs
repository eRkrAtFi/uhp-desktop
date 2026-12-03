using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace QemuManager.Services;

/// <summary>Keeps a second launch of this app, for the SAME data folder,
/// from running a second time - instead, the second launch finds the
/// first instance's own process id and the caller brings its window to
/// the foreground. Scoped to the data folder (AppPaths.AppDataDir), not
/// to the app in general, so a portable copy in a different folder and
/// QemuManager.SelfTest's own QEMUMANAGER_DATA_DIR override each get
/// their own independent identity and never collide with each other or
/// with a normal %APPDATA% install - two people's (or one person's own
/// portable-plus-installed) copies of this app are not "the same
/// instance" just because they are both this app.
///
/// A named <see cref="Mutex"/> is the actual exclusion mechanism (the OS
/// itself releases it the moment the owning process dies, crash or
/// clean exit alike - nothing here can leak a "stuck" lock the way a
/// lock *file* alone could if the process were killed between creating
/// and deleting it); a small sidecar file next to it (instance.pid,
/// inside that same data folder) is only how a losing TryAcquire learns
/// *which* process to ask to come to the foreground, since a Mutex
/// itself carries no such payload.
///
/// Deliberately no static/shared state anywhere in this class - every
/// call is independent, and the Mutex itself is owned by whichever
/// IDisposable TryAcquire hands back, not by this class - so two
/// different data folders (or, in QemuManager.SelfTest, two "pretend
/// instances" within the same real OS process) can be exercised side
/// by side without one accidentally interfering with the other's own
/// state.</summary>
public static class SingleInstanceGuard
{
    /// <summary>acquired: true means the caller is now the one instance
    /// for dataDir - MUST dispose handle (never null when acquired is
    /// true) once done, typically on app exit. False: another live
    /// instance already owns it; otherInstancePid is that instance's own
    /// process id when the sidecar file could be read (null if it could
    /// not - e.g. deleted by hand, or a race against an instance that is
    /// itself exiting right now) - the caller should just exit quietly
    /// either way, with nothing to bring forward if it is null.</summary>
    public readonly record struct Result(bool Acquired, int? OtherInstancePid, IDisposable? Handle);

    public static Result TryAcquire(string dataDir)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexNameFor(dataDir), out var createdNew);
        if (createdNew)
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                File.WriteAllText(PidFilePath(dataDir), Environment.ProcessId.ToString());
            }
            catch (Exception)
            {
                // Best-effort only - a second launch finding no readable
                // pid will just exit quietly instead of raising this
                // instance's own window, which is a much smaller problem
                // than failing to start over it.
            }
            return new Result(true, null, new Lock(mutex, dataDir));
        }

        mutex.Dispose(); // did not create it, and never owned it - nothing to release later
        return new Result(false, ReadOtherPid(dataDir), null);
    }

    /// <summary>Same as TryAcquire, but if the mutex is already held by
    /// another process that no longer has a visible main window, waits
    /// up to waitForExit for it to actually finish exiting and release
    /// the mutex - retrying TryAcquire every 200ms - instead of
    /// immediately reporting "already running" for a process that, from
    /// the user's own perspective, already closed. A real app restart
    /// (not a crash) closing its window but taking a few seconds to
    /// actually exit - draining a still-running background poll, a
    /// WebView2 control's own native teardown, ... - is exactly the gap
    /// this closes; a process that genuinely still has a visible window
    /// returns immediately, with no wait, same as TryAcquire itself.</summary>
    public static Result TryAcquireWaitingForExit(string dataDir, TimeSpan waitForExit)
    {
        var result = TryAcquire(dataDir);
        if (result.Acquired || HasVisibleWindow(result.OtherInstancePid)) return result;

        var deadline = DateTime.UtcNow + waitForExit;
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(200);
            result = TryAcquire(dataDir);
            if (result.Acquired) return result;
        }
        return result;
    }

    /// <summary>False for a null pid, a pid no process currently has
    /// (it already fully exited), or a process with no main window at
    /// all (a console app, or a WPF app's own window already closed
    /// even though the process has not quite finished exiting yet) -
    /// true only for a process that is still genuinely showing a
    /// window a user could actually be looking at right now.</summary>
    private static bool HasVisibleWindow(int? pid)
    {
        if (pid == null) return false;
        try
        {
            return Process.GetProcessById(pid.Value).MainWindowHandle != IntPtr.Zero;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A fixed-length, filesystem-and-Mutex-name-safe identity
    /// for dataDir - a raw path cannot be used directly as a Windows
    /// kernel object name (backslashes and length limits both bite a
    /// real, long %APPDATA% path), and hashing also naturally folds
    /// "C:\foo" and "C:\foo\" (or different casing of the same path) to
    /// the same identity, which a literal string would not.</summary>
    public static string MutexNameFor(string dataDir) =>
        "QemuManager-SingleInstance-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(dataDir))));

    private static string PidFilePath(string dataDir) => Path.Combine(dataDir, "instance.pid");

    private static string Normalize(string dataDir)
    {
        try { return Path.GetFullPath(dataDir).ToUpperInvariant(); }
        catch (Exception) { return dataDir.ToUpperInvariant(); }
    }

    private static int? ReadOtherPid(string dataDir)
    {
        try
        {
            return int.TryParse(File.ReadAllText(PidFilePath(dataDir)).Trim(), out var pid) ? pid : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class Lock : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly string _dataDir;
        public Lock(Mutex mutex, string dataDir) { _mutex = mutex; _dataDir = dataDir; }

        public void Dispose()
        {
            try { File.Delete(PidFilePath(_dataDir)); } catch (Exception) { }
            try { _mutex.ReleaseMutex(); } catch (Exception) { }
            _mutex.Dispose();
        }
    }
}
