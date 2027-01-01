#!/usr/bin/env python3
"""vision/VISION.md roadmap item 3, M3's own automated verification
(`make gdb-test`): the identical scenario - breakpoint on main, continue,
read registers, continue to completion - run through lldb (LLVM's own
gdb-remote client) against BOTH riscv-emu's own GDB stub (--gdb
--gdb-wait) and real qemu-system-riscv64's own (-gdb tcp::<port> -S),
diffing the register values each side reports at the breakpoint stop -
the same differential-testing principle every other guest program in
this repo already follows (see Makefile's compare/baremetal-compare),
just driven through the GDB protocol instead of comparing stdout.

Also (roadmap item 3b): attaching to an already-running riscv-emu guest
(no --gdb-wait), and attaching a SECOND time after detaching - pure
riscv-emu protocol-level checks via a minimal raw RSP client, not a
differential comparison against QEMU, since this is riscv-emu's own new
behavior being verified directly (see run_attach_while_running_scenario).

Skips (prints why, exits 0 - not a failure) rather than fails outright
if lldb or qemu-system-riscv64 are not on PATH - CI may not always have
both, and this is the one test in the suite that needs an actual
external debugger client, not just riscv-emu and QEMU themselves. The
attach-while-running scenario needs neither (it speaks RSP directly),
so it always actually runs rather than skipping.
"""
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ELF = os.path.join(ROOT, "examples", "baremetal-hello", "hello.elf")
SPIN_ELF = os.path.join(ROOT, "examples", "attach-spin", "spin.elf")
RISCV_EMU = os.path.join(ROOT, "riscv-emu.exe")
RISCV_EMU_PORT = 42424
QEMU_PORT = 42425
ATTACH_PORT = 42426
# Generous, not tight: a loaded CI runner (this step follows the rest of
# `make test-all`, including the slower kernel-boot-shaped tests) can
# take noticeably longer than this same scenario does on a quiet dev
# machine for every one of these - confirmed directly (CI's own first
# run of this test timed out waiting on the child process with the
# previous, tighter values).
LLDB_TIMEOUT_SECONDS = 60
PROCESS_EXIT_TIMEOUT_SECONDS = 20
# How long to poll wait_for_port for before giving up - generous for the
# same loaded-CI-runner reason as LLDB_TIMEOUT_SECONDS above, even though
# a real wait is almost always near-instant (see wait_for_port's own
# comment for what used to make a plain connect-and-close probe unsafe
# here, and why it no longer is).
STARTUP_TIMEOUT_SECONDS = 10.0


def wait_for_port(host, port, timeout):
    """Polls host:port with a real TCP connect, closing it again
    immediately, until it succeeds or timeout elapses - true readiness,
    not a guess. This used to be unsafe for riscv-emu's own GDB stub,
    which accepted exactly one connection, ever (see src/gdbstub.c's old
    top comment): a probe that succeeded would itself BE that one
    connection, leaving a real client's attempt right after it with
    nothing left to accept (confirmed directly: lldb hung waiting for a
    stop-reply that was never coming, from a session already silently
    closed out from under it). Both the repeated-attach support AND the
    GDB_SESSION_EMPTY distinction (gdbstub.c's own gdbstub_session) added
    together specifically make a bare connect-then-close safe now: it is
    never treated as a real debugger attaching and leaving, so it can
    never wake a --gdb-wait target early or consume the one session an
    old-style stub only ever served once. Real QEMU's own gdbstub has
    never had either limitation, so this was always safe for it."""
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            probe = socket.create_connection((host, port), timeout=0.5)
            probe.close()
            return True
        except OSError:
            time.sleep(0.05)
    return False


def popen_capturing_stderr(args, cwd):
    """See scripts/console-exit-race-test.py's own identical helper
    (issue #102) - stderr goes to a temp file instead of being thrown
    away, so diagnose_port_timeout below has something to show."""
    fd, stderr_path = tempfile.mkstemp(prefix="gdb-test-stderr-")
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
    lines either way. `what` names whichever process is being waited on
    here (riscv-emu's own GDB stub, or real QEMU's) - the same
    diagnostic applies to either."""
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


def rsp_frame(payload):
    checksum = sum(payload.encode()) & 0xff
    return ("$%s#%02x" % (payload, checksum)).encode()


def rsp_roundtrip(sock, payload, timeout=5.0):
    """Sends one RSP packet and returns the stub's own reply payload
    (without the leading '$'/trailing checksum), or None if no complete
    reply arrived within timeout. Tolerant of the leading '+' ack byte
    the stub sends before its real reply (see src/gdbstub.c's own
    gdb_recv_unit) - this is a minimal client for exactly the packets
    run_attach_while_running_scenario below sends, not a general RSP
    implementation."""
    sock.settimeout(timeout)
    sock.sendall(rsp_frame(payload))
    buf = b""
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            chunk = sock.recv(4096)
        except socket.timeout:
            break
        if not chunk:
            break
        buf += chunk
        if re.search(rb"\$[^#]*#[0-9a-fA-F]{2}", buf):
            break
    m = re.search(rb"\$([^#]*)#[0-9a-fA-F]{2}", buf)
    return m.group(1).decode(errors="replace") if m else None


def run_attach_while_running_scenario():
    """roadmap item 3b: without --gdb-wait, riscv-emu's own guest runs
    immediately - examples/attach-spin/spin.elf spins for a couple of
    real seconds specifically so this has a reliable window to attach
    within (examples/baremetal-hello/hello.elf finishes in ~2500
    instructions - confirmed directly via --dump - nowhere near enough
    real time for this). Confirms: attaching while running stops the
    target and answers '?' with S02 (SIGINT - the conventional "stopped
    because you just attached" reason, not a real trap, matching a real
    gdbserver's own "--attach"); 'D' detaches cleanly (OK) and the target
    resumes; a SECOND attach after that works identically, not just the
    first one; 'k' ends the whole emulation (the process actually exits
    on its own, not just because this function's own cleanup kills it)."""
    if not os.path.exists(RISCV_EMU):
        print("gdb-test: %s not built - run `make` first" % RISCV_EMU)
        return 1
    if not os.path.exists(SPIN_ELF):
        print("gdb-test: %s not built - run `make attach-spin` first" % SPIN_ELF)
        return 1

    proc, stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--deterministic-time", "--gdb", str(ATTACH_PORT), "--elf", SPIN_ELF], ROOT)
    ok = True
    try:
        if not wait_for_port("127.0.0.1", ATTACH_PORT, STARTUP_TIMEOUT_SECONDS):
            print("gdb-test: FAIL - riscv-emu's own GDB port never came up (attach-while-running scenario) - %s"
                  % diagnose_port_timeout(proc, stderr_path, "riscv-emu"))
            return 1

        sock1 = socket.create_connection(("127.0.0.1", ATTACH_PORT), timeout=5)
        reply1 = rsp_roundtrip(sock1, "?")
        print("gdb-test: attach-while-running: first attach '?' -> %r (expected S02)" % reply1)
        if reply1 != "S02":
            print("gdb-test: FAIL - expected S02 (SIGINT) on first attach")
            ok = False
        detach1 = rsp_roundtrip(sock1, "D")
        if detach1 != "OK":
            print("gdb-test: FAIL - expected OK for D (detach), got %r" % detach1)
            ok = False
        sock1.close()

        time.sleep(0.2)  # let the target actually resume before reattaching

        sock2 = socket.create_connection(("127.0.0.1", ATTACH_PORT), timeout=5)
        reply2 = rsp_roundtrip(sock2, "?")
        print("gdb-test: attach-while-running: repeated (second) attach '?' -> %r (expected S02)" % reply2)
        if reply2 != "S02":
            print("gdb-test: FAIL - expected S02 on a REPEATED attach")
            ok = False
        sock2.sendall(rsp_frame("k"))  # no reply expected, per RSP
        sock2.close()

        try:
            proc.wait(timeout=5)
            print("gdb-test: 'k' ended the whole emulation on its own: OK")
        except subprocess.TimeoutExpired:
            print("gdb-test: FAIL - 'k' did not end the emulation within 5s")
            ok = False

        if ok:
            print("gdb-test: attach-while-running + repeated attach: riscv-emu matches the expected gdbserver-style --attach protocol")
        return 0 if ok else 1
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=PROCESS_EXIT_TIMEOUT_SECONDS)
        except subprocess.TimeoutExpired:
            proc.kill()
        try:
            os.unlink(stderr_path)
        except OSError:
            pass


def run_lldb(port, reg_names):
    """target create + gdb-remote + breakpoint on main + continue +
    register read + three SOURCE-level steps (hello.c's own for loop,
    reached after exactly three - see hello.c's own line numbers) +
    read the loop's own local variable + delete the breakpoint +
    continue to completion, all in one lldb batch (-o ...) invocation -
    the exact scenario this milestone's own verification step
    describes. Source-level stepping and reading a real local variable
    (not just raw registers) only works because examples/baremetal-hello
    is built with -g -O0 (see Makefile's own BAREMETAL_FLAGS) - the
    compiler has to emit line/variable debug info for lldb to show any
    of this. Returns (returncode, combined stdout+stderr transcript) -
    the caller decides whether an empty/unexpected transcript means lldb
    itself is not usable in this environment (see is_lldb_output_sane)
    rather than a real comparison failure."""
    elf_posix = ELF.replace("\\", "/")
    cmds = [
        'target create "%s"' % elf_posix,
        "gdb-remote 127.0.0.1:%d" % port,
        "breakpoint set --name main",
        "continue",
        "register read %s" % " ".join(reg_names),
        "next",
        "next",
        "next",
        "frame variable i",
        "breakpoint delete 1",
        "continue",
    ]
    args = ["lldb", "-b"]
    for c in cmds:
        args += ["-o", c]
    result = subprocess.run(args, capture_output=True, text=True, timeout=LLDB_TIMEOUT_SECONDS)
    return result.returncode, result.stdout + result.stderr


def is_lldb_output_sane(output):
    """False means lldb ran (no exception, no timeout) but produced
    nothing resembling a real interactive session - confirmed to happen
    on at least one real CI runner despite lldb being found on PATH and
    exiting 0 with completely empty stdout+stderr, cause unconfirmed
    (quite possibly something about lldb's own Windows build needing a
    real console/display that a CI job's own non-interactive session
    does not have). Treated the same as "lldb not found" - a skip, not
    a failure - rather than guessing further at environments this was
    never going to be tested against directly."""
    return "(lldb)" in output


def extract_values(lldb_output, reg_names):
    values = {}
    for name in reg_names:
        m = re.search(r"^\s*%s\s*=\s*(0x[0-9a-fA-F]+)" % re.escape(name), lldb_output, re.MULTILINE)
        if not m:
            print("gdb-test: could not find register '%s' in lldb's own output:\n%s" % (name, lldb_output))
            sys.exit(1)
        values[name] = int(m.group(1), 16)
    return values


def extract_variable(lldb_output, name):
    """Pulls an integer value out of lldb's own "frame variable <name>"
    reply, e.g. "(uint32_t) i = 0" -> 0. Exits with the full transcript
    printed if the variable could not be read at all (source-level
    debug info missing or broken - a real failure, not a value
    mismatch)."""
    m = re.search(r"\)\s*%s\s*=\s*(-?\d+)" % re.escape(name), lldb_output)
    if not m:
        print("gdb-test: could not read local variable '%s' from lldb's own output (source-level debug info broken?):\n%s" % (name, lldb_output))
        sys.exit(1)
    return int(m.group(1))


def main():
    if not os.path.exists(RISCV_EMU):
        print("gdb-test: %s not built - run `make` first" % RISCV_EMU)
        return 1

    # Always runs - needs neither lldb nor QEMU, since it verifies
    # riscv-emu's own new behavior directly rather than comparing
    # against anything else. Everything below this is the pre-existing
    # lldb-driven differential scenario, which does skip (not fail) when
    # either optional tool is missing.
    overall_ok = (run_attach_while_running_scenario() == 0)

    if shutil.which("lldb") is None:
        print("gdb-test: lldb not found on PATH - skipping the differential (lldb-driven) scenario (install LLVM's lldb to run it locally; CI may not always have it either)")
        return 0 if overall_ok else 1
    qemu = shutil.which("qemu-system-riscv64")
    if qemu is None:
        print("gdb-test: qemu-system-riscv64 not found on PATH - skipping the differential scenario (nothing to differentially compare riscv-emu's own GDB stub against)")
        return 0 if overall_ok else 1
    if not os.path.exists(ELF):
        print("gdb-test: %s not built - run `make baremetal-hello` first" % ELF)
        return 1

    # --- riscv-emu leg: plain x1/x2/x10/pc, matching this stub's own
    # target.xml (see src/gdbstub.c's build_target_xml). ---
    riscv_proc, riscv_stderr_path = popen_capturing_stderr(
        [RISCV_EMU, "--deterministic-time", "--gdb", str(RISCV_EMU_PORT), "--gdb-wait", "--elf", ELF], ROOT)
    try:
        if not wait_for_port("127.0.0.1", RISCV_EMU_PORT, STARTUP_TIMEOUT_SECONDS):
            print("gdb-test: FAIL - riscv-emu's own GDB port never came up (differential scenario) - %s"
                  % diagnose_port_timeout(riscv_proc, riscv_stderr_path, "riscv-emu"))
            return 1
        riscv_rc, riscv_out = run_lldb(RISCV_EMU_PORT, ["x1", "x2", "x10", "pc"])
    finally:
        # By this point the guest has already run to completion and
        # exited on its own (confirmed by the "continue" at the end of
        # run_lldb's own command list) in the common case - this is a
        # safety net for a slower CI runner, or lldb's own session not
        # having finished cleanly, not the expected path. A bare
        # riscv_proc.wait() with no terminate() first (what this used to
        # be) raised TimeoutExpired straight out of this finally block on
        # a loaded CI runner, which discards whatever exception (if any)
        # was already propagating and replaces it with a confusing
        # unrelated traceback - terminate() first, same as the QEMU leg
        # below already does, so a plain timeout here is never fatal.
        riscv_proc.terminate()
        try:
            riscv_proc.wait(timeout=PROCESS_EXIT_TIMEOUT_SECONDS)
        except subprocess.TimeoutExpired:
            riscv_proc.kill()
        try:
            os.unlink(riscv_stderr_path)
        except OSError:
            pass

    if not is_lldb_output_sane(riscv_out):
        print("gdb-test: lldb ran (exit %d) but produced no real session output in this environment - skipping, not failing (see is_lldb_output_sane's own remarks):\n%s"
              % (riscv_rc, riscv_out))
        return 0 if overall_ok else 1

    # --- QEMU leg: real ABI register names (ra/sp/a0/pc) - QEMU's own
    # gdbstub reports a different target.xml than ours, but the same
    # standard GDB register NUMBERING underneath (x1=ra, x2=sp, x10=a0,
    # 32=pc), which is what is actually being compared here, just read
    # through each side's own names. ---
    qemu_proc, qemu_stderr_path = popen_capturing_stderr(
        [qemu, "-M", "virt", "-bios", "none", "-kernel", ELF, "-nographic", "-no-reboot",
         "-gdb", "tcp::%d" % QEMU_PORT, "-S"], ROOT)
    try:
        if not wait_for_port("127.0.0.1", QEMU_PORT, STARTUP_TIMEOUT_SECONDS):
            print("gdb-test: FAIL - QEMU's own GDB port never came up - %s"
                  % diagnose_port_timeout(qemu_proc, qemu_stderr_path, "QEMU"))
            return 1
        qemu_rc, qemu_out = run_lldb(QEMU_PORT, ["ra", "sp", "a0", "pc"])
    finally:
        qemu_proc.terminate()
        try:
            qemu_proc.wait(timeout=PROCESS_EXIT_TIMEOUT_SECONDS)
        except subprocess.TimeoutExpired:
            qemu_proc.kill()
        try:
            os.unlink(qemu_stderr_path)
        except OSError:
            pass

    if not is_lldb_output_sane(qemu_out):
        print("gdb-test: lldb ran (exit %d) but produced no real session output against QEMU - skipping, not failing:\n%s"
              % (qemu_rc, qemu_out))
        return 0 if overall_ok else 1

    riscv_vals = extract_values(riscv_out, ["x1", "x2", "x10", "pc"])
    qemu_vals = extract_values(qemu_out, ["ra", "sp", "a0", "pc"])

    pairs = [("x1", "ra"), ("x2", "sp"), ("x10", "a0"), ("pc", "pc")]
    ok = True
    for riscv_name, qemu_name in pairs:
        rv, qv = riscv_vals[riscv_name], qemu_vals[qemu_name]
        status = "OK" if rv == qv else "MISMATCH"
        print("gdb-test: %-4s riscv-emu=0x%016x qemu=0x%016x %s" % (riscv_name, rv, qv, status))
        if rv != qv:
            ok = False

    # The actual regression this milestone's own stack-alignment fix
    # (link.ld's own ALIGN(16) before .bss) guards against: sp must be
    # 16-byte aligned per the RISC-V calling convention at any call
    # boundary - confirmed BROKEN before that fix (sp = 0x8000225f, not
    # even close), on both sides identically (same ELF, same linker
    # output - QEMU is not a second opinion here, just confirming this
    # script reads the right register).
    for label, sp in (("riscv-emu", riscv_vals["x2"]), ("qemu", qemu_vals["sp"])):
        aligned = (sp & 0xf) == 0
        print("gdb-test: %-9s sp=0x%016x 16-byte aligned: %s" % (label, sp, aligned))
        if not aligned:
            ok = False

    # Source-level stepping + a real local variable (hello.c's own loop
    # counter `i`, read via "frame variable" after three source-level
    # "next" steps from the breakpoint on main - see run_lldb's own
    # remarks) - needs -g -O0 debug info to work at all, not just
    # matching values.
    riscv_i = extract_variable(riscv_out, "i")
    qemu_i = extract_variable(qemu_out, "i")
    i_status = "OK" if riscv_i == qemu_i else "MISMATCH"
    print("gdb-test: i    riscv-emu=%d qemu=%d %s" % (riscv_i, qemu_i, i_status))
    if riscv_i != qemu_i:
        ok = False

    if not ok:
        print("gdb-test: FAIL - register/variable/alignment state differs between riscv-emu and QEMU, or sp is misaligned")
        return 1
    print("gdb-test: riscv-emu matches QEMU (registers, a source-level local variable, and sp alignment, all at the breakpoint stop on main)")
    return 0 if overall_ok else 1


if __name__ == "__main__":
    sys.exit(main())
