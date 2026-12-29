# UEFI applications

Use this workload to run a `.efi` binary under UEFI firmware (OVMF), the
way it would run on real UEFI-based hardware - this is the template to
use for developing or testing a UEFI application or boot loader itself.
This is QEMU-only: riscv-emu has no firmware support of any kind, so this
workload kind isn't available there, and switching an Environment's
engine to riscv-emu while it's set to UEFI application isn't possible
(the New Environment wizard's "UEFI development" card always creates a
QEMU Environment, and the Developer editor locks Engine to QEMU while
this workload kind is selected).

## Setting one up

1. Create a "UEFI development" Environment from the New Environment
   wizard.
2. Optionally set the **EFI application path** in the Workload section to
   the binary you want to boot. Leaving it empty is valid too - with no
   application to auto-boot, OVMF falls back to the built-in UEFI Shell
   instead, which is useful for exploring firmware boot manager entries
   or running UEFI tools by hand.
3. Power On as usual.

## Automatic vs. Override firmware

The Firmware section shows an "Automatic" badge by default: UHP already
knows a UEFI application needs OVMF, so it locates the firmware files for
you next to your QEMU install and fills everything in without you having
to find them yourself.

If you need to point at a specific firmware build instead of the
auto-located one, click "Override..." to open the firmware fields
directly:

- **UEFI profile** - `OVMF` for plain UEFI, or `OVMF-SecureBoot` for a
  Secure-Boot-capable build. This requires the Architecture to be
  `x86_64` and the Machine type to be `q35` - starting refuses any other
  combination, since OVMF's pflash-based boot doesn't work on QEMU's
  older `pc` machine type.
- **UEFI code (OVMF_CODE.fd)** - the read-only firmware code image.
- **UEFI vars template (OVMF_VARS.fd)** - the template used to seed this
  Environment's own NVRAM (see below).

## UEFI NVRAM variables

UEFI firmware keeps persistent state - boot entries, Secure Boot keys, and
other variables - in NVRAM. UHP gives every Environment its own NVRAM
file, copied once from the UEFI vars template the first time that
Environment starts, then left alone; QEMU itself never reads the template
again after that first copy. This is why NVRAM is per-Environment rather
than shared: two UEFI Environments can end up with completely different
boot entries or variables over time, exactly as two separate real machines
would.

If an Environment's boot entries or other UEFI state get into a bad state
(for example, after an experiment that corrupted the boot order or Secure
Boot keys), use "Reset UEFI variables" to discard that NVRAM file and copy
a fresh one from the vars template again. This is only offered while the
Environment is stopped, and it's a one-way action - whatever state OVMF
had written is gone the moment the next start copies a fresh file in its
place.
