#!/usr/bin/env python3
"""Build head.bin = first 1 MiB of the stick from GRUB boot.img and core.img.

This does by hand what grub-bios-setup does when it embeds core.img right after
the MBR, so the result does not depend on any disk being present:

  head.bin[0..439]      boot.img code, with:
                          0x5C (u64) kernel_sector = 1   (LBA of core.img)
                          0x64 (u8)  boot_drive    = 0xFF (use DL from BIOS)
                          0x66 (u16) drive check jump replaced by NOP NOP,
                                     as grub-bios-setup does for hard disks
  head.bin[440..511]    zero: disk signature, partition table and 0x55AA are
                        written by the program, never taken from this file
  head.bin[512..]       core.img (diskboot.img + compressed kernel), its first
                        sector's block list says: LBA 2, N sectors, seg 0x820
  rest                  zero up to 1 MiB

Nothing here refers to the partition start, size, disk signature or volume
serial: core.img finds its modules and grub.cfg through the prefix
"(,msdos1)/boot/grub", i.e. "the BIOS boot drive, MBR partition 1".
"""
import struct
import sys

MIB = 1024 * 1024
SECTOR = 512

boot_path, core_path, out_path = sys.argv[1:4]
boot = bytearray(open(boot_path, "rb").read())
core = bytearray(open(core_path, "rb").read())
assert len(boot) == SECTOR, "boot.img must be one sector"

kernel_sector = struct.unpack_from("<Q", boot, 0x5C)[0]
assert kernel_sector == 1, "boot.img kernel_sector default is %d" % kernel_sector
boot[0x64] = 0xFF
boot[0x66:0x68] = b"\x90\x90"

core_sectors = (len(core) + SECTOR - 1) // SECTOR
assert core_sectors <= 2047, "core.img does not fit the 1 MiB gap"
# diskboot.img block list (last 12 bytes of core.img sector 0)
start, length, segment = struct.unpack_from("<QHH", core, SECTOR - 12)
assert start == 2, "core.img block list start is %d, expected 2" % start
assert length == core_sectors - 1, "block list length %d != %d" % (length, core_sectors - 1)

head = bytearray(MIB)
head[0:440] = boot[0:440]
head[SECTOR:SECTOR + len(core)] = core
open(out_path, "wb").write(head)
print("head.bin: boot.img 440 bytes + core.img %d bytes (%d sectors, LBA 1..%d); "
      "block list LBA %d len %d seg 0x%X" % (len(core), core_sectors, core_sectors,
                                             start, length, segment))
