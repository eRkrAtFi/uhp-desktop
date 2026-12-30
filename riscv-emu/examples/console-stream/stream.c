/* #71/#72 Phase 2 PR (c)'s own example program: a bare-metal RISC-V
 * binary that writes a numbered line to the UART every LOOP_ITERATIONS
 * or so (a busy-wait loop, like examples/attach-spin's own calibration -
 * no sleep()/timer available here), for long enough in real wall-clock
 * time that scripts/console-socket-test.py has a reliable window to
 * disconnect its console client, let several more lines accumulate in
 * riscv-emu's own --console-port ring buffer while nobody is attached,
 * then reconnect and confirm the whole sequence (before the gap, during
 * it, and after reconnecting) comes back in order with nothing missing -
 * see consolesock.c's own doc comment for the feature this verifies.
 *
 * LOOP_ITERATIONS (1,000,000) is calibrated the same way attach-spin's
 * own comment describes (confirmed directly: ~0.2s per line on this
 * project's own dev machine, so LINE_COUNT=30 runs for several real
 * seconds) - generous, not tight, since a loaded CI runner can easily
 * take several times longer for the same instruction count. Must be run
 * WITHOUT --deterministic-time for this real-time calibration to mean
 * anything (deterministic mode advances mtime once per instruction
 * instead of tracking real host time - see emu.h's own remarks). */
#include <stdint.h>

#define UART_BASE     0x10000000ULL
#define TESTDEV_BASE  0x00100000ULL
#define FINISHER_PASS 0x5555u
#define LOOP_ITERATIONS 1000000u
#define LINE_COUNT 30u

static volatile uint8_t *const uart = (volatile uint8_t *)UART_BASE;
static volatile uint32_t *const testdev = (volatile uint32_t *)TESTDEV_BASE;
static volatile uint32_t spin_counter = 0;

static void puts_(const char *s) { while (*s) *uart = (uint8_t)*s++; }

/* No snprintf/itoa available in this freestanding build - a small,
 * direct decimal-digit writer is simpler than pulling one in. */
static void put_u32(uint32_t v)
{
    char buf[10];
    int i = 0;
    if (v == 0) { *uart = '0'; return; }
    while (v > 0 && i < 10) { buf[i++] = (char)('0' + (v % 10)); v /= 10; }
    while (i > 0) *uart = (uint8_t)buf[--i];
}

int main(void)
{
    for (uint32_t line = 0; line < LINE_COUNT; line++)
    {
        puts_("console-stream: line ");
        put_u32(line);
        puts_("\r\n");
        spin_counter = 0;
        while (spin_counter < LOOP_ITERATIONS) spin_counter++;
    }
    puts_("console-stream: done\r\n");
    *testdev = FINISHER_PASS;
    for (;;) {}
}
