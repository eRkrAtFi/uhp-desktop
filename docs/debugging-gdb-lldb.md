# Debugging with GDB / lldb

Both engines can serve a GDB Remote Serial Protocol stub, loopback-only,
so you can attach a debugger to a running guest.

## Setting it up

In the Debug section of the Developer editor:

- **GDB stub on 127.0.0.1** - turns the stub on (riscv-emu's own `--gdb`,
  or QEMU's `-gdb tcp::<port>`).
- **GDB port** - 0 (the default) picks any free port automatically when
  the Environment starts; set a specific number here only if you need a
  fixed port.
- **Wait for debugger before the first instruction** - stops the guest
  before it executes anything (riscv-emu's `--gdb-wait`, QEMU's `-S`),
  instead of letting it run immediately. Turn this on for a short program
  where you want to catch it from the very first instruction rather than
  racing it to a breakpoint.

## Attaching

Once the Environment is running with the GDB stub enabled, open its
Monitor tab (hidden in Classic mode - switch to Development mode from the
gear icon's Settings window first if you don't see it). The GDB card shows
the endpoint it's listening on and a ready-made attach command, with a
"Copy lldb command" button next to it so you don't have to retype it.

The copied command uses lldb, not plain gdb:

```
lldb "<path-to-elf>" -o "gdb-remote 127.0.0.1:<port>"
```

The ELF path is only included when the Environment has one set (a
bare-metal ELF workload) - lldb uses it to resolve source lines and local
variables. For a kernel-boot Environment with no single ELF to point at,
the command omits that part and is just `lldb -o "gdb-remote
127.0.0.1:<port>"`. If `lldb.exe` isn't on your `PATH`, the copied command
uses its full path instead, so it still works without any setup on your
end.

If you'd rather use gdb itself, point it at the same endpoint with its own
`target remote 127.0.0.1:<port>` instead - the endpoint shown on the
Monitor tab is the same one either debugger needs, UHP just builds the
lldb form for you since that's what this project's own test scripts and
manual testing already use.
