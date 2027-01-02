#!/usr/bin/env python3
"""#72 triage (2026-12-30), regression test for the fix in this same PR:
a guest that exits very soon after the console client connects used to
be able to lose some or all of its own already-written UART output -
riscv-emu would close cs->client_sock (explicitly, in what is now
consolesock_drain_and_close, or implicitly via plain process exit)
while the OS still had some of consolesock_output's own already-send()'d
bytes in flight, which can turn the close into an RST instead of a
clean FIN; a client whose read races that RST can lose bytes that were
genuinely already sent, not just miss ones sent after the close.
Confirmed directly, before this PR's own fix: 1 run in 20 of exactly
this scenario (an isolated, repeated run of examples/baremetal-hello,
the fastest-exiting guest this repo has) truncated the guest's own
"hello from bare-metal RISC-V" banner - see this PR's own description
for the full isolated repro output.

Scenario: start riscv-emu running examples/baremetal-hello/hello.elf
(halts after writing a short, fixed banner - typically well under a
millisecond of guest time), connect a client immediately, and read
until a clean EOF (never a fixed-duration window - the whole point is
to prove the full banner arrives every time, not that it usually does
within some read budget). Repeated COUNT times (default 50, matching
this PR's own request) since the race is real but intermittent, not
deterministic on every single run.

--console-wait-ms 0 (added in the fix/console-wait-for-first-client PR,
see scripts/console-wait-late-client-test.py's own top comment) matches
what UHP.Desktop's RiscvEmuBoot.Build always passes now - the client
here connects near-instantly regardless, so this does not change what
this test is actually exercising, only keeps its command line realistic.
"""
import os
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ELF = os.path.join(ROOT, "examples", "baremetal-hello", "hello.elf")
RISCV_EMU = os.path.join(ROOT, "riscv-emu.exe")
BASE_PORT = 42440
EXPECTED = b"hello from bare-metal RISC-V\r\ncount=0\r\ncount=1\r\ncount=2\r\ncount=3\r\ncount=4\r\n"
STARTUP_TIMEOUT_SECONDS = 10.0
COUNT = int(sys.argv[1]) if len(sys.argv) > 1 else 50


def connect_retrying(host, port, timeout):
    """Connects for real, retrying the SAME eventual connection attempt
    on ECONNREFUSED (nobody listening yet) until it succeeds - never a
    separate connect-then-close probe first. consolesock_poll's own
    accept() always supersedes whatever client was there before (see
    its own doc comment) - a probe connection a caller then immediately
    closes is itself accepted as "the client" exactly like a real one,
    which can consume riscv-emu's one-client slot before the real
    connection ever gets a turn, especially against a guest that can
    finish within microseconds of the first accept(). scripts/
    console-socket-test.py's own wait_for_port (a real probe, then a
    separate real connection) is safe there only because that guest
    runs for several real seconds - never safe to reuse here."""
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            return socket.create_connection((host, port), timeout=0.5)
        except OSError:
            time.sleep(0.02)
    return None


def popen_capturing_stderr(args, cwd):
    """Same as subprocess.Popen(args, cwd=cwd, stdout=DEVNULL,
    stderr=DEVNULL) used to be here, except stderr goes to a temp file
    instead of being thrown away - see diagnose_port_timeout below for
    why (issue #102: a "port never came up" failure used to give no way
    to tell a merely slow start apart from an outright crash). Returns
    (proc, stderr_path); the caller unlinks stderr_path once done with
    it (see run_once's own finally block)."""
    fd, stderr_path = tempfile.mkstemp(prefix="console-exit-race-stderr-")
    stderr_file = os.fdopen(fd, "wb")
    try:
        proc = subprocess.Popen(args, cwd=cwd, stdout=subprocess.DEVNULL, stderr=stderr_file)
    finally:
        stderr_file.close()  # the child has its own duplicated handle
    return proc, stderr_path


def diagnose_timeout(proc, stderr_path, what):
    """Called the instant ANY wait in this script gives up - the
    startup (connect) wait below, or a later recv()/process-exit wait
    (issue #107: a recv() timeout has its own call site too, since a
    successful connect does not mean the rest of the run cannot still
    hang) - before this script's own cleanup ever touches the process,
    so this reports the process's real state at the moment of the
    timeout, not after this script has already terminated it itself.
    Distinguishes a merely slow/stuck process (still running - e.g.
    CI-runner contention, see issue #102, or a genuine hang in
    riscv-emu itself, see issue #107) from an outright crash (process
    already exited - e.g. a port collision with something else on the
    machine), and includes the exit code and the process's own last
    few stderr lines either way, so a future occurrence is never
    reduced to just "timed out" again with no further evidence."""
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


def run_once(port):
    """Starts riscv-emu, connects immediately (the one and only real
    connection - see connect_retrying's own remarks on why), reads
    until a clean EOF (recv() returning b"" - never an exception, if
    this PR's own fix works), and returns the full bytes actually
    received. Raises on any read error instead of swallowing it, since
    an RST showing up here at all - not just a truncation - is itself
    exactly the regression this test exists to catch."""
    proc, stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--console-port", str(port), "--console-wait-ms", "0", "--elf", ELF], ROOT)
    try:
        sock = connect_retrying("127.0.0.1", port, STARTUP_TIMEOUT_SECONDS)
        if sock is None:
            raise RuntimeError("riscv-emu's own console port never came up - %s"
                                % diagnose_timeout(proc, stderr_path, "riscv-emu"))
        sock.settimeout(5)
        chunks = []
        try:
            while True:
                data = sock.recv(4096)
                if not data:
                    break
                chunks.append(data)
        except socket.timeout:
            received = b"".join(chunks)
            raise RuntimeError(
                "timed out waiting for more output - %d/%d byte(s) of the guest's own "
                "expected output had arrived so far (%r) - %s"
                % (len(received), len(EXPECTED), received, diagnose_timeout(proc, stderr_path, "riscv-emu")))
        sock.close()
        received = b"".join(chunks)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            raise RuntimeError(
                "socket closed cleanly (%d/%d byte(s) received, %r) but the process itself "
                "did not exit within 5s of that - %s"
                % (len(received), len(EXPECTED), received, diagnose_timeout(proc, stderr_path, "riscv-emu")))
        return received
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


def main():
    if not os.path.exists(RISCV_EMU):
        print("console-exit-race-test: %s not built - run `make` first" % RISCV_EMU)
        return 1
    if not os.path.exists(ELF):
        print("console-exit-race-test: %s not built - run `make baremetal-hello` first" % ELF)
        return 1

    failures = 0
    for i in range(COUNT):
        port = BASE_PORT + i
        time.sleep(0.1)
        try:
            output = run_once(port)
        except Exception as exc:
            print("console-exit-race-test: run %d/%d: FAIL - %s" % (i + 1, COUNT, exc))
            failures += 1
            continue
        if output != EXPECTED:
            print("console-exit-race-test: run %d/%d: FAIL - got %r (expected %r)" % (i + 1, COUNT, output, EXPECTED))
            failures += 1

    if failures:
        print("console-exit-race-test: FAIL - %d/%d run(s) lost or never delivered the guest's own full output" % (failures, COUNT))
        return 1
    print("console-exit-race-test: PASS - all %d run(s) delivered the guest's own full output, in full, every time" % COUNT)
    return 0


if __name__ == "__main__":
    sys.exit(main())
