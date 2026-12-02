# Builds hello.efi with this project's own LLVM toolchain (clang + lld,
# the same one riscv-emu's own Makefile uses for examples/baremetal-hello -
# see its own BAREMETAL_FLAGS) - no EDK2, no gnu-efi. clang compiles
# straight to a Windows object file (--target=x86_64-unknown-windows,
# the UEFI x64 calling convention and CHAR16 width both come from this
# target for free - see efi.h), then lld-link links it as a PE32+ UEFI
# application directly, bypassing clang's own link driver (and any real
# MSVC toolchain) entirely.
CLANG    ?= clang
LLD_LINK ?= lld-link

CFLAGS := --target=x86_64-unknown-windows -ffreestanding -fno-stack-protector -mno-red-zone -Wall -Wextra -c

.PHONY: all clean
all: hello.efi

hello.efi: hello.o
	$(LLD_LINK) /nologo /nodefaultlib /subsystem:efi_application /entry:efi_main /out:$@ $<

hello.o: hello.c efi.h
	$(CLANG) $(CFLAGS) -o $@ hello.c

clean:
	rm -f hello.o hello.efi
