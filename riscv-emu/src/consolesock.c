/* vision/NEXT.md's own "riscv-emu's console cannot survive a reattach
 * (unlike QEMU's)" item, and the Phase 2 (#71/#72) plan's PR (c): gives
 * the guest UART an optional persistent loopback TCP channel, the same
 * shape as QEMU's own "-chardev socket,...,server=on,wait=off" console -
 * RiscvEmuProcessManager.cs can now reconnect to a still-running guest
 * after UHP itself restarts, the same way VmProcessManager already does
 * for QEMU (see its own TryReattach).
 *
 * Only active with --console-port <port> on the command line - every
 * existing invocation that never passes it (every Makefile-driven test,
 * boot.sh, fs_compare.sh, ...) is completely unaffected: uart_write/
 * uart_read fall back to plain stdio exactly as before (see devices.c's
 * own m->console_sock checks).
 *
 * Mirrors gdbstub.c's own listener (bind/listen once, then a non-
 * blocking accept() polled on the same cadence as net_poll - see
 * consolesock_poll, called from both main.c's plain loop and
 * gdbstub.c's own loop) and reuses sockcompat.h, already proven on both
 * Windows and Linux by the existing emulator-linux CI job. One client
 * at a time, sequential reattach, same as both gdbstub.c and this
 * engine's own GDB stub - this only ever needs to serve one UHP
 * instance reattaching after its own restart, never true concurrent
 * fan-out.
 *
 * Decided design (not QEMU parity, and not a dual-write to stdout/a log
 * file - see vision/NEXT.md's own fix-plan note for the alternatives
 * considered): a fixed-capacity ring buffer holds the most recent
 * output (--console-buffer-kb, default 128 KB) regardless of whether
 * anyone is attached. A newly-accepted client is replayed the whole
 * ring before switching to live output, so a reconnect recovers
 * whatever fits in that window, not nothing - genuinely better than
 * QEMU's own same-shaped channel, which drops everything written while
 * disconnected. Every write path here (ring_push, the live send() in
 * consolesock_output, the replay send() loop in ring_replay) is non-
 * blocking and never waits on the client: a slow or absent reader can
 * only ever cost itself missed bytes, never stall the guest's own
 * instruction loop - the one hard requirement this feature cannot
 * compromise on, since nothing else in this emulator ever blocks on
 * host I/O either (see StdinRing's own doc comment on the equivalent
 * input-side rule). The buffer's own size is a hard limit, not a
 * promise: a gap longer than it holds still loses whatever fell out the
 * back, same as any fixed-size scrollback.
 *
 * consolesock_wait_for_client is the one exception to "never waits," and
 * deliberately so: it runs once, from main.c, BEFORE the guest's own
 * instruction loop ever starts - not a write path, and not reachable
 * once the guest is actually running. Without it, a guest that completes
 * in well under a second (a bare-metal ELF smoke test is the common
 * case) could run to completion and exit before the very first client
 * (the C# caller that just launched this process) finishes its own TCP
 * connect - unlike a disconnect-then-reconnect GAP mid-run, which the
 * ring buffer already tolerates, losing the race for the FIRST connect
 * loses that guest's entire output for good: the ring buffer's own
 * memory dies with the process, nothing left to replay to anyone.
 *
 * Bounded by default (CONSOLE_CONNECT_WAIT_MS, 2000ms) - an ad-hoc manual
 * run with no client ever coming still has to start eventually, same
 * "just needs a moment, not a promise" budget this project's own
 * client-side startup retries already use elsewhere (~2s). --console-wait-ms
 * (main.c) overrides that default per invocation, with 0 meaning wait
 * with NO timeout at all - the caller that actually launched this
 * process and intends to connect to it is the one who should decide how
 * long "a moment" is allowed to be, not a value hardcoded here.
 *
 * #72 triage (2026-12-30): confirmed directly that the hardcoded default
 * alone is not always enough even for a well-behaved caller - a slower-
 * than-usual CI runner (GitHub Actions Windows, antivirus-scanning a
 * freshly built .exe is a known cause of exactly this kind of delay)
 * made a test's own first connection attempt land after this budget had
 * already expired; with a near-instant-halting guest, the whole process
 * had already run to completion and exited by then, with nothing left
 * listening for the other 8 of the test's own 10-second retry window.
 * Reproduced deterministically (not just as a rare flake) by forcing a
 * connection attempt 3s after process start with no override in effect:
 * 10/10 runs failed to connect at all. UHP.Desktop now always passes
 * --console-wait-ms 0 (RiscvEmuBoot.Build) - unlike QEMU's own -S + cont,
 * there is no separate "resume" step to forget to send: this just waits
 * for the one connection UHP's own ConnectConsoleSocketWithRetryAsync is
 * already about to make, for as long as that takes, same as --gdb-wait's
 * own "a human has to physically attach a debugger" wait already does
 * for a human debugger instead of an automated caller.
 */
/* nanosleep/struct timespec are POSIX.1-2001 (XPG realtime extension,
 * _POSIX_C_SOURCE >= 199309L) - not guaranteed visible under this
 * project's own -std=c99 (strict ANSI) without asking for it explicitly.
 * Must be defined before ANY header is included, not just before
 * <time.h> itself: glibc's own <features.h> (pulled in transitively by
 * sockcompat.h's <sys/socket.h>, included below) locks in feature-test
 * visibility the first time it is processed, so defining this any later
 * has no effect. Confirmed directly: emulator-linux CI's own build
 * failed with "storage size of 'ts' isn't known" / implicit nanosleep
 * without this, even though devices.c/main.c's own, separate <time.h>
 * includes (time()/clock() only, never nanosleep) never needed it. */
#ifndef _WIN32
#define _POSIX_C_SOURCE 199309L
#endif
#include "sockcompat.h"
#include "emu.h"
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <time.h>
#endif

/* How long consolesock_wait_for_client (below) blocks before giving up
 * on a first client ever showing up - see this file's own top comment. */
#define CONSOLE_CONNECT_WAIT_MS 2000
#define CONSOLE_CONNECT_POLL_MS 10

/* How long consolesock_drain_and_close (below) blocks waiting for the
 * client's own FIN in return before giving up and closing anyway -
 * same budget as CONSOLE_CONNECT_WAIT_MS above, for the same "just
 * needs a moment, not a promise" reasoning. */
#define CONSOLE_DRAIN_WAIT_MS 2000

static void sleep_ms(unsigned ms)
{
#ifdef _WIN32
    Sleep(ms);
#else
    struct timespec ts;
    ts.tv_sec = ms / 1000;
    ts.tv_nsec = (long)(ms % 1000) * 1000000L;
    nanosleep(&ts, NULL);
#endif
}

typedef struct {
    SOCKET listen_sock;
    SOCKET client_sock; /* INVALID_SOCKET when nobody is currently attached */
    uint8_t *ring;
    size_t ring_cap;
    size_t ring_len;  /* valid bytes currently buffered, <= ring_cap */
    size_t ring_head; /* index of the OLDEST buffered byte */
} ConsoleSock;

/* Appends one byte, overwriting the oldest byte once full - see this
 * file's own top comment for why this never blocks and never fails. */
static void ring_push(ConsoleSock *cs, uint8_t byte)
{
    if (cs->ring_len < cs->ring_cap) {
        cs->ring[(cs->ring_head + cs->ring_len) % cs->ring_cap] = byte;
        cs->ring_len++;
    } else {
        cs->ring[cs->ring_head] = byte;
        cs->ring_head = (cs->ring_head + 1) % cs->ring_cap;
    }
}

/* Best-effort, non-blocking replay of the whole ring to a freshly-
 * accepted client, oldest byte first - stops at the first short/would-
 * block send rather than looping to force the rest out (same "never
 * stall the guest" rule as every other send on this socket); a client
 * too slow to drain its own replay backlog on attach just gets however
 * much fit, then live output from here on, not a guarantee of the
 * complete buffered history. */
static void ring_replay(ConsoleSock *cs)
{
    size_t i;
    for (i = 0; i < cs->ring_len; i++) {
        uint8_t byte = cs->ring[(cs->ring_head + i) % cs->ring_cap];
        int n = send(cs->client_sock, (const char *)&byte, 1, 0);
        if (n <= 0) {
            int would_block;
#ifdef _WIN32
            would_block = (WSAGetLastError() == WSAEWOULDBLOCK);
#else
            would_block = (errno == EWOULDBLOCK || errno == EAGAIN);
#endif
            /* A momentarily full send buffer only costs this one byte -
             * matches consolesock_output's own identical reasoning for
             * the live path. Abandoning the entire rest of the replay
             * over a single transient EWOULDBLOCK (the previous
             * behavior) was needlessly fragile: a freshly-accepted
             * socket's send buffer should normally have room for a
             * replay well under the ring's own cap, but there is no
             * reason to let one blip anywhere in a large replay erase
             * everything after it. Anything else means the connection
             * itself is actually gone, same as consolesock_output. */
            if (would_block) continue;
            break;
        }
    }
}

int consolesock_start(Machine *m, int port, size_t ring_capacity)
{
    ConsoleSock *cs;
    struct sockaddr_in addr;

    if (!net_sockets_init()) {
        fprintf(stderr, "riscv-emu: WSAStartup failed, --console-port ignored\n");
        return 0;
    }
    cs = calloc(1, sizeof(ConsoleSock));
    if (!cs) return 0;
    cs->ring = malloc(ring_capacity ? ring_capacity : 1);
    if (!cs->ring) { free(cs); return 0; }
    cs->ring_cap = ring_capacity ? ring_capacity : 1;
    cs->client_sock = INVALID_SOCKET;

    cs->listen_sock = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (cs->listen_sock == INVALID_SOCKET) {
        fprintf(stderr, "riscv-emu: --console-port: socket() failed\n");
        free(cs->ring);
        free(cs);
        return 0;
    }
    {
        int yes = 1;
        setsockopt(cs->listen_sock, SOL_SOCKET, SO_REUSEADDR, (const char *)&yes, sizeof(yes));
    }
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    /* 127.0.0.1 only, deliberately - same reasoning as --gdb's own
     * listener: never 0.0.0.0. */
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = htons((uint16_t)port);
    if (bind(cs->listen_sock, (struct sockaddr *)&addr, sizeof(addr)) == SOCKET_ERROR) {
        fprintf(stderr, "riscv-emu: --console-port: bind() to 127.0.0.1:%d failed\n", port);
        closesocket(cs->listen_sock);
        free(cs->ring);
        free(cs);
        return 0;
    }
    if (listen(cs->listen_sock, 1) == SOCKET_ERROR) {
        fprintf(stderr, "riscv-emu: --console-port: listen() failed\n");
        closesocket(cs->listen_sock);
        free(cs->ring);
        free(cs);
        return 0;
    }
    if (!sock_set_nonblocking(cs->listen_sock, 1)) {
        fprintf(stderr, "riscv-emu: --console-port: could not make the listen socket non-blocking, --console-port is ignored\n");
        closesocket(cs->listen_sock);
        free(cs->ring);
        free(cs);
        return 0;
    }
    m->console_sock = cs;
    fprintf(stderr, "riscv-emu: console available on 127.0.0.1:%d (reconnecting replays up to %zu KB of recent output)\n",
            port, cs->ring_cap / 1024);
    return 1;
}

/* Same cadence as net_poll/gdbstub's own accept polling (both callers -
 * main.c's plain loop and gdbstub.c's own, including gdb_run_until_stop
 * during an actual 'c'/'s' - call this every ~0xFFF instructions, never
 * once per instruction). Accepts a new client when nobody is currently
 * attached and replays the ring to it; otherwise drains whatever the
 * attached client has sent into stdin_ring, the exact ring uart_read
 * already pops from - this just becomes that ring's producer instead of
 * stdin_reader_thread's background thread while --console-port is
 * active (see this file's own top comment on why both existing side by
 * side, unused, is harmless, and devices.c's own m->console_sock gate on
 * the OUTPUT side for why they are never both live at once in practice).
 */
void consolesock_poll(Machine *m)
{
    ConsoleSock *cs = (ConsoleSock *)m->console_sock;
    if (!cs) return;

    /* accept() is tried on every poll regardless of whether a client is
     * already attached, not only when cs->client_sock is INVALID_SOCKET
     * - a new incoming connection always means a reattach (this file's
     * own single-client, sequential-reattach design) and must supersede
     * whatever was there before immediately, rather than sitting
     * accepted-at-the-TCP-level-but-never-accept()ed in the OS backlog
     * forever. Confirmed directly to matter (#72 triage, 2026-12-30,
     * UHP.SelfTest's own "reattach after simulated app restart"
     * scenario): the OLD client's own TcpClient object going out of
     * scope on the far end - without an orderly close, e.g. a crash, or
     * simply never explicitly disposed - never makes this recv() below
     * see a clean close, so the old branch's accept()-only-when-nobody-
     * attached logic could starve a legitimately reattaching new client
     * indefinitely even though its own ConnectAsync had already
     * succeeded (completed at the kernel level, in the listen backlog,
     * independent of this process ever calling accept() on it). */
    {
        struct sockaddr_in client_addr;
        socklen_t addr_len = sizeof(client_addr);
        SOCKET s = accept(cs->listen_sock, (struct sockaddr *)&client_addr, &addr_len);
        if (s != INVALID_SOCKET) {
            sock_set_nonblocking(s, 1); /* never let a stalled client block the guest - same rule as live output */
            if (cs->client_sock != INVALID_SOCKET) {
                fprintf(stderr, "riscv-emu: console client superseded by a new connection\n");
                fflush(stderr);
                /* Defensive, not a confirmed fix: a graceful half-close
                 * (FIN) before closesocket(), the same shape as
                 * consolesock_drain_and_close's own fix for the guest-
                 * exit case, in case the superseded client still has
                 * bytes genuinely already sent to it sitting unread
                 * anywhere. #72 triage (2026-12-30): tried directly to
                 * reproduce an RST/lost-output here the same way the
                 * guest-exit case was reproduced (unread output, and
                 * separately unread input the old client sent the
                 * server) and could not - see scripts/
                 * console-supersede-test.py's own top comment for both
                 * attempts. The RST-on-close mechanism confirmed
                 * elsewhere in this file is specific to the whole
                 * process exiting right after, not an ordinary in-
                 * process closesocket() like this one. Kept anyway: it
                 * costs nothing (no wait is added - this runs on every
                 * poll, on the interpreter thread, and must never block
                 * the guest, see this file's own top comment), and is
                 * the same hygiene the guest-exit case needed for real. */
                shutdown(cs->client_sock, SD_SEND);
                closesocket(cs->client_sock);
            }
            cs->client_sock = s;
            fprintf(stderr, "riscv-emu: console client connected\n");
            /* Flushed explicitly rather than left to stdio's own default
             * buffering - keeps this line and the "superseded" one above
             * in their real order relative to each other on a reader
             * that only ever sees them close together (gdb/manual runs).
             * #72 triage, 2026-12-30: a reattach scenario's own
             * live-output check once looked like it was losing a race
             * right here - turned out to be unrelated (UHP.SelfTest's
             * own Console.Out vs this process's stderr interleaving
             * non-deterministically once both are merged into one log
             * file by the shell, plus the check itself running before
             * the guest had produced anything at all yet - see
             * Program.cs's own "RiscvEmu reattach after simulated app
             * restart" remarks) - kept anyway since flushing promptly is
             * simply correct for a diagnostic line, not because it was
             * the actual fix. */
            fflush(stderr);
            ring_replay(cs);
        }
    }

    if (cs->client_sock == INVALID_SOCKET) {
        return; /* nothing else to do until a client is actually attached */
    }

    /* Drain input into stdin_ring, stopping (not dropping, not
     * blocking) once it has no room left - the client's own unread
     * bytes simply wait in the OS socket receive buffer for a later
     * poll to find room again, the same backpressure StdinRing's own
     * background-thread producer already relies on, just without that
     * producer's spin-wait (which would block the guest here - this
     * runs on the interpreter thread itself, not a separate one). */
    for (;;) {
        unsigned int w = __atomic_load_n(&m->stdin_ring.write_pos, __ATOMIC_RELAXED);
        unsigned int r = __atomic_load_n(&m->stdin_ring.read_pos, __ATOMIC_ACQUIRE);
        uint8_t byte;
        int n;
        if (w - r >= STDIN_RING_SIZE) break;
        n = recv(cs->client_sock, (char *)&byte, 1, 0);
        if (n <= 0) {
            if (n == 0) {
                /* Clean close (UHP disconnecting deliberately, or the far
                 * end just going away) - the guest keeps running
                 * untouched; go back to listening for the next
                 * reattach, same as a GDB session detaching in
                 * gdbstub.c. */
                fprintf(stderr, "riscv-emu: console client disconnected\n");
                fflush(stderr);
                closesocket(cs->client_sock);
                cs->client_sock = INVALID_SOCKET;
            }
            /* n < 0: WSAEWOULDBLOCK/EWOULDBLOCK/EAGAIN, the overwhelmingly
             * common case (nothing typed yet) - nothing to act on. */
            break;
        }
        m->stdin_ring.buf[w % STDIN_RING_SIZE] = byte;
        __atomic_store_n(&m->stdin_ring.write_pos, w + 1, __ATOMIC_RELEASE);
    }
}

/* Called from uart_write (devices.c) in place of putchar/fflush while
 * --console-port is active. Always buffers (ring_push, which never
 * fails or blocks) and, if a client happens to be attached, also tries
 * to deliver the byte live, non-blocking. WSAEWOULDBLOCK/EWOULDBLOCK (a
 * momentarily full send buffer - the client is attached but reading too
 * slowly) just drops this one byte from the LIVE stream without
 * touching the connection - it is still in the ring for a future
 * reconnect's replay. Any other send() failure means the connection is
 * actually gone; treated exactly like consolesock_poll's own recv()
 * finding a clean close, so cs->client_sock never keeps pointing at a
 * socket that can never accept another byte again. */
void consolesock_output(Machine *m, int ch)
{
    ConsoleSock *cs = (ConsoleSock *)m->console_sock;
    uint8_t byte;
    if (!cs) return;
    byte = (uint8_t)ch;
    ring_push(cs, byte);
    if (cs->client_sock != INVALID_SOCKET) {
        int n = send(cs->client_sock, (const char *)&byte, 1, 0);
        if (n <= 0) {
            int would_block;
#ifdef _WIN32
            would_block = (WSAGetLastError() == WSAEWOULDBLOCK);
#else
            would_block = (errno == EWOULDBLOCK || errno == EAGAIN);
#endif
            if (!would_block) {
                closesocket(cs->client_sock);
                cs->client_sock = INVALID_SOCKET;
            }
        }
    }
}

/* See this file's own top comment for why this exists and why it is
 * the one exception to "never waits." Called exactly once, from
 * main.c, before the guest's own instruction loop starts - returns
 * immediately once a client has connected (the common case, usually
 * within a few milliseconds of this process starting).
 *
 * wait_ms < 0 means "use the compiled-in default" (CONSOLE_CONNECT_WAIT_MS,
 * 2000ms - an ad-hoc manual run with --console-port but no client is not
 * an error, just means this guest's own console falls back to being
 * ring-buffer-only until something does eventually connect); wait_ms == 0
 * means wait with no timeout at all, until a client actually connects;
 * any other value is that many milliseconds instead of the compiled-in
 * default. See --console-wait-ms (main.c) and this file's own top
 * comment for why a caller needs to be able to override this at all. */
void consolesock_wait_for_client(Machine *m, int wait_ms)
{
    ConsoleSock *cs = (ConsoleSock *)m->console_sock;
    int waited;
    if (!cs) return;
    if (wait_ms < 0) wait_ms = CONSOLE_CONNECT_WAIT_MS;
    if (wait_ms == 0) {
        for (;;) {
            consolesock_poll(m);
            if (cs->client_sock != INVALID_SOCKET) return;
            sleep_ms(CONSOLE_CONNECT_POLL_MS);
        }
    }
    for (waited = 0; waited < wait_ms; waited += CONSOLE_CONNECT_POLL_MS) {
        consolesock_poll(m);
        if (cs->client_sock != INVALID_SOCKET) return;
        sleep_ms(CONSOLE_CONNECT_POLL_MS);
    }
}

/* Called once, from main.c, right after the guest's own instruction
 * loop ends on its own (halted, or hit the instruction limit) - never
 * on a forced/external kill (SIGKILL/TerminateProcess), which has no
 * graceful counterpart to run at all. Without this, whatever closes
 * cs->client_sock next - explicitly here, or implicitly once the
 * process itself exits - can send an RST instead of a clean FIN
 * whenever the OS still considers any of consolesock_output's own
 * already-send()'d bytes in flight, and an RST can make the client's
 * own read fail (losing bytes that genuinely were already sent)
 * instead of seeing a normal EOF once everything has arrived.
 * Confirmed directly (#72 triage, 2026-12-30): a fast-exiting bare-
 * metal ELF guest reproduced exactly this, 1 run in 20, with real
 * UART output silently truncated client-side; before this feature
 * existed (riscv-emu's own console was a plain stdio pipe, not a
 * socket - PR #71/#72's own "(c)"), this failure mode could not occur
 * at all - a pipe's EOF has no RST-shaped equivalent.
 *
 * shutdown(SD_SEND) is the key step - a half-close (FIN), never the
 * abortive, RST-prone path a bare closesocket() can become once the
 * process itself is also busy tearing down; the OS still delivers
 * everything already handed to it via send() before a FIN, same as
 * any graceful TCP close. The bounded wait afterward for the client's
 * own FIN in return (same non-blocking-poll shape as
 * consolesock_wait_for_client, not a blocking recv()) only gives the
 * OS a known window to actually finish that delivery before this
 * process exits for good - there is nothing further of this process's
 * own to read from the client, the loop below only ever discards
 * whatever comes back. */
void consolesock_drain_and_close(Machine *m)
{
    ConsoleSock *cs = (ConsoleSock *)m->console_sock;
    int waited;
    if (!cs || cs->client_sock == INVALID_SOCKET) return;

    shutdown(cs->client_sock, SD_SEND);
    for (waited = 0; waited < CONSOLE_DRAIN_WAIT_MS; waited += CONSOLE_CONNECT_POLL_MS) {
        char discard[256];
        int n = recv(cs->client_sock, discard, sizeof(discard), 0);
        if (n == 0) break; /* client's own FIN - it has seen everything */
        if (n < 0) {
            int would_block;
#ifdef _WIN32
            would_block = (WSAGetLastError() == WSAEWOULDBLOCK);
#else
            would_block = (errno == EWOULDBLOCK || errno == EAGAIN);
#endif
            if (!would_block) break; /* connection already gone some other way */
            sleep_ms(CONSOLE_CONNECT_POLL_MS);
        }
    }
    closesocket(cs->client_sock);
    cs->client_sock = INVALID_SOCKET;
}
