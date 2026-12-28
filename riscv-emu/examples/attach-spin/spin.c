/* vision/VISION.md roadmap item 3b's own example program: a bare-metal
 * RISC-V binary that just spins, incrementing a volatile counter, for
 * long enough in real wall-clock time that an external test script
 * (scripts/gdb-test.py's own "attach while already running" scenario)
 * can reliably connect a debugger to it mid-run - examples/baremetal-
 * hello/hello.elf finishes in under 2500 instructions (confirmed
 * directly via --dump), nowhere near enough real time for an external
 * process to win that race even once, let alone for a second,
 * reconnect-after-detach attach.
 *
 * LOOP_ITERATIONS is calibrated (confirmed directly: 4,000,000 took
 * ~0.8s on this project's own dev machine) to run for a couple of
 * seconds even there - generous, not tight, same reasoning as every
 * other timeout in this project's own test scripts, since a loaded CI
 * runner can easily take several times longer for the same instruction
 * count (confirmed precedent: scripts/gdb-test.py's own
 * LLDB_TIMEOUT_SECONDS needed raising for exactly this reason before).
 */
#include <stdint.h>

#define UART_BASE     0x10000000ULL
#define TESTDEV_BASE  0x00100000ULL
#define FINISHER_PASS 0x5555u
#define LOOP_ITERATIONS 8000000u

static volatile uint8_t *const uart = (volatile uint8_t *)UART_BASE;
static volatile uint32_t *const testdev = (volatile uint32_t *)TESTDEV_BASE;
static volatile uint32_t counter = 0;

static void puts_(const char *s) { while (*s) *uart = (uint8_t)*s++; }

int main(void)
{
    puts_("attach-spin: running\r\n");
    while (counter < LOOP_ITERATIONS) counter++;
    puts_("attach-spin: done\r\n");
    *testdev = FINISHER_PASS;
    for (;;) {}
}
