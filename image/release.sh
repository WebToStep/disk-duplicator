#!/bin/bash
# Release pipeline of the boot stick system: live ISO -> head.bin + p1.img.gz + usb-manifest.json.
# Run inside a debian:trixie container (same one as build.sh, after it):
#   docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/release.sh [iso] [tag]
# Arguments (or environment): ISO (default /out/live-image-amd64.hybrid.iso), TAG (default base-1)
# Output in $REL (default /out/release):
#   head.bin                    exactly 1 MiB: GRUB boot.img + core.img (prefix (,msdos1)/boot/grub)
#   p1.img.gz                   gzip -9 -n (one member) of p1.img: 2 GiB FAT32 DDBOOT, BPB hidden sectors 2048
#   usb-manifest.json           format 1, read by src/UsbFetch.cs (ParseManifest)
#   usb-manifest.json.sha256    SHA-256 of the manifest: the value pinned in src/UsbFetch.cs
#   release.txt                 report of the build
# p1.img itself is removed at the end (KEEP_RAW=1 keeps it).
# Layout and why: probes/usb-layout/FINDINGS.md, docs/BOOT_USB.md sections 3 and 5.
set -euo pipefail

SRC="$(cd "$(dirname "$0")" && pwd)"
OUT="${OUT:-/out}"
ISO="${1:-${ISO:-$OUT/live-image-amd64.hybrid.iso}}"
TAG="${2:-${TAG:-base-1}}"
REL="${REL:-$OUT/release}"
WORK="${RELWORK:-/work/release}"
MIN_APP="${MIN_APP:-2.6.0}"
HEAD_BYTES=1048576
P1_BYTES=$((2048 * 1024 * 1024))
CONTENT_LIMIT="${CONTENT_LIMIT:-1900000000}"   # files in p1; the rest of the 2 GiB stays free
GZ_LIMIT=1600000000                             # UsbFetch.MaxP1Size: bigger downloads are refused
SERIAL="DD0B0001"                               # FAT volume serial (nothing depends on it)
export DEBIAN_FRONTEND=noninteractive LC_ALL=C

die() { echo "ERROR: $*" >&2; exit 1; }

case "$TAG" in *[!A-Za-z0-9._-]*|"") die "bad tag: $TAG" ;; esac
[ -f "$ISO" ] || die "no ISO: $ISO"
mkdir -p "$REL" "$WORK"
exec > >(tee "$REL/release.txt") 2>&1

echo "== install tools"
if ! command -v mcopy >/dev/null || ! command -v grub-mkimage >/dev/null || ! command -v xorriso >/dev/null \
   || ! command -v mkfs.fat >/dev/null || ! command -v python3 >/dev/null; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends xorriso mtools dosfstools grub-pc-bin python3 gzip >/dev/null
fi
for t in xorriso mcopy mkfs.fat fsck.fat grub-mkimage gzip python3 sha256sum; do
    command -v "$t" >/dev/null || die "missing tool: $t"
done
[ -f /usr/lib/grub/i386-pc/boot.img ] || die "grub-pc-bin is not installed (no boot.img)"

W="$WORK/build"
rm -rf "$W"; mkdir -p "$W"
rm -f "$REL/head.bin" "$REL/p1.img" "$REL/p1.img.gz" "$REL/usb-manifest.json" "$REL/usb-manifest.json.sha256"

echo "== iso: $(basename "$ISO") $(stat -c %s "$ISO") bytes sha256 $(sha256sum < "$ISO" | cut -d' ' -f1)"

# --- 1. what we need from the ISO, checked against its own sha256sum.txt ----------
X="$W/iso"
mkdir -p "$X"
xorriso -osirrox on -indev "$ISO" \
    -extract /live "$X/live" -extract /EFI "$X/EFI" -extract /sha256sum.txt "$X/sha256sum.txt" >/dev/null 2>&1 \
    || die "cannot read the ISO"
chmod -R u+w "$X"
for f in live/vmlinuz live/initrd.img live/filesystem.squashfs EFI/boot/bootx64.efi EFI/boot/grubx64.efi; do
    [ -s "$X/$f" ] || die "missing in the ISO: $f"
done
( cd "$X" && grep -E ' \./(live/(vmlinuz|initrd\.img|filesystem\.squashfs)|EFI/boot/(bootx64|grubx64)\.efi)$' sha256sum.txt \
    | sha256sum -c --quiet - ) || die "ISO files do not match sha256sum.txt"
echo "squashfs: $(stat -c %s "$X/live/filesystem.squashfs") bytes"

# --- 2. p1 file tree ------------------------------------------------------------------
T="$W/tree"
mkdir -p "$T/EFI/BOOT" "$T/boot/grub/i386-pc" "$T/boot/grub/x86_64-efi" "$T/live"
cp "$X/EFI/boot/bootx64.efi" "$T/EFI/BOOT/BOOTX64.EFI"      # Debian shim (Microsoft-signed)
cp "$X/EFI/boot/grubx64.efi" "$T/EFI/BOOT/grubx64.efi"      # Debian signed GRUB
cp /usr/lib/grub/i386-pc/*.mod /usr/lib/grub/i386-pc/*.lst "$T/boot/grub/i386-pc/"
cp "$X/live/vmlinuz" "$X/live/initrd.img" "$X/live/filesystem.squashfs" "$T/live/"
echo "$TAG $(sha256sum < "$ISO" | cut -d' ' -f1)" > "$T/live/dd-build-id"

# One grub.cfg for both GRUBs ($root is p1 when it is read; no search by label or UUID).
# live-boot finds the medium itself by scanning for /live/filesystem.squashfs.
cat > "$T/boot/grub/grub.cfg" <<'EOF'
set default=0
set timeout=5

menuentry "Disk Duplicator" {
    linux /live/vmlinuz boot=live components quiet
    initrd /live/initrd.img
}
menuentry "Disk Duplicator - safe graphics (nomodeset)" {
    linux /live/vmlinuz boot=live components quiet nomodeset
    initrd /live/initrd.img
}
menuentry "Disk Duplicator - load to RAM (toram)" {
    linux /live/vmlinuz boot=live components quiet toram
    initrd /live/initrd.img
}
EOF
cp "$T/boot/grub/grub.cfg" "$T/boot/grub/x86_64-efi/grub.cfg"

CONTENT=$(find "$T" -type f -printf '%s\n' | awk '{s += $1} END {print s}')
echo "p1 contents: $CONTENT bytes (limit $CONTENT_LIMIT)"
[ "$CONTENT" -le "$CONTENT_LIMIT" ] || die "p1 contents are $CONTENT bytes, over the limit of $CONTENT_LIMIT"

# --- 3. p1.img: 2 GiB FAT32 ------------------------------------------------------------
P1="$W/p1.img"
truncate -s "$P1_BYTES" "$P1"
# -h 2048: BPB hidden sectors = start LBA of p1 (1 MiB)
mkfs.fat -F 32 -n DDBOOT -i "$SERIAL" -h 2048 -S 512 -s 8 -R 32 "$P1" >/dev/null
MTOOLS_SKIP_CHECK=1 mcopy -s -Q -i "$P1" "$T/EFI" "$T/boot" "$T/live" ::/
fsck.fat -n "$P1" >/dev/null || die "fsck.fat found errors in p1.img"
[ "$(stat -c %s "$P1")" -eq "$P1_BYTES" ] || die "p1.img is not 2 GiB"
python3 -I - "$P1" <<'EOF' || die "p1.img boot sector is wrong"
import struct, sys
with open(sys.argv[1], "rb") as f:
    b = f.read(512)
label = b[71:82]
assert b[510:512] == b"\x55\xAA", "no boot signature"
assert struct.unpack_from("<H", b, 11)[0] == 512, "sector size"
assert struct.unpack_from("<I", b, 28)[0] == 2048, "hidden sectors %d" % struct.unpack_from("<I", b, 28)[0]
assert b[82:90] == b"FAT32   ", "not FAT32"
assert label == b"DDBOOT     ", "label %r" % label
print("p1.img boot sector: FAT32, label DDBOOT, hidden sectors 2048")
EOF
echo "p1 free: $(MTOOLS_SKIP_CHECK=1 mdir -i "$P1" ::/live | grep 'bytes free' | tr -s ' ')"
# the files really are in the image and match the ISO
MTOOLS_SKIP_CHECK=1 mtype -i "$P1" ::/live/dd-build-id >/dev/null || die "no /live/dd-build-id in p1"
for f in EFI/BOOT/BOOTX64.EFI EFI/BOOT/grubx64.efi boot/grub/grub.cfg boot/grub/x86_64-efi/grub.cfg \
         boot/grub/i386-pc/biosdisk.mod boot/grub/i386-pc/fat.mod boot/grub/i386-pc/part_msdos.mod \
         live/vmlinuz live/initrd.img live/filesystem.squashfs; do
    MTOOLS_SKIP_CHECK=1 mdir -i "$P1" "::/$f" >/dev/null 2>&1 || die "missing in p1.img: $f"
done
want=$(sha256sum < "$X/live/filesystem.squashfs" | cut -d' ' -f1)
got=$(MTOOLS_SKIP_CHECK=1 mtype -i "$P1" ::/live/filesystem.squashfs | sha256sum | cut -d' ' -f1)
[ "$want" = "$got" ] || die "filesystem.squashfs in p1.img differs from the ISO"

# --- 4. head.bin: MBR boot code + GRUB core.img in LBA 1..2047 --------------------------
grub-mkimage -O i386-pc -p '(,msdos1)/boot/grub' -o "$W/core.img" biosdisk part_msdos fat
python3 -I "$SRC/tools/make-head.py" /usr/lib/grub/i386-pc/boot.img "$W/core.img" "$REL/head.bin"
[ "$(stat -c %s "$REL/head.bin")" -eq "$HEAD_BYTES" ] || die "head.bin is not 1 MiB"

# --- 5. p1.img.gz: one gzip member -------------------------------------------------------
RAW_SHA=$(sha256sum < "$P1" | cut -d' ' -f1)
gzip -9 -n -c "$P1" > "$REL/p1.img.gz"
gzip -t "$REL/p1.img.gz" || die "gzip -t failed"
python3 -I - "$REL/p1.img.gz" "$P1_BYTES" "$RAW_SHA" <<'EOF' || die "p1.img.gz check failed"
import hashlib, sys, zlib
path, raw_size, raw_sha = sys.argv[1], int(sys.argv[2]), sys.argv[3]
d = zlib.decompressobj(31)             # gzip wrapper; stops at the end of the first member
h = hashlib.sha256(); n = 0
with open(path, "rb") as f:
    while True:
        b = f.read(1 << 20)
        if not b: break
        out = d.decompress(b)
        n += len(out); h.update(out)
        if d.eof:
            assert not d.unused_data and not f.read(1), "more than one gzip member or trailing data"
            break
assert d.eof, "truncated gzip"
assert n == raw_size, "unpacked size %d" % n
assert h.hexdigest() == raw_sha, "unpacked sha256 differs"
print("p1.img.gz: single member, unpacks to %d bytes, sha256 matches" % n)
EOF

# --- 6. manifest -----------------------------------------------------------------------------
HEAD_SHA=$(sha256sum < "$REL/head.bin" | cut -d' ' -f1)
GZ_BYTES=$(stat -c %s "$REL/p1.img.gz")
GZ_SHA=$(sha256sum < "$REL/p1.img.gz" | cut -d' ' -f1)
[ "$GZ_BYTES" -le "$GZ_LIMIT" ] || die "p1.img.gz is $GZ_BYTES bytes, over $GZ_LIMIT (UsbFetch.MaxP1Size)"
printf '{"format":1,"base":"%s","minApp":"%s","files":[{"role":"head","name":"head.bin","size":%d,"sha256":"%s"},{"role":"p1","name":"p1.img.gz","size":%d,"sha256":"%s","rawSize":%d,"rawSha256":"%s"}]}\n' \
    "$TAG" "$MIN_APP" "$HEAD_BYTES" "$HEAD_SHA" "$GZ_BYTES" "$GZ_SHA" "$P1_BYTES" "$RAW_SHA" > "$REL/usb-manifest.json"
MAN_SHA=$(sha256sum < "$REL/usb-manifest.json" | cut -d' ' -f1)
echo "$MAN_SHA" > "$REL/usb-manifest.json.sha256"

# the same rules as UsbFetch.ParseManifest (format 1)
python3 -I - "$REL/usb-manifest.json" "$TAG" <<'EOF' || die "manifest check failed"
import json, re, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
assert m["format"] == 1 and m["base"] == sys.argv[2]
assert re.match(r"^\d+\.\d+(\.\d+){0,2}$", m["minApp"])
name_re = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
roles = {}
for f in m["files"]:
    assert f["role"] in ("head", "p1") and f["role"] not in roles
    roles[f["role"]] = f
    assert name_re.match(f["name"]) and ".." not in f["name"] and not f["name"].endswith(".")
    assert re.match(r"^[0-9a-f]{64}$", f["sha256"])
assert set(roles) == {"head", "p1"}
assert roles["head"]["size"] == 1048576
p1 = roles["p1"]
assert 1 <= p1["size"] <= 1600000000 and 1 <= p1["rawSize"] <= (4 << 30)
assert re.match(r"^[0-9a-f]{64}$", p1["rawSha256"])
assert len({roles["head"]["name"].lower(), p1["name"].lower(), "usb-manifest.json"}) == 3
print("manifest: format 1, rules of UsbFetch.ParseManifest satisfied")
EOF

[ "${KEEP_RAW:-}" = 1 ] && cp -f "$P1" "$REL/p1.img"
rm -rf "$W"

echo "== release $TAG"
echo "head.bin                  $HEAD_BYTES bytes  sha256 $HEAD_SHA"
echo "p1.img.gz                 $GZ_BYTES bytes  sha256 $GZ_SHA"
echo "p1.img (unpacked)         $P1_BYTES bytes  sha256 $RAW_SHA"
echo "usb-manifest.json         $(stat -c %s "$REL/usb-manifest.json") bytes  sha256 $MAN_SHA   (the pinned value)"
cat "$REL/usb-manifest.json"
echo "== done"
