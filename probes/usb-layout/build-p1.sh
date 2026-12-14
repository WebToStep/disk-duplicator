#!/bin/bash
# Build head.bin (first 1 MiB of the stick) and p1.img (2 GiB FAT32 DDBOOT)
# from a Debian live ISO built by live-build (our image/ recipe, T-U01).
# Probe T-U02, runs inside a Debian 13 container (package list: run-all.sh).
#
# Usage: build-p1.sh <iso> <outdir> <variant> <volume_serial_hex>
#   variant: free text written to /live/dd-build-id and to the GRUB menu title
#            (tells an updated p1 from the original one)
#
# Outputs in <outdir>: head.bin, p1-<variant>.img, build-<variant>.txt
#
# Layout of p1 (FAT32, label DDBOOT, BPB hidden sectors = 2048):
#   /EFI/BOOT/BOOTX64.EFI          Debian shim (Microsoft-signed), from the ISO
#   /EFI/BOOT/grubx64.efi          Debian signed GRUB (gcdx64 image), from the ISO
#   /boot/grub/grub.cfg            our menu, shared by UEFI and BIOS GRUB
#   /boot/grub/x86_64-efi/grub.cfg same file; the signed GRUB reads this one first
#   /boot/grub/i386-pc/            GRUB BIOS modules, same build as core.img
#   /live/vmlinuz, initrd.img      signed kernel + live-boot initrd
#   /live/filesystem.squashfs      the system
#   /live/zz-ddprobe.squashfs      probe-only overlay: DDDATA check service
#   /live/dd-build-id              variant string
set -euo pipefail

ISO=$1; OUT=$2; VARIANT=$3; SERIAL=$4
HERE=$(cd "$(dirname "$0")" && pwd)
W=/work/build-$VARIANT
P1_BYTES=$((2048 * 1024 * 1024))
mkdir -p "$OUT"
rm -rf "$W"; mkdir -p "$W"
REPORT="$OUT/build-$VARIANT.txt"
: > "$REPORT"
say() { echo "$*" | tee -a "$REPORT"; }

say "iso: $(basename "$ISO") $(stat -c %s "$ISO") bytes sha256 $(sha256sum < "$ISO" | cut -d' ' -f1)"

# --- 1. Extract what we need from the ISO and check it against sha256sum.txt
X=$W/iso
mkdir -p "$X"
xorriso -osirrox on -indev "$ISO" \
  -extract /live "$X/live" -extract /EFI "$X/EFI" \
  -extract /sha256sum.txt "$X/sha256sum.txt" 2>/dev/null
chmod -R u+w "$X"
(cd "$X" && grep -E ' \./(live/(vmlinuz|initrd\.img|filesystem\.squashfs)|EFI/boot/(bootx64|grubx64)\.efi)$' \
   sha256sum.txt | sha256sum -c --quiet -)
say "squashfs: $(stat -c %s "$X/live/filesystem.squashfs") bytes"

# --- 2. Probe overlay squashfs (checks DDDATA, prints DDPROBE-DONE) ---------
# live-boot stacks every *.squashfs found in /live (no filesystem.module).
O=$W/overlay
mkdir -p "$O/usr/local/sbin" "$O/etc/systemd/system/graphical.target.wants"
install -m 0755 "$HERE/ddprobe.sh" "$O/usr/local/sbin/ddprobe"
cat > "$O/etc/systemd/system/ddprobe.service" <<'EOF'
[Unit]
Description=Disk Duplicator boot stick probe (T-U02)

[Service]
Type=simple
ExecStart=/usr/local/sbin/ddprobe
EOF
ln -s ../ddprobe.service "$O/etc/systemd/system/graphical.target.wants/ddprobe.service"
mksquashfs "$O" "$W/zz-ddprobe.squashfs" -comp xz -noappend -no-progress -quiet \
  -all-root -processors 2

# --- 3. p1 file tree ---------------------------------------------------------
T=$W/tree
mkdir -p "$T/EFI/BOOT" "$T/boot/grub/i386-pc" "$T/boot/grub/x86_64-efi" "$T/live"
cp "$X/EFI/boot/bootx64.efi" "$T/EFI/BOOT/BOOTX64.EFI"
cp "$X/EFI/boot/grubx64.efi" "$T/EFI/BOOT/grubx64.efi"
cp /usr/lib/grub/i386-pc/*.mod /usr/lib/grub/i386-pc/*.lst "$T/boot/grub/i386-pc/"
cp "$X/live/vmlinuz" "$T/live/vmlinuz"
cp "$X/live/initrd.img" "$T/live/initrd.img"
cp "$X/live/filesystem.squashfs" "$T/live/filesystem.squashfs"
cp "$W/zz-ddprobe.squashfs" "$T/live/zz-ddprobe.squashfs"
echo "$VARIANT" > "$T/live/dd-build-id"

# One grub.cfg for both GRUBs. $root is already p1 when it is read:
#  - UEFI: the signed GRUB sets its prefix to /boot/grub on the device it was
#    loaded from (\EFI\BOOT on p1) and only searches for /.disk/info if that
#    prefix does not exist; p1 has /boot/grub and no /.disk
#  - BIOS: core.img has prefix (,msdos1)/boot/grub = boot drive, partition 1
# so there is no search by label/UUID that could pick another disk.
# live-boot finds the medium itself by scanning for /live/filesystem.squashfs.
cat > "$T/boot/grub/grub.cfg" <<EOF
set default=0
set timeout=3
menuentry "Disk Duplicator live ($VARIANT)" {
    linux /live/vmlinuz boot=live components quiet console=tty0 console=ttyS0,115200n8
    initrd /live/initrd.img
}
EOF
cp "$T/boot/grub/grub.cfg" "$T/boot/grub/x86_64-efi/grub.cfg"

# --- 4. p1.img: 2 GiB FAT32 ---------------------------------------------------
P1=$OUT/p1-$VARIANT.img
rm -f "$P1"; truncate -s $P1_BYTES "$P1"
# -h 2048: BPB hidden sectors = partition start LBA (p1 starts at 1 MiB)
mkfs.fat -F 32 -n DDBOOT -i "$SERIAL" -h 2048 -S 512 -s 8 -R 32 "$P1" >/dev/null
MTOOLS_SKIP_CHECK=1 mcopy -s -Q -i "$P1" "$T/EFI" "$T/boot" "$T/live" ::/
fsck.fat -n "$P1" >/dev/null
say "p1 free: $(MTOOLS_SKIP_CHECK=1 mdir -i "$P1" ::/live | grep 'bytes free' | tr -s ' ')"

# --- 5. head.bin: MBR boot code + GRUB core.img in LBA 1..2047 --------------
grub-mkimage -O i386-pc -p '(,msdos1)/boot/grub' -o "$W/core.img" \
  biosdisk part_msdos fat
python3 "$HERE/make-head.py" /usr/lib/grub/i386-pc/boot.img "$W/core.img" "$OUT/head.bin" \
  | tee -a "$REPORT"

# --- 6. Distribution format measurements ------------------------------------
say "p1.img: $(stat -c %s "$P1") bytes"
python3 - "$P1" <<'EOF' | tee -a "$REPORT"
import sys
# how much of the image is all-zero 1 MiB chunks (what a sparse map would skip)
z = bytes(1 << 20); n = nz = 0
with open(sys.argv[1], "rb") as f:
    while True:
        b = f.read(1 << 20)
        if not b: break
        n += 1; nz += (b != z[:len(b)])
print("p1.img 1 MiB chunks: %d total, %d non-zero (%.1f%%)" % (n, nz, 100.0 * nz / n))
EOF
T0=$(date +%s.%N)
gzip -9 -n -c "$P1" > "$W/p1.img.gz"
T1=$(date +%s.%N)
zcat "$W/p1.img.gz" > /dev/null
T2=$(date +%s.%N)
say "p1.img.gz (gzip -9): $(stat -c %s "$W/p1.img.gz") bytes, compress $(awk "BEGIN{print $T1 - $T0}") s, decompress (zcat >/dev/null) $(awk "BEGIN{print $T2 - $T1}") s"
say "sha256 head.bin  $(sha256sum < "$OUT/head.bin" | cut -d' ' -f1)"
say "sha256 p1.img    $(sha256sum < "$P1" | cut -d' ' -f1)"
say "sha256 p1.img.gz $(sha256sum < "$W/p1.img.gz" | cut -d' ' -f1)"
rm -rf "$W"
