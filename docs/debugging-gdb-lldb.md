# Debugging with GDB / lldb

Both engines can serve a GDB Remote Serial Protocol stub, loopback-only,
so you can attach a debugger to a running guest and step through its
code, set breakpoints, and inspect memory, the same way you would with
any native process.

## Setting it up

1. In the Debug section of the Developer editor, turn on **GDB stub on
   127.0.0.1** (riscv-emu's own `--gdb`, or QEMU's `-gdb tcp::<port>`).
2. Leave **GDB port** at 0 (the default) to have a free port picked
   automatically when the Environment starts, or set a specific number
   here if you need a fixed port.
3. If you want to catch the guest from its very first instruction rather
   than racing it to a breakpoint, turn on **Wait for debugger before the
   first instruction** (riscv-emu's `--gdb-wait`, QEMU's `-S`) - this
   stops the guest before it executes anything, instead of letting it run
   immediately.
4. Power On the Environment.
5. Open its **Monitor** tab (hidden in Classic mode - switch to
   Development mode from the gear icon's Settings window first if you
   don't see it).
6. On the GDB card, click "Copy lldb command" to copy a ready-made attach
   command for the endpoint it's listening on.
7. Paste that command into a terminal and run it.

## The copied command

The copied command uses lldb, not plain gdb:

```
lldb "<path-to-elf>" -o "gdb-remote 127.0.0.1:<port>"
```

The ELF path is only included when the Environment has one set (a
bare-metal ELF workload) - lldb uses it to resolve source lines and local
variables. For a kernel-boot Environment with no single ELF to point at,
the command omits that part and is just `lldb -o "gdb-remote
127.0.0.1:<port>"`. If `lldb.exe` isn't on your `PATH`, the copied command
uses its full path instead, so it still works with no setup on your end.

If you'd rather use gdb itself, point it at the same endpoint with its own
`target remote 127.0.0.1:<port>` instead - the endpoint shown on the
Monitor tab is the same one either debugger needs, UHP just builds the
lldb form for you since that's what this project's own test scripts and
manual testing already use.
