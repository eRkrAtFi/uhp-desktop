/* Shared Winsock<->POSIX socket compatibility shim - the handful of names
 * every file in this project that opens a real host socket (net.c's own
 * virtio-net NAT backend, gdbstub.c's GDB stub listener) needs to spell
 * differently depending on platform, collected in one place instead of
 * each file growing its own copy. gdbstub.c used to carry its own smaller
 * inline version of exactly this (SOCKET/INVALID_SOCKET/SOCKET_ERROR/
 * closesocket only, since it never needed non-blocking mode); this is
 * that same shim, extended with what net.c additionally needs:
 * ioctlsocket/FIONBIO (non-blocking mode) and a WSAStartup/cleanup
 * wrapper (net.c is the only caller that needs socket support initialized
 * at all - gdbstub.c's own listener has never called WSAStartup, so this
 * does not change anything for it).
 */
#ifndef RISCV_EMU_SOCKCOMPAT_H
#define RISCV_EMU_SOCKCOMPAT_H

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <sys/socket.h>
#include <sys/select.h>
#include <sys/ioctl.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>
#include <fcntl.h>
#include <errno.h>

#define SOCKET int
#define INVALID_SOCKET (-1)
#define SOCKET_ERROR (-1)
#define closesocket close
#define SD_SEND SHUT_WR
#define WSAEWOULDBLOCK EWOULDBLOCK

/* Matches Winsock's own u_long exactly (always a 32-bit-valued unsigned
 * long in practice, on every platform this project builds for) - typedef
 * rather than a #define so it behaves exactly like Winsock's real type,
 * including in a redeclaration. A plain typedef to an identical underlying
 * type is not an error even if some other header this file pulls in also
 * happens to provide one under its own feature-test macros. */
typedef unsigned long u_long;

/* ioctlsocket's only real use anywhere in this project is FIONBIO (net.c's
 * own two call sites) - implemented via fcntl's O_NONBLOCK flag rather
 * than ioctl(fd, FIONBIO, ...) directly, since Linux's own FIONBIO expects
 * an int-sized argument where Winsock's u_long* is 8 bytes on LP64 - using
 * fcntl avoids that size mismatch entirely instead of relying on only the
 * first 4 bytes ever being read. Any other ioctlsocket command would be a
 * genuinely new use this project has never had - fails loudly (EINVAL)
 * rather than silently doing the wrong thing for it. */
static inline int ioctlsocket(int sock, long cmd, u_long *argp)
{
    if (cmd != FIONBIO) { errno = EINVAL; return -1; }
    int flags = fcntl(sock, F_GETFL, 0);
    if (flags < 0) return -1;
    flags = *argp ? (flags | O_NONBLOCK) : (flags & ~O_NONBLOCK);
    return fcntl(sock, F_SETFL, flags);
}
#endif

/* net_sockets_init: WSAStartup on Windows (net.c's own net_init already
 * reports and handles failure exactly as before - this only replaces the
 * platform-specific call itself), a no-op success on POSIX (plain BSD
 * sockets need no equivalent setup call). */
static inline int net_sockets_init(void)
{
#ifdef _WIN32
    WSADATA wsa;
    return WSAStartup(MAKEWORD(2, 2), &wsa) == 0;
#else
    return 1;
#endif
}

/* Sets a socket non-blocking (enable=1) or blocking (enable=0) - the
 * portable form of a single ioctlsocket(..., FIONBIO, ...) call.
 * gdbstub.c uses this for its listen socket (so main.c's own run loop
 * can poll for a debugger attaching without ever blocking the guest);
 * to force each newly-accepted client socket explicitly blocking
 * regardless of what it happened to inherit from that listen socket
 * (accept() does not guarantee this on every platform - confirmed
 * directly to matter here); and, briefly, for the client socket while
 * the target is actually running (so an asynchronous Ctrl-C can be
 * polled for with a plain non-blocking recv() instead of select()) -
 * see gdbstub.c's own remarks on all three. */
static inline int sock_set_nonblocking(SOCKET s, int enable)
{
    u_long mode = enable ? 1 : 0;
    return ioctlsocket(s, FIONBIO, &mode) == 0;
}

#endif /* RISCV_EMU_SOCKCOMPAT_H */
