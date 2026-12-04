/* vision/VISION.md roadmap item 4's own example program: a UEFI
 * application built with the LLVM toolchain this project already
 * depends on (clang + lld-link, see Makefile) - no EDK2, no gnu-efi.
 * Prints a line via ConOut, waits for a key via ConIn, then returns
 * EFI_SUCCESS so control goes back to whatever booted it (OVMF's own
 * UEFI Shell, if that is what loaded this; see
 * QemuManager/UHP.Core's own "Firmware / UEFI" template, which instead
 * boots this directly as EFI/BOOT/BOOTX64.EFI via a virtual FAT disk).
 */
#include "efi.h"

EFI_STATUS efi_main(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE *SystemTable)
{
    (void)ImageHandle;

    SystemTable->ConOut->OutputString(SystemTable->ConOut, L"Hello from UEFI!\r\n");
    SystemTable->ConOut->OutputString(SystemTable->ConOut, L"Press any key to exit...\r\n");

    EFI_INPUT_KEY key;
    while (SystemTable->ConIn->ReadKeyStroke(SystemTable->ConIn, &key) != EFI_SUCCESS) {
        /* EFI_NOT_READY until a key is actually pressed - no BootServices
         * (Stall/WaitForEvent) needed for a plain busy-poll like this. */
    }

    return EFI_SUCCESS;
}
