#!/bin/bash
# Builds the Disk Duplicator live image (Debian 13 trixie, Xfce, amd64).
# Run inside a debian:trixie container started with --privileged:
#   docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/build.sh
# Optional: -v <volume>:/work/cache keeps downloaded packages between builds
# Output in /out: live-image-amd64.hybrid.iso, sizes.txt, build.log. Exits non-zero when the ISO is over ISO_BUDGET (default 1400000000 bytes).
set -euo pipefail

SRC="$(cd "$(dirname "$0")" && pwd)"
OUT="${OUT:-/out}"
WORK="${WORK:-/work}"
LOG="$OUT/build.log"

mkdir -p "$OUT"
exec > >(tee "$LOG") 2>&1

T0=$(date +%s)
export DEBIAN_FRONTEND=noninteractive LC_ALL=C

echo "== install live-build"
apt-get update
apt-get install -y live-build ca-certificates xorriso squashfs-tools mtools dosfstools \
    syslinux syslinux-common isolinux syslinux-utils grub-efi-amd64-bin grub-pc-bin \
    shim-signed grub-efi-amd64-signed debootstrap

# Wipe the work tree but keep $WORK/cache (downloaded packages) when it is a mounted volume
mkdir -p "$WORK"
find "$WORK" -mindepth 1 -maxdepth 1 ! -name cache -exec rm -rf {} +
cp -a "$SRC/config" "$WORK/config"
cd "$WORK"
find config -name '*.hook.*' -exec chmod +x {} +

echo "== lb config"
lb config \
    --distribution trixie \
    --architectures amd64 \
    --archive-areas "main contrib non-free non-free-firmware" \
    --parent-archive-areas "main contrib non-free non-free-firmware" \
    --mirror-bootstrap http://deb.debian.org/debian/ \
    --mirror-chroot http://deb.debian.org/debian/ \
    --mirror-binary http://deb.debian.org/debian/ \
    --mirror-chroot-security http://security.debian.org/debian-security/ \
    --mirror-binary-security http://security.debian.org/debian-security/ \
    --backports true \
    --security true \
    --binary-image iso-hybrid \
    --bootloaders "syslinux,grub-efi" \
    --uefi-secure-boot enable \
    --debian-installer none \
    --apt-recommends false \
    --apt-indices false \
    --firmware-chroot false \
    --linux-flavours amd64 \
    --linux-packages linux-image \
    --iso-application "Disk Duplicator" \
    --iso-volume "DDBOOT" \
    --bootappend-live "boot=live components quiet" \
    --chroot-squashfs-compression-type xz \
    --memtest none

# Boot menus: auto-boot after 5 s (the templates wait forever by default).
# A user copy of config/bootloaders replaces the stock templates, so copy them all first.
mkdir -p config/bootloaders
cp -a /usr/share/live/build/bootloaders/. config/bootloaders/
sed -i 's/^timeout 0$/timeout 50/' config/bootloaders/isolinux/isolinux.cfg config/bootloaders/syslinux/syslinux.cfg
sed -i '0,/^set default=0$/s//set default=0\nset timeout=5/' config/bootloaders/grub-pc/config.cfg
grep -n '^timeout' config/bootloaders/isolinux/isolinux.cfg config/bootloaders/grub-pc/config.cfg || true
grep -n 'timeout' config/bootloaders/grub-pc/config.cfg

echo "== lb build"
T1=$(date +%s)
lb build
T2=$(date +%s)

ISO="$(ls -1 "$WORK"/*.iso | head -n 1)"
cp -f "$ISO" "$OUT/live-image-amd64.hybrid.iso"

SQ="$WORK/binary/live/filesystem.squashfs"
KB=$(cat "$WORK"/binary/live/vmlinuz* "$WORK"/binary/live/initrd.img* | wc -c)
PKGS=$(dpkg-query --admindir="$WORK/chroot/var/lib/dpkg" -W | wc -l)
KVER=$(dpkg-query --admindir="$WORK/chroot/var/lib/dpkg" -W -f '${Package} ${Version}\n' 'linux-image-*' | grep -v '^linux-image-amd64 ' | head -n 1 || true)
KMETA=$(dpkg-query --admindir="$WORK/chroot/var/lib/dpkg" -W -f '${Package} ${Version}\n' linux-image-amd64 || true)

{
    echo "iso_bytes=$(stat -c %s "$OUT/live-image-amd64.hybrid.iso")"
    echo "squashfs_bytes=$(stat -c %s "$SQ")"
    echo "vmlinuz_initrd_bytes=$KB"
    echo "package_count=$PKGS"
    echo "kernel_image=$KVER"
    echo "kernel_meta=$KMETA"
    echo "lb_config_seconds=$((T1 - T0))"
    echo "lb_build_seconds=$((T2 - T1))"
    echo "total_seconds=$(( $(date +%s) - T0 ))"
} | tee "$OUT/sizes.txt"

# Keep the file lists for diagnostics
ls -l "$WORK/binary/live/" > "$OUT/binary-live-ls.txt"
dpkg-query --admindir="$WORK/chroot/var/lib/dpkg" -W -f '${Package} ${Version}\n' > "$OUT/packages.txt"


ISO_BYTES=$(stat -c %s "$OUT/live-image-amd64.hybrid.iso")
SQ_BYTES=$(stat -c %s "$SQ")
BUDGET="${ISO_BUDGET:-1400000000}"
echo "== sizes: ISO $ISO_BYTES bytes, squashfs $SQ_BYTES bytes, packages $PKGS, budget $BUDGET"
if [ "$ISO_BYTES" -gt "$BUDGET" ]; then
    echo "ERROR: the ISO is $ISO_BYTES bytes, over the budget of $BUDGET bytes (over by $((ISO_BYTES - BUDGET)))." >&2
    echo "       Remove packages from config/package-lists/dd.list.chroot." >&2
    exit 1
fi
echo "== done (within the budget)"
