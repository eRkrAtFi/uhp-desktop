# riscv-emu - build with the portable GCC in ../tools/w64devkit for the C
# interpreter, and with LLVM (clang/lld/llvm-objcopy) for RISC-V guest test
# programs, since no GNU RISC-V cross toolchain is installed on this host.
CC       ?= gcc
CFLAGS   ?= -std=c99 -O2 -Wall -Wextra -Wpedantic
# --version's own output (Engines page, Phase 6) - "v*" tag match and
# "always"/"dirty" flags mirror QemuManager.csproj's own
# SetVersionFromGitTag/SetSourceRevisionId targets exactly, since both
# projects share one repo's tag history and must never pick up the
# unrelated guest-images-v* tags that also exist in it. ContinueOnError
# has no Makefile equivalent needed here - `|| echo unknown` already
# covers a missing git/shallow clone/no tags yet the same way those MSBuild
# targets' own ContinueOnError="true" does.
GIT_VERSION := $(shell git describe --tags --match "v*" --always --dirty 2>/dev/null || echo unknown)
GIT_COMMIT  := $(shell git rev-parse --short HEAD 2>/dev/null || echo unknown)
CFLAGS   += -DRISCV_EMU_VERSION=\"$(GIT_VERSION)\" -DRISCV_EMU_COMMIT=\"$(GIT_COMMIT)\"
# Resolved through PATH, not a baked-in absolute path: a direct /c/...
# path inside a recipe resolves inconsistently depending on what spawned
# this make (w64devkit's sh translates it one way when make itself was
# launched from an MSYS/git-bash parent, and differently when launched
# fresh from PowerShell/cmd) - same reason emu86's Makefile resolves gcc
# and nasm through PATH rather than a literal path. Add LLVM's and QEMU's
# directories to PATH before invoking make.
CLANG    ?= clang
OBJCOPY  ?= llvm-objcopy
QEMU     ?= qemu-system-riscv64

# rv64im, no C (compressed) extension: Phase 1's decoder only understands
# full 32-bit encodings. -mno-relax keeps codegen deterministic across
# rebuilds; it has no effect on correctness either way.
GUEST_FLAGS := --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mno-relax \
               -nostdlib -static -Wl,-T,tests/link.ld

SRC := src/cpu.c src/devices.c src/main.c src/net.c src/dtb.c src/gdbstub.c src/consolesock.c
HDR := src/emu.h src/sockcompat.h
BIN := riscv-emu.exe
# virtio-net's user-mode NAT backend (src/net.c): Winsock for the actual
# sockets, IP Helper for ICMP (IcmpSendEcho2 - real raw ICMP needs admin
# on Windows, which this project cannot assume the user has; the IP
# Helper API is the same mechanism ping.exe itself uses and needs no
# elevation) - Windows only; POSIX needs no extra libs for its own plain
# BSD sockets, and ping is a clean no-op there for now (see net.c's own
# net_handle_icmp remarks). $(OS) is the standard GNU Make idiom for this
# (set to "Windows_NT" by the environment on Windows, unset everywhere
# else) - not uname, which this Makefile has never needed before and
# which is not reliably on PATH in every Windows shell this is invoked
# from (see this file's own remarks on resolving tools through PATH).
ifeq ($(OS),Windows_NT)
NET_LIBS := -lws2_32 -liphlpapi
# winmm: timeBeginPeriod, so WFI's real-time sleep (src/cpu.c) actually
# gets the ~1ms granularity it asks for instead of Windows' default
# ~15.6ms system timer tick - see realtime_clock_init's own comment.
NET_LIBS += -lwinmm
else
NET_LIBS :=
# integration-compare's own diff <(...) <(...) is bash process
# substitution - Debian/Ubuntu's default /bin/sh is dash, which
# rejects it ("Syntax error: ( unexpected"). Whatever make already
# resolves to on Windows handles it today without an explicit
# override, so this stays POSIX-only.
SHELL := /bin/bash
endif

# cpu.c's own FPU instructions (sqrt/fmin/fmax and float variants) are
# glibc's libm, not libc - MinGW links them in implicitly (confirmed by
# this project having never needed -lm until it was first built on
# Linux), so this was never missing on Windows; harmless there either
# way since MinGW's own libm is just an empty/already-satisfied stub.
LIBM := -lm

all: $(BIN)

$(BIN): $(SRC) $(HDR)
	$(CC) $(CFLAGS) -o $@ $(SRC) $(NET_LIBS) $(LIBM)

# Produces both the ELF (what QEMU's -kernel loads, respecting its own
# header for the entry address) and a flat binary at the same link address
# (what our own loader expects, since it does not parse ELF yet).
tests/%.elf: tests/%.S tests/link.ld
	$(CLANG) $(GUEST_FLAGS) -fuse-ld=lld -o $@ $<

tests/%.bin: tests/%.elf
	$(OBJCOPY) -O binary $< $@

# boot/firmware.bin/.elf are a real guest program too (Linux's M-mode
# firmware stand-in - see boot/firmware.S), built the same way as
# tests/*.S but against boot/firmware.ld's link address instead of
# tests/link.ld's. Without this rule, editing firmware.S silently kept
# running the previous binary with no error at all - confirmed the hard
# way, costing a real debugging session chasing a "stuck in M-mode" freeze
# that was actually just a stale firmware.bin (see README's "Phase 5,
# finished" section).
boot/firmware.elf: boot/firmware.S boot/firmware.ld
	$(CLANG) --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mno-relax \
	         -nostdlib -static -Wl,-T,boot/firmware.ld -fuse-ld=lld -o $@ $<

boot/firmware.bin: boot/firmware.elf
	$(OBJCOPY) -O binary $< $@

firmware: boot/firmware.bin

# vision/VISION.md roadmap item 3, M1: a tiny bare-metal example program,
# no kernel/firmware/SBI involved at all - built with its own linker
# script (examples/baremetal-hello/link.ld), not tests/link.ld, since
# nothing here is a differential-against-a-flat-binary test the way
# tests/*.S are.
# -mcmodel=medany: same reason tests/virtio_test.c's own VIRTIO_FLAGS
# needs it - this is a C file, and the default code model's gp-relative
# addressing for globals/string literals cannot be resolved without a
# real gp-initializing crt0, which this freestanding environment has
# none of (confirmed the identical way: R_RISCV_HI20 out of range
# without it).
# -g -O0: this example exists to be debugged (vision/VISION.md roadmap
# item 3's own GDB stub work) - without them lldb has no source lines or
# local variables to show at all, only raw disassembly. -O0 (not -Og)
# keeps the control flow exactly as written, line for line, with no
# optimizer reordering a step/next command could ever look confusing
# next to.
BAREMETAL_FLAGS := --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mcmodel=medany -mno-relax \
                    -g -O0 -nostdlib -static -Wl,-T,examples/baremetal-hello/link.ld

examples/baremetal-hello/hello.elf: examples/baremetal-hello/start.S examples/baremetal-hello/hello.c examples/baremetal-hello/link.ld
	$(CLANG) $(BAREMETAL_FLAGS) -fuse-ld=lld -o $@ examples/baremetal-hello/start.S examples/baremetal-hello/hello.c

baremetal-hello: examples/baremetal-hello/hello.elf

# roadmap item 3b's own example: a bare-metal program that just spins
# for a few seconds (LOOP_ITERATIONS, calibrated - see spin.c's own
# comment) instead of finishing almost instantly like hello.elf above
# (confirmed directly: hello.elf runs in ~2500 instructions, nowhere
# near long enough in real wall-clock time for scripts/gdb-test.py's
# own "attach to an already-running guest" scenario to reliably land a
# connection before the guest is already done). Same build flags as
# baremetal-hello, its own linker script.
examples/attach-spin/spin.elf: examples/attach-spin/start.S examples/attach-spin/spin.c examples/attach-spin/link.ld
	$(CLANG) --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mcmodel=medany -mno-relax \
	         -g -O0 -nostdlib -static -Wl,-T,examples/attach-spin/link.ld -fuse-ld=lld \
	         -o $@ examples/attach-spin/start.S examples/attach-spin/spin.c

attach-spin: examples/attach-spin/spin.elf

# #71/#72 Phase 2 PR (c)'s own example: see stream.c's own comment for
# why this writes continuously for several real seconds rather than
# finishing quickly. Same build flags/linker-script convention as
# attach-spin above.
examples/console-stream/stream.elf: examples/console-stream/start.S examples/console-stream/stream.c examples/console-stream/link.ld
	$(CLANG) --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mcmodel=medany -mno-relax \
	         -g -O0 -nostdlib -static -Wl,-T,examples/console-stream/link.ld -fuse-ld=lld \
	         -o $@ examples/console-stream/start.S examples/console-stream/stream.c

console-stream: examples/console-stream/stream.elf

# M2's own differential test: the identical ELF, loaded by our own --elf
# (PT_LOAD/e_entry, no firmware/kernel) vs real qemu-system-riscv64's
# ELF loader (-bios none -kernel <elf> respects e_entry regardless of
# our own --elf flag existing - see tests/link.ld's own comment on this).
# build-baremetal-*.out already matches /riscv-emu/build-*.out in
# .gitignore - no new ignore entry needed.
baremetal-compare: $(BIN) examples/baremetal-hello/hello.elf
	@./$(BIN) --deterministic-time --elf examples/baremetal-hello/hello.elf > build-baremetal-riscv-emu.out
	@-$(QEMU) -M virt -bios none -kernel examples/baremetal-hello/hello.elf -nographic -no-reboot > build-baremetal-qemu.out 2>/dev/null
	@diff -u build-baremetal-riscv-emu.out build-baremetal-qemu.out && echo "riscv-emu matches QEMU (bare-metal ELF)"

# M3's own differential test: the same breakpoint-on-main/continue/
# register-read scenario driven through lldb against riscv-emu's own
# GDB stub and against real QEMU's, plus (roadmap item 3b) an attach-
# while-already-running + repeated-attach scenario against riscv-emu's
# own stub alone - see scripts/gdb-test.py's own top comment. Skips
# cleanly (exit 0) if lldb or qemu-system-riscv64 are not on PATH,
# rather than failing the whole suite over a missing optional tool.
# Folded into test-all despite that skip (test-all's own promise is
# "everything here failed or didn't", with no silent skips, which this
# used to be excluded over) - CI's own skip (README's own Status
# section: choco's lldb crashes on GitHub's Windows runner) is
# unaffected either way, and this is real regression coverage for
# everyone running test-all locally, where lldb works.
gdb-test: $(BIN) examples/baremetal-hello/hello.elf examples/attach-spin/spin.elf
	python3 scripts/gdb-test.py

# #71/#72 Phase 2 PR (c): riscv-emu's own --console-port ring buffer -
# output written before a client disconnects, while it is gone (within
# the buffer's own limit), and after a later client reconnects all
# arrive in order with nothing missing or duplicated-out-of-order - see
# scripts/console-socket-test.py's own top comment and consolesock.c's.
console-socket-test: $(BIN) examples/console-stream/stream.elf
	python3 scripts/console-socket-test.py

# #72 triage (2026-12-30), regression test for consolesock_drain_and_close:
# a fast-exiting guest's own full UART output must arrive every time, not
# just usually - see scripts/console-exit-race-test.py's own top comment.
console-exit-race-test: $(BIN) examples/baremetal-hello/hello.elf
	python3 scripts/console-exit-race-test.py

# #72 triage (2026-12-30), regression test for the same PR's shutdown()
# fix in consolesock_poll's own "superseded by a new connection" path -
# see scripts/console-supersede-test.py's own top comment.
console-supersede-test: $(BIN) examples/console-stream/stream.elf
	python3 scripts/console-supersede-test.py

# #72 triage (2026-12-30), regression test for --console-wait-ms: a
# fast-exiting guest must not lose its own output just because the one
# client that was ever going to connect took a while to actually do it -
# see scripts/console-wait-late-client-test.py's own top comment.
console-wait-late-client-test: $(BIN) examples/baremetal-hello/hello.elf
	python3 scripts/console-wait-late-client-test.py

# Phase 6's virtio-blk differential test: unlike every other test here, it
# is C, not assembly - a virtqueue's descriptor/avail/used ring layout is
# tedious and error-prone to build by hand in asm, so tests/virtio_start.S
# is just enough to set sp and call into tests/virtio_test.c. -mcmodel=medany
# is required (not just stylistic) for the C file specifically: the default
# model generates gp-relative addressing for .bss globals that lld cannot
# resolve without a real gp-initializing crt0, which this freestanding
# environment deliberately has none of - confirmed by hitting exactly that
# link error first.
VIRTIO_FLAGS := --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mcmodel=medany -mno-relax \
                -nostdlib -static -Wl,-T,tests/link.ld

tests/virtio_test.elf: tests/virtio_start.S tests/virtio_test.c tests/link.ld
	$(CLANG) $(VIRTIO_FLAGS) -fuse-ld=lld -o $@ tests/virtio_start.S tests/virtio_test.c

tests/virtio_disk.img:
	python3 -c "open('$@', 'wb').write(bytes(1024*1024))"

virtio-test: $(BIN) tests/virtio_test.bin tests/virtio_disk.img
	./$(BIN) --deterministic-time --disk tests/virtio_disk.img tests/virtio_test.bin

# Same idea as compare, but there are now two things that must match: the
# console output (as before) and the disk image itself (virtio-blk's writes
# actually need to land in the same place under both implementations, not
# just report the same status byte back to the guest). Each side gets its
# own copy of the pristine disk image so a run never contaminates the
# other's starting state or a rerun's.
virtio-compare: $(BIN) tests/virtio_test.elf tests/virtio_test.bin tests/virtio_disk.img
	@cp tests/virtio_disk.img build-virtio-riscv-emu.img
	@./$(BIN) --deterministic-time --disk build-virtio-riscv-emu.img tests/virtio_test.bin > build-virtio-riscv-emu.out
	@cp tests/virtio_disk.img build-virtio-qemu.img
	@-$(QEMU) -M virt -bios none -kernel tests/virtio_test.elf -nographic -no-reboot \
		-drive file=build-virtio-qemu.img,format=raw,id=hd0,if=none \
		-device virtio-blk-device,drive=hd0 \
		-global virtio-mmio.force-legacy=false > build-virtio-qemu.out 2>/dev/null
	@diff -u build-virtio-riscv-emu.out build-virtio-qemu.out
	@cmp build-virtio-riscv-emu.img build-virtio-qemu.img
	@echo "riscv-emu matches QEMU (console output and disk contents both)"

test: $(BIN) tests/selftest.bin
	./$(BIN) --deterministic-time --dump tests/selftest.bin

# The real check: the same guest program must produce the same bytes under
# riscv-emu and under real qemu-system-riscv64. riscv-emu prints UART
# output directly; QEMU's virt machine routes its UART to stdio under
# -nographic. The guest ends both runs itself via the test-finisher MMIO
# device, so no timeout or process-kill is needed on either side.
compare: $(BIN) tests/selftest.elf tests/selftest.bin
	@./$(BIN) --deterministic-time tests/selftest.bin > build-riscv-emu.out
	@-$(QEMU) -M virt -bios none -kernel tests/selftest.elf -nographic -no-reboot > build-qemu.out 2>/dev/null
	@diff -u build-riscv-emu.out build-qemu.out && echo "riscv-emu matches QEMU"

trace: $(BIN) tests/selftest.bin
	./$(BIN) --trace --max 500 tests/selftest.bin 2>&1 | head -80

# --- Integration tests: boot/firmware.S's actual SBI dispatch, not the
# CPU's trap/ECALL mechanics in isolation (selftest.S already covers those
# without ever loading firmware.S at all). tests/integration_sbi.S hands off
# to S-mode the normal Phase 5 way (firmware at RAM_BASE, this payload at
# RAM_BASE+0x200000, matching boot.sh's own real-kernel address) and probes
# the base/HSM/legacy SBI calls a real kernel actually relies on.
tests/integration_sbi.elf: tests/integration_sbi.S tests/integration.ld
	$(CLANG) --target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mno-relax \
	         -nostdlib -static -Wl,-T,tests/integration.ld -fuse-ld=lld -o $@ $<

integration: $(BIN) tests/integration_sbi.bin boot/firmware.bin
	./$(BIN) --deterministic-time --entry 0x80000000 --load 0x80000000 boot/firmware.bin \
	         --load 0x80200000 tests/integration_sbi.bin \
	         --reg a0 0 --reg a1 0 --reg t3 0x80200000 --max 1000000

# Differential half of the same test: real QEMU + real OpenSBI (-bios
# default) against the identical guest payload. OpenSBI's own boot banner
# is expected noise on that side (nothing here tries to suppress or match
# it) - only the payload's own last line of output ("OK", or "FAIL n") is
# what's actually being compared, so this checks the tail of each side's
# output rather than a full diff the way compare/virtio-compare do.
#
# sed 's/\r$//' on both sides before the diff - strips only a trailing
# \r (the CRLF-end-of-line case), not every \r anywhere in the line, so
# a \r that was ever part of real content rather than a line ending
# would still show up as a mismatch. Real QEMU's own OpenSBI console
# driver terminates its lines CRLF (ordinary real-UART-console
# behavior), tests/integration_sbi.S's own payload writes plain "OK\n" -
# a trailing \r is exactly the same kind of each-side's-own-firmware
# noise the comment above already tolerates everywhere else, just
# reaching the payload's own final line too. Confirmed NOT an emulator
# bug (riscv-emu's own output has no \r at all, matching the payload's
# own literal bytes) and confirmed environment-dependent rather than
# this comparison's own content ever actually differing: identical bytes
# on disk compared equal when make's own recipe shell ran the diff
# locally, yet compared unequal both under a plain interactive bash
# invocation of the exact same command and in CI (GitHub's windows-latest
# runner) - two different shells evidently handle process substitution's
# pipe text/binary mode differently here, which this sidesteps rather
# than depends on.
integration-compare: $(BIN) tests/integration_sbi.elf tests/integration_sbi.bin boot/firmware.bin
	@./$(BIN) --deterministic-time --entry 0x80000000 --load 0x80000000 boot/firmware.bin \
	          --load 0x80200000 tests/integration_sbi.bin \
	          --reg a0 0 --reg a1 0 --reg t3 0x80200000 --max 1000000 > build-integration-riscv-emu.out
	@-$(QEMU) -M virt -bios default -kernel tests/integration_sbi.elf -nographic -no-reboot \
		> build-integration-qemu.out 2>/dev/null
	@tail -n 1 build-integration-riscv-emu.out
	@tail -n 1 build-integration-qemu.out
	@diff <(tail -n 1 build-integration-riscv-emu.out | sed 's/\r$$//') <(tail -n 1 build-integration-qemu.out | sed 's/\r$$//') \
		&& echo "riscv-emu matches QEMU (SBI dispatch, both via their own firmware)"

# --- Boot and interactive tests: boot/boot_test.sh and
# boot/interactive_test.sh are self-contained shell scripts (not Makefile
# recipes) since both need real wall-clock polling loops a Makefile recipe
# would be an awkward place to express. See their own comments for what
# each one actually checks. interactive_test.sh needs bash specifically
# (it uses a coproc to deliver input - see its own comment for why a plain
# fifo does not work on this host).
boot-test: $(BIN)
	sh boot/boot_test.sh

interactive-test: $(BIN)
	bash boot/interactive_test.sh

# Phase 7: mkfs.ext2 + mount + write + md5sum + umount, under both
# riscv-emu and real qemu-system-riscv64, diffing the two interactive
# transcripts - see boot/fs_compare.sh's own top comment for exactly what
# is and is not compared and why. Boots two full kernels, each with its
# own scripted delays, so this is on the same order of wall-clock time as
# boot-test/interactive-test and deliberately not part of test-all either.
fs-compare: $(BIN)
	bash boot/fs_compare.sh

# Confirms riscv-emu's own UART absorbs one single, unpaced 4096-byte
# write with no byte loss - see boot/burst_test.sh's own top comment for
# why this exists (real qemu-system-riscv64 was confirmed, via
# fs_compare.sh's own CI failures, to lose input bytes under exactly
# this kind of unpaced delivery; riscv-emu's own leg of that same script
# never has, across every run - this is the dedicated test of that).
burst-test: $(BIN)
	bash boot/burst_test.sh

# Everything that does not need multiple minutes of real wall-clock time
# for a full Linux boot - the fast, "does the last change still work"
# suite. boot-test/interactive-test/fs-compare are deliberately not part
# of this. gdb-test is (its own longest leg, attach-spin, is ~1-2s, not
# minutes) - see its own comment for why it is included despite its own
# conditional skip.
test-all: compare virtio-compare integration-compare baremetal-compare gdb-test console-socket-test console-exit-race-test console-supersede-test console-wait-late-client-test
	@echo "unit + differential + integration: all passed"

clean:
	rm -f $(BIN) tests/*.elf tests/*.bin build-*.out build-*.img tests/virtio_disk.img \
	      examples/*/*.elf examples/*/*.bin

.PHONY: all test compare trace clean firmware virtio-test virtio-compare \
        integration integration-compare boot-test interactive-test \
        fs-compare burst-test test-all baremetal-hello baremetal-compare \
        gdb-test attach-spin console-stream console-socket-test
