#!/usr/bin/env python3
"""#72 triage (2026-12-30): a SMOKE test, not a regression test - unlike
scripts/console-exit-race-test.py's own guest-exit race, this one does
NOT reproduce any observable difference between consolesock_poll's
shutdown()-before-closesocket() fix (its own "superseded by a new
connection" path) and the plain closesocket() that used to be there:
tried both the plain "old client never reads, several lines
accumulate unread" shape and a variant where the old client ALSO sends
the server a few bytes it never reads back (the classic trigger for a
closesocket()-turns-into-RST on many TCP stacks) - every single run,
with or without the fix, drained the old client to a clean EOF. The
mechanism that reliably DOES turn a close into an RST in this codebase
(confirmed directly, same #72 triage) is specific to the whole PROCESS
exiting abruptly right after - see consolesock_drain_and_close's own
doc comment - not an ordinary in-process closesocket() while the
process keeps running, which this codebase's own TCP stack appears to
still complete gracefully in the background regardless. The fix itself
is kept anyway (cheap, structurally symmetric with
consolesock_drain_and_close, and can only help) - this test exists to
honestly confirm it is defensive, not to claim it closes a demonstrated
gap, and to catch a REAL future regression in the superseded-client
path (an outright crash, a hang, a wrong exception) even though it
cannot currently distinguish "fixed" from "unfixed" here.

Scenario: connect client 1, let several lines accumulate WITHOUT ever
reading them, also send the server a few bytes it never reads back,
then connect client 2 (triggers the supersede). client 1 must then be
able to read everything it was ever sent, ending in a clean EOF - never
an exception. Repeated COUNT times (default 20).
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
BASE_PORT = 42490
STARTUP_TIMEOUT_SECONDS = 10.0
COUNT = int(sys.argv[1]) if len(sys.argv) > 1 else 20
LINE_RE = re.compile(r"console-stream: line (\d+)\r\n")


def connect_retrying(host, port, timeout):
    """See scripts/console-exit-race-test.py's own identical helper for
    why this is a direct, retried real connect - never a connect-then-
    close probe first."""
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            return socket.create_connection((host, port), timeout=0.5)
        except OSError:
            time.sleep(0.02)
    return None


def popen_capturing_stderr(args, cwd):
    """See scripts/console-exit-race-test.py's own identical helper
    (issue #102) - stderr goes to a temp file instead of being thrown
    away, so diagnose_port_timeout below has something to show."""
    fd, stderr_path = tempfile.mkstemp(prefix="console-supersede-stderr-")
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
    proc, stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--console-port", str(port), "--elf", ELF], ROOT)
    try:
        client1 = connect_retrying("127.0.0.1", port, STARTUP_TIMEOUT_SECONDS)
        if client1 is None:
            raise RuntimeError("riscv-emu's own console port never came up - %s"
                                % diagnose_port_timeout(proc, stderr_path, "riscv-emu"))

        # Let several lines accumulate WITHOUT reading any of them - they
        # sit unread in client 1's own kernel receive buffer the whole
        # time, exactly the condition this test exists to exercise.
        time.sleep(1.0)

        # Also send a few bytes the SERVER never reads back (the classic
        # trigger for closesocket() turning into an RST on many TCP
        # stacks is unread RECEIVED data on the socket being closed, not
        # unread data on the far end) - sent right before triggering the
        # supersede, to leave as little time as possible for
        # consolesock_poll's own input-drain loop to read them first.
        client1.sendall(b"x" * 8)

        client2 = connect_retrying("127.0.0.1", port, 5)
        if client2 is None:
            raise RuntimeError("second connection (the supersede) never succeeded - %s"
                                % diagnose_port_timeout(proc, stderr_path, "riscv-emu"))

        # client1 is now superseded - drain whatever it was actually
        # sent, to a clean EOF. Any exception here is the regression.
        client1.settimeout(5)
        chunks = []
        while True:
            data = client1.recv(4096)
            if not data:
                break
            chunks.append(data)
        client1.close()
        client2.close()
        # The guest (console-stream) is still running at this point - it
        # writes for several real seconds, regardless of how many
        # clients have come and gone - so unlike
        # scripts/console-exit-race-test.py's own fast-exiting guest,
        # there is no "process exits on its own" step to wait for here;
        # the finally block below terminates it.
        lines = [int(m.group(1)) for m in LINE_RE.finditer(b"".join(chunks).decode("ascii", "replace"))]
        if not lines:
            raise RuntimeError("superseded client 1 drained to EOF cleanly but never saw any of its own already-sent lines")
        return lines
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
        print("console-supersede-test: %s not built - run `make` first" % RISCV_EMU)
        return 1
    if not os.path.exists(ELF):
        print("console-supersede-test: %s not built - run `make console-stream` first" % ELF)
        return 1

    failures = 0
    for i in range(COUNT):
        port = BASE_PORT + i
        try:
            lines = run_once(port)
            print("console-supersede-test: run %d/%d: OK - superseded client 1 drained to a clean EOF, saw lines %r" % (i + 1, COUNT, lines))
        except Exception as exc:
            print("console-supersede-test: run %d/%d: FAIL - %s" % (i + 1, COUNT, exc))
            failures += 1

    if failures:
        print("console-supersede-test: FAIL - %d/%d run(s) could not cleanly drain a superseded client" % (failures, COUNT))
        return 1
    print("console-supersede-test: PASS - all %d run(s) drained a superseded client to a clean EOF, every time" % COUNT)
    return 0


if __name__ == "__main__":
    sys.exit(main())
