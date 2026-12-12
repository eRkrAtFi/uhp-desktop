using System;

namespace UHP.Core.Services;

/// <summary>A handful of event-invocation sites run from an "async void"
/// method - most notably OnProcessExited in both VmProcessManager and
/// RiscvEmuProcessManager, subscribed directly to Process.Exited with
/// nothing awaiting it. Nothing there can ever observe or recover from an
/// exception a subscriber throws: it propagates straight out to the
/// ThreadPool's own dispatcher and crashes the whole process (confirmed
/// directly: a transient AtomicFile.WriteAllTextAtomic failure inside
/// VmService's own LastRunStore-persistence subscriber did exactly this -
/// see AtomicFile's own remarks on the retry that now makes that specific
/// failure rare, but a storage hiccup reaching this far must never be
/// fatal regardless). A plain multicast Invoke also stops at the first
/// subscriber that throws, silently never calling the rest - invoking each
/// subscriber individually, each in its own try/catch, fixes both at
/// once.</summary>
internal static class SafeEventInvoke
{
    public static void Invoke(Action? handlers, string eventName)
    {
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{eventName} subscriber threw an unhandled exception - continuing anyway (this must never crash the whole app): {ex}");
            }
        }
    }

    public static void Invoke(Action<string>? handlers, string arg, string eventName)
    {
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<string>)handler)(arg); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{eventName} subscriber threw an unhandled exception for '{arg}' - continuing anyway (this must never crash the whole app): {ex}");
            }
        }
    }
}
