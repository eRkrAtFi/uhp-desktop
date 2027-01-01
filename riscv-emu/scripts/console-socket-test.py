#!/usr/bin/env python3
"""#71/#72 Phase 2 PR (c) (`make console-socket-test`): verifies riscv-emu's
own --console-port ring buffer end to end, against the exact scenario the
Phase 2 plan's own approved design calls for - see consolesock.c's top
comment for the design itself (a fixed-capacity ring, replay-on-reconnect,
non-blocking writes) and vision/NEXT.md's "riscv-emu's console cannot
survive a reattach" entry for why this exists at all.

Scenario: start riscv-emu running examples/console-stream/stream.elf
(writes a numbered line to the UART every ~0.2s for several real seconds -
see stream.c's own comment), connect a first client and read a few lines
live, disconnect it (the guest keeps running - writes made with nobody
attached only go into the ring, never lost the way QEMU's own equivalent
chardev would drop them outright), wait through part of the gap, then
connect a second client and confirm:
  - everything it receives (replay, then live) is in strictly increasing
    line order, with no gap and no duplicate line number,
  - the lines seen before the first disconnect are a prefix of what the
    second client's own replay shows (the ring kept the whole run - this
    guest's own total output is a few hundred bytes, nowhere near the
    default 128 KB buffer, so nothing should have fallen out the back),
  - "console-stream: done" is the last thing seen, and the process exits
    on its own afterward (the test-finisher device, same as every other
    guest program in this repo).

Does not test console INPUT (the receive side) - that is covered by
UHP.SelfTest's own RiscvEmu reattach-after-restart test instead, against a
real kernel boot + shell, which is a more meaningful input scenario than
anything this bare-metal guest could exercise.
"""
import os
import re
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ELF = os.path.join(ROOT, "examples", "console-stream", "stream.elf")
RISCV_EMU = os.path.join(ROOT, "riscv-emu.exe")
CONSOLE_PORT = 42427

# Generous, not tight - same reasoning as scripts/gdb-test.py's own
# timeouts (a loaded CI runner can take several times longer than a quiet
# dev machine for the same real-time-calibrated guest busy-loop).
STARTUP_TIMEOUT_SECONDS = 10.0
RUN_TIMEOUT_SECONDS = 30
LINE_RE = re.compile(r"console-stream: line (\d+)\r\n")


def connect_retrying(host, port, timeout):
    """Connects for real, retrying the SAME eventual connection attempt
    on a refused connect (nobody listening yet) until it succeeds -
    never a separate connect-then-close probe first, unlike this
    function's own previous shape (a bare probe connection, then a
    separate real connect). #72 triage (2026-12-30): that WAS mistaken
    for a real one after all - consolesock_poll's own accept() always
    supersedes whatever client was there before (see its own doc
    comment), so a probe this caller immediately closes is itself
    accepted as "the client" exactly like a real one, which can
    consume riscv-emu's one-client slot before the real connection
    ever gets a turn. Confirmed directly not to matter for THIS
    script's own guest (console-stream runs for several real seconds,
    plenty of time for consolesock_poll to accept a real client after
    the probe's own disconnect) - but scripts/console-exit-race-test.py's
    own near-instant-exit guest reproduced real data loss from exactly
    this shape, 50/50 runs, before being fixed to this one instead; kept
    this way here too so neither script depends on how long its own
    guest happens to run."""
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            return socket.create_connection((host, port), timeout=0.5)
        except OSError:
            time.sleep(0.05)
    return None


def popen_capturing_stderr(args, cwd):
    """See scripts/console-exit-race-test.py's own identical helper
    (issue #102) - stderr goes to a temp file instead of being thrown
    away, so diagnose_port_timeout below has something to show."""
    fd, stderr_path = tempfile.mkstemp(prefix="console-socket-stderr-")
    stderr_file = os.fdopen(fd, "wb")
    try:
        proc = subprocess.Popen(args, cwd=cwd, stdout=subprocess.DEVNULL, stderr=stderr_file)
    finally:
        stderr_file.close()  # the child has its own duplicated handle
    return proc, stderr_path


def diagnose_port_timeout(proc, stderr_path, what):
    """See scripts/console-exit-race-test.py's own identical helper
    (issue #102) for the full rationale - distinguishes a merely slow
    start from an outright crash, with the process's own last stderr
    lines either way."""
    if proc.poll() is None:
        status = "%s is still running (PID %d) - looks like a slow start, not a crash" % (what, proc.pid)
    else:
        status = "%s already exited with code %s" % (what, proc.returncode)
    try:
        with open(stderr_path, "rb") as f:
            tail = f.read().decode("utf-8", "replace").strip().splitlines()[-10:]
    except OSError:
        tail = []
    tail_text = "\n".join("    " + line for line in tail) if tail else "    (no stderr output)"
    return "%s\n  last stderr lines:\n%s" % (status, tail_text)


def recv_for(sock, seconds):
    """Reads whatever arrives on sock for up to `seconds`, non-blocking
    style (short timeouts, not one long blocking recv) so a quiet socket
    does not stall this past the requested window."""
    sock.settimeout(0.2)
    deadline = time.time() + seconds
    chunks = []
    while time.time() < deadline:
        try:
            data = sock.recv(4096)
            if not data:
                break
            chunks.append(data)
        except socket.timeout:
            continue
        except OSError:
            break
    return b"".join(chunks)


def extract_line_numbers(text):
    """Parses every "console-stream: line N" occurrence out of raw
    (possibly fragment-boundary-split across recv calls, but each call
    here already concatenates its own full window) decoded text, in the
    order they appear."""
    return [int(m.group(1)) for m in LINE_RE.finditer(text)]


def main():
    if not os.path.exists(RISCV_EMU):
        print("console-socket-test: %s not built - run `make` first" % RISCV_EMU)
        return 1
    if not os.path.exists(ELF):
        print("console-socket-test: %s not built - run `make console-stream` first" % ELF)
        return 1

    # No --deterministic-time: stream.c's own LOOP_ITERATIONS calibration
    # assumes real host time, the same as examples/attach-spin's own.
    proc, stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--console-port", str(CONSOLE_PORT), "--elf", ELF], ROOT)
    ok = True
    try:
        client1 = connect_retrying("127.0.0.1", CONSOLE_PORT, STARTUP_TIMEOUT_SECONDS)
        if client1 is None:
            print("console-socket-test: FAIL - riscv-emu's own console port never came up - %s"
                  % diagnose_port_timeout(proc, stderr_path, "riscv-emu"))
            return 1

        # --- First client: read a little live output, then disconnect. ---
        before_gap_text = recv_for(client1, 1.0).decode("ascii", "replace")
        client1.close()
        before_gap_lines = extract_line_numbers(before_gap_text)
        print("console-socket-test: before disconnect, client 1 saw lines %r" % before_gap_lines)
        if len(before_gap_lines) < 2:
            print("console-socket-test: FAIL - expected at least 2 lines live before disconnecting, got %d" % len(before_gap_lines))
            ok = False

        # --- The gap: no client attached. The guest keeps writing - only
        # into the ring now, nothing lost the way QEMU's own equivalent
        # chardev would (see this script's own top comment). ---
        time.sleep(1.5)

        # --- Second client: replay of the whole ring, then live output
        # through to "done". ---
        client2 = socket.create_connection(("127.0.0.1", CONSOLE_PORT), timeout=5)
        after_reconnect_text = recv_for(client2, RUN_TIMEOUT_SECONDS).decode("ascii", "replace")
        client2.close()
        after_reconnect_lines = extract_line_numbers(after_reconnect_text)
        print("console-socket-test: after reconnecting, client 2 saw lines %r" % after_reconnect_lines)

        if not after_reconnect_lines:
            print("console-socket-test: FAIL - client 2 saw no lines at all after reconnecting")
            ok = False
        else:
            if after_reconnect_lines[0] != 0:
                print("console-socket-test: FAIL - client 2's own replay did not start at line 0 (ring lost the start of the run) - got %d" % after_reconnect_lines[0])
                ok = False
            expected = list(range(after_reconnect_lines[0], after_reconnect_lines[0] + len(after_reconnect_lines)))
            if after_reconnect_lines != expected:
                print("console-socket-test: FAIL - client 2's own lines are not a single, gap-free, strictly increasing run - expected %r" % expected)
                ok = False
            if "console-stream: done" not in after_reconnect_text:
                print("console-socket-test: FAIL - never saw \"console-stream: done\" - guest did not finish, or output was lost at the end")
                ok = False
            # The prefix check: everything client 1 saw live, before the
            # gap, must also appear (in the same order) at the start of
            # client 2's own replay - the ring must not have reordered or
            # dropped anything this guest's small total output (a few
            # hundred bytes, nowhere near the 128 KB default) ever wrote.
            if before_gap_lines and after_reconnect_lines[:len(before_gap_lines)] != before_gap_lines:
                print("console-socket-test: FAIL - client 2's own replay does not start with the exact lines client 1 saw live (%r vs %r)"
                      % (after_reconnect_lines[:len(before_gap_lines)], before_gap_lines))
                ok = False

        try:
            proc.wait(timeout=5)
            print("console-socket-test: guest finished and the process exited on its own: OK")
        except subprocess.TimeoutExpired:
            print("console-socket-test: FAIL - process did not exit within 5s of \"done\"")
            ok = False

        if ok:
            print("console-socket-test: PASS - output before, during (within the ring's own limit), and after the console gap all arrived, in order, with nothing missing")
        return 0 if ok else 1
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
        try:
            os.unlink(stderr_path)
        except OSError:
            pass


if __name__ == "__main__":
    sys.exit(main())
