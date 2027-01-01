#!/usr/bin/env python3
"""#72 triage (2026-12-30), regression test for --console-wait-ms: a
guest that halts near-instantly (examples/baremetal-hello) must not lose
any of its own output just because the one client that was ever going to
connect took a while to actually do it - consolesock_wait_for_client's
own compiled-in default (2000ms) is not a promise, only a convenience for
an ad-hoc run with nobody planning to connect at all; a caller that IS
planning to connect (UHP.Desktop, always; this test, deliberately slowly)
needs to be able to say so.

Confirmed directly, without --console-wait-ms (i.e. the old, fixed
2000ms-only behavior): a client connecting 3s after process start - well
within what a loaded CI machine's own process-spawn/first-connect latency
can plausibly cost - failed to connect at all, 10/10 runs, because the
whole process (guest run + consolesock_drain_and_close, both near-
instant with no client ever having connected) had already exited by
then. With --console-wait-ms 0 (what UHP.Desktop's RiscvEmuBoot.Build
now always passes - see its own remarks), the same deliberately-late
client gets the guest's full output every time instead.

Scenario: start riscv-emu with --console-wait-ms 0, deliberately wait
DELAY_SECONDS (3.0) before making the one and only connection attempt,
then read until a clean EOF. Repeated COUNT times (default 20) since the
whole point is "every time," not "usually.\""""
import os
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ELF = os.path.join(ROOT, "examples", "baremetal-hello", "hello.elf")
RISCV_EMU = os.path.join(ROOT, "riscv-emu.exe")
BASE_PORT = 42540
EXPECTED = b"hello from bare-metal RISC-V\r\ncount=0\r\ncount=1\r\ncount=2\r\ncount=3\r\ncount=4\r\n"
DELAY_SECONDS = 3.0
CONNECT_TIMEOUT_SECONDS = 10.0
COUNT = int(sys.argv[1]) if len(sys.argv) > 1 else 20


def popen_capturing_stderr(args, cwd):
    """See scripts/console-exit-race-test.py's own identical helper
    (issue #102) - stderr goes to a temp file instead of being thrown
    away, so diagnose_port_timeout below has something to show."""
    fd, stderr_path = tempfile.mkstemp(prefix="console-wait-late-client-stderr-")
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


def run_once(port):
    """Starts riscv-emu with --console-wait-ms 0 (no timeout for the
    first client - see this file's own top comment), deliberately waits
    DELAY_SECONDS before connecting at all, then reads until a clean EOF.
    Raises on any read/connect error, same as console-exit-race-test.py's
    own run_once - a connection failure here is itself the regression,
    not just a truncation."""
    proc, stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--console-port", str(port), "--console-wait-ms", "0", "--elf", ELF], ROOT)
    try:
        time.sleep(DELAY_SECONDS)
        try:
            sock = socket.create_connection(("127.0.0.1", port), timeout=CONNECT_TIMEOUT_SECONDS)
        except OSError as exc:
            raise RuntimeError("riscv-emu's own console port never came up (%s) - %s"
                                % (exc, diagnose_port_timeout(proc, stderr_path, "riscv-emu")))
        sock.settimeout(5)
        chunks = []
        while True:
            data = sock.recv(4096)
            if not data:
                break
            chunks.append(data)
        sock.close()
        proc.wait(timeout=5)
        return b"".join(chunks)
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
        print("console-wait-late-client-test: %s not built - run `make` first" % RISCV_EMU)
        return 1
    if not os.path.exists(ELF):
        print("console-wait-late-client-test: %s not built - run `make baremetal-hello` first" % ELF)
        return 1

    failures = 0
    for i in range(COUNT):
        port = BASE_PORT + i
        try:
            output = run_once(port)
        except Exception as exc:
            print("console-wait-late-client-test: run %d/%d: FAIL - %s" % (i + 1, COUNT, exc))
            failures += 1
            continue
        if output != EXPECTED:
            print("console-wait-late-client-test: run %d/%d: FAIL - got %r (expected %r)" % (i + 1, COUNT, output, EXPECTED))
            failures += 1

    if failures:
        print("console-wait-late-client-test: FAIL - %d/%d run(s), with a client connecting %.1fs late, lost or never delivered the guest's own full output" % (failures, COUNT, DELAY_SECONDS))
        return 1
    print("console-wait-late-client-test: PASS - all %d run(s) delivered the guest's own full output, even with the one client connecting %.1fs late" % (COUNT, DELAY_SECONDS))
    return 0


if __name__ == "__main__":
    sys.exit(main())
