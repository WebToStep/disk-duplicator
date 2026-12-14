#!/usr/bin/env python3
"""Write a Disk Duplicator boot stick exactly the way the Windows program will.

This is the reference model for the C# implementation (see FINDINGS.md).

Create a new stick (target file is created/truncated to --size):
    assemble-stick.py create --head head.bin --p1 p1.img --out stick.img --size 8G

Update the system on an existing stick (partition 2 is not touched):
    assemble-stick.py update --head head.bin --p1 p1.img --out stick.img

Steps of "create":
  1. head.bin bytes 0..439 -> LBA 0 bytes 0..439 (MBR boot code)
     head.bin bytes 512..1048575 -> LBA 1..2047 (GRUB core.img in the gap)
     head.bin bytes 440..511 are ignored (table is ours).
  2. Our own MBR: disk signature, two primary entries, 0x55AA.
       p1: active (0x80), type 0x0C (FAT32 LBA), LBA 2048, 4194304 sectors (2 GiB)
       p2: type 0x07 (exFAT/NTFS), starts right after p1, to the end of the
           stick rounded down to 1 MiB
  3. p1.img -> byte offset p1_lba*512
  4. p2: formatted exFAT, label DDDATA (here: mkfs.exfat on a temporary file,
     then copied; on Windows: Format-Volume / own formatter)

Steps of "update": 1 (boot code + gap, table bytes preserved) and 3 only; the
p1 entry in the existing table must match the p1.img size.
"""
import argparse
import os
import struct
import subprocess
import sys
import tempfile

SECTOR = 512
MIB = 1024 * 1024
HEAD_SIZE = MIB                 # head.bin covers LBA 0..2047
BOOT_CODE_END = 440             # MBR bytes 0..439 come from head.bin
P1_SECTORS = 4194304            # 2 GiB, fixed


def parse_size(s):
    mult = {"K": 1024, "M": MIB, "G": 1024 * MIB}
    if s[-1].upper() in mult:
        return int(float(s[:-1]) * mult[s[-1].upper()])
    return int(s)


def chs(lba, heads=255, spt=63):
    """CHS triple as stored in an MBR entry; 0xFE,0xFF,0xFF when out of range."""
    c = lba // (heads * spt)
    if c > 1023:
        return bytes([0xFE, 0xFF, 0xFF])
    h = (lba // spt) % heads
    s = (lba % spt) + 1
    return bytes([h, ((c >> 2) & 0xC0) | s, c & 0xFF])


def mbr_entry(active, ptype, lba, count):
    return (bytes([0x80 if active else 0x00]) + chs(lba) + bytes([ptype]) +
            chs(lba + count - 1) + struct.pack("<II", lba, count))


def write_at(f, offset, data):
    f.seek(offset)
    f.write(data)


def copy_file_into(dst, offset, src_path, skip_zero_chunks):
    """Copy src into dst at offset. skip_zero_chunks only for a fresh sparse target."""
    chunk = MIB
    zero = bytes(chunk)
    with open(src_path, "rb") as src:
        pos = 0
        while True:
            buf = src.read(chunk)
            if not buf:
                break
            if not (skip_zero_chunks and buf == zero[:len(buf)]):
                write_at(dst, offset + pos, buf)
            pos += len(buf)
    return pos


def read_head(path):
    data = open(path, "rb").read()
    if len(data) != HEAD_SIZE:
        sys.exit("head.bin must be exactly %d bytes" % HEAD_SIZE)
    return data


def write_head(f, head):
    write_at(f, 0, head[:BOOT_CODE_END])         # boot code only
    write_at(f, SECTOR, head[SECTOR:])           # LBA 1..2047 (GRUB core.img)


def cmd_create(a):
    head = read_head(a.head)
    p1_size = os.path.getsize(a.p1)
    if p1_size != P1_SECTORS * SECTOR:
        sys.exit("p1.img must be exactly 2 GiB")
    total = parse_size(a.size)
    total_sectors = total // SECTOR
    p1_lba = a.p1_lba
    p2_lba = p1_lba + P1_SECTORS
    align = MIB // SECTOR
    p2_end = (total_sectors // align) * align          # exclusive, 1 MiB aligned
    p2_count = p2_end - p2_lba
    if p2_count < 2048 * 64:
        sys.exit("stick too small")

    with open(a.out, "wb") as f:
        f.truncate(total)
        write_head(f, head)
        sig = a.disk_signature if a.disk_signature is not None else \
            struct.unpack("<I", os.urandom(4))[0] | 1
        table = struct.pack("<I", sig) + b"\x00\x00"
        table += mbr_entry(True, 0x0C, p1_lba, P1_SECTORS)
        table += mbr_entry(False, 0x07, p2_lba, p2_count)
        table += bytes(16) * 2 + b"\x55\xAA"
        assert len(table) == 72
        write_at(f, 440, table)
        copy_file_into(f, p1_lba * SECTOR, a.p1, skip_zero_chunks=True)

        # Partition 2: exFAT formatted as a separate file, then placed.
        with tempfile.TemporaryDirectory(dir=os.path.dirname(os.path.abspath(a.out))) as td:
            p2 = os.path.join(td, "p2.img")
            with open(p2, "wb") as pf:
                pf.truncate(p2_count * SECTOR)
            subprocess.run(["mkfs.exfat", "-L", "DDDATA", p2], check=True,
                           stdout=subprocess.DEVNULL)
            copy_file_into(f, p2_lba * SECTOR, p2, skip_zero_chunks=True)

    print("created %s: size=%d sig=%08X p1=LBA %d+%d p2=LBA %d+%d"
          % (a.out, total, sig, p1_lba, P1_SECTORS, p2_lba, p2_count))


def cmd_update(a):
    head = read_head(a.head)
    with open(a.out, "r+b") as f:
        mbr = f.read(SECTOR)
        if mbr[510:512] != b"\x55\xAA":
            sys.exit("no MBR on target")
        e1 = mbr[446:462]
        ptype = e1[4]
        lba, count = struct.unpack("<II", e1[8:16])
        if ptype != 0x0C or count != P1_SECTORS:
            sys.exit("partition 1 is not a 2 GiB FAT32 DDBOOT partition")
        if os.path.getsize(a.p1) != count * SECTOR:
            sys.exit("p1.img size does not match partition 1")
        write_head(f, head)                       # table bytes 440..511 kept
        n = copy_file_into(f, lba * SECTOR, a.p1, skip_zero_chunks=False)
    print("updated %s: head + %d bytes of p1 at LBA %d" % (a.out, n, lba))


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("create")
    c.add_argument("--head", required=True)
    c.add_argument("--p1", required=True)
    c.add_argument("--out", required=True)
    c.add_argument("--size", default="8G")
    c.add_argument("--p1-lba", type=int, default=2048,
                   help="probe only: place p1 elsewhere to test position independence")
    c.add_argument("--disk-signature", type=lambda x: int(x, 16), default=None)
    u = sub.add_parser("update")
    u.add_argument("--head", required=True)
    u.add_argument("--p1", required=True)
    u.add_argument("--out", required=True)
    a = p.parse_args()
    (cmd_create if a.cmd == "create" else cmd_update)(a)


if __name__ == "__main__":
    main()
