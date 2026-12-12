/* vision/VISION.md roadmap item 4's own example program: a UEFI
 * application built with the LLVM toolchain this project already
 * depends on (clang + lld-link, see Makefile) - no EDK2, no gnu-efi.
 * Prints a line via ConOut, waits for a key via ConIn, then powers the
 * guest off via RuntimeServices->ResetSystem(EfiResetShutdown) - OVMF's
 * own ACPI poweroff path takes over from there (the same mechanism a
 * real guest OS's ACPI shutdown already triggers, which UHP.Core's
 * VmService.DetectUnexpectedStop already handles), so this call never
 * returns. See QemuManager/UHP.Core's own "Firmware / UEFI" template,
 * which boots this directly as EFI/BOOT/BOOTX64.EFI via a virtual FAT
 * disk.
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

    SystemTable->RuntimeServices->ResetSystem(EfiResetShutdown, EFI_SUCCESS, 0, (void *)0);

    /* Unreachable - ResetSystem does not return - but EFI_STATUS is this
     * function's own declared return type, so there is still something
     * to return here if it somehow did. */
    return EFI_SUCCESS;
}
