/* vision/VISION.md roadmap item 4's own minimal UEFI type definitions -
 * only the handful of EFI_SYSTEM_TABLE/EFI_SIMPLE_TEXT_*_PROTOCOL fields
 * hello.c actually touches, laid out at the real offsets the UEFI spec
 * defines (every field BEFORE one this program reads must still be
 * declared, at its real size, for that offset to come out right - fields
 * after the last one read are simply omitted, since nothing here ever
 * takes sizeof() of a firmware-owned struct). No EDK2, no gnu-efi: this
 * is the complete type surface, not a trimmed copy of a bigger header.
 *
 * Deliberately relies on one target-specific quirk instead of working
 * around it: compiled with --target=x86_64-unknown-windows (see
 * Makefile), wchar_t is 16 bits here - the same width as UEFI's own
 * CHAR16 - so a plain L"..." literal already is a CHAR16 string, and
 * the calling convention this whole translation unit uses already is
 * the Microsoft x64 ABI UEFI itself requires (EFIAPI). Neither needs
 * its own workaround on this one target; both would on a Linux one.
 */
#ifndef UEFI_HELLO_EFI_H
#define UEFI_HELLO_EFI_H

#include <stdint.h>

typedef uint8_t  BOOLEAN;
typedef uint16_t UINT16;
typedef uint32_t UINT32;
typedef uint64_t UINT64;
typedef uint64_t UINTN;
typedef UINTN    EFI_STATUS;
typedef void    *EFI_HANDLE;
/* Not "typedef wchar_t CHAR16" - wchar_t is a typedef from <stddef.h> in
 * C (unlike C++, where it is a keyword), and this header has no
 * standard library to include it from under -ffreestanding. Declaring
 * the same 16-bit unsigned type directly sidesteps that dependency; it
 * is still exactly what a L"..." literal's element type actually is on
 * this target (x86_64-unknown-windows), so CHAR16* stays compatible
 * with one. */
typedef uint16_t CHAR16;

#define EFI_SUCCESS 0

typedef struct {
    UINT64 Signature;
    UINT32 Revision;
    UINT32 HeaderSize;
    UINT32 CRC32;
    UINT32 Reserved;
} EFI_TABLE_HEADER;

typedef struct {
    UINT16 ScanCode;
    CHAR16 UnicodeChar;
} EFI_INPUT_KEY;

typedef struct _EFI_SIMPLE_TEXT_INPUT_PROTOCOL {
    void       *Reset;
    EFI_STATUS (*ReadKeyStroke)(struct _EFI_SIMPLE_TEXT_INPUT_PROTOCOL *This, EFI_INPUT_KEY *Key);
} EFI_SIMPLE_TEXT_INPUT_PROTOCOL;

typedef struct _EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL {
    void       *Reset;
    EFI_STATUS (*OutputString)(struct _EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *This, CHAR16 *String);
} EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL;

/* EFI_RESET_TYPE/EFI_RESET_SYSTEM - the one EFI_RUNTIME_SERVICES member
 * this program actually calls, to power the guest off cleanly after the
 * keypress instead of just returning to whatever booted it (see hello.c).
 * No explicit calling-convention attribute (no __attribute__((ms_abi)) or
 * similar) - exactly like ReadKeyStroke/OutputString above, and for the
 * same reason stated at the top of this file: this whole translation
 * unit is already compiled --target=x86_64-unknown-windows, so the
 * Microsoft x64 ABI (what EFIAPI means) is already its default calling
 * convention. Nothing about ResetSystem specifically changes that - same
 * target, same translation unit, no reason the ABI would differ for this
 * one function pointer and not the others already declared this way. */
typedef enum {
    EfiResetCold,
    EfiResetWarm,
    EfiResetShutdown,
    EfiResetPlatformSpecific,
} EFI_RESET_TYPE;

typedef void (*EFI_RESET_SYSTEM)(EFI_RESET_TYPE ResetType, EFI_STATUS ResetStatus, UINTN DataSize, void *ResetData);

/* Every member before ResetSystem must still be declared, at its real
 * size, for ResetSystem's own offset to come out right - see this file's
 * own top-of-file remarks. The ten function pointers below are never
 * called here, so each is just an opaque void* rather than its own full
 * typedef'd signature. */
typedef struct {
    EFI_TABLE_HEADER Hdr;
    void *GetTime;
    void *SetTime;
    void *GetWakeupTime;
    void *SetWakeupTime;
    void *SetVirtualAddressMap;
    void *ConvertPointer;
    void *GetVariable;
    void *GetNextVariableName;
    void *SetVariable;
    void *GetNextHighMonotonicCount;
    EFI_RESET_SYSTEM ResetSystem;
} EFI_RUNTIME_SERVICES;

typedef struct {
    EFI_TABLE_HEADER Hdr;
    CHAR16                          *FirmwareVendor;
    UINT32                           FirmwareRevision;
    EFI_HANDLE                       ConsoleInHandle;
    EFI_SIMPLE_TEXT_INPUT_PROTOCOL  *ConIn;
    EFI_HANDLE                       ConsoleOutHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *ConOut;
    EFI_HANDLE                       StandardErrorHandle;
    void                            *StdErr;
    EFI_RUNTIME_SERVICES            *RuntimeServices;
} EFI_SYSTEM_TABLE;

#endif
