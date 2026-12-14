#!/bin/bash
# Probe T-U02 end to end, inside ONE privileged Debian 13 container with KVM.
# Steps run strictly one after another (no build while QEMU runs).
#
#   docker run -d --name dd-s0-tu02-work --privileged --device /dev/kvm \
#     --cpus=3 --memory=6g --memory-swap=6g \
#     -v dd-s0-tu02-vol:/work -v <outdir>:/out -v <iso dir>:/iso:ro \
#     -v <repo>/probes/usb-layout:/probe:ro debian:trixie sleep infinity
#   docker exec dd-s0-tu02-work bash /probe/run-all.sh /iso/live-image-amd64.hybrid.iso
#
# /work holds build trees and the (sparse) stick image, /out receives
# head.bin, p1-*.img, logs, PNGs and results.tsv.
set -euo pipefail
P=$(cd "$(dirname "$0")" && pwd)
ISO=${1:?usage: run-all.sh <live iso>}
OUT=${OUT:-/out}
STICK=/work/stick.img

export DEBIAN_FRONTEND=noninteractive
if ! command -v qemu-system-x86_64 >/dev/null; then
  apt-get update -qq
  apt-get install -y -qq --no-install-recommends qemu-system-x86 ovmf seabios \
    grub-pc-bin grub-common dosfstools mtools exfatprogs xorriso squashfs-tools \
    socat fdisk util-linux gzip procps python3 >/dev/null
fi
mkdir -p /work "$OUT"

# Two p1 builds: A = original, B = "new system version" for the update test.
# Different volume serials on purpose: nothing may depend on the serial.
bash "$P/build-p1.sh" "$ISO" "$OUT" A DD0A0001
bash "$P/build-p1.sh" "$ISO" "$OUT" B DD0B0002

: > "$OUT/results.tsv"

# Scenario "new": a fresh 8 GiB stick written the way the Windows program will.
rm -f "$STICK"
python3 "$P/assemble-stick.py" create --head "$OUT/head.bin" --p1 "$OUT/p1-A.img" \
  --out "$STICK" --size 8G | tee "$OUT/assemble.txt"
sfdisk -d "$STICK" | tee -a "$OUT/assemble.txt"
for m in uefi-sb uefi bios; do bash "$P/boot-qemu.sh" "$STICK" "$m" new "$OUT" || true; done

# Scenario "upd": rewrite head (boot code + gap) and p1 with build B; p2 kept.
python3 "$P/assemble-stick.py" update --head "$OUT/head.bin" --p1 "$OUT/p1-B.img" \
  --out "$STICK" | tee -a "$OUT/assemble.txt"
for m in uefi-sb uefi bios; do bash "$P/boot-qemu.sh" "$STICK" "$m" upd "$OUT" || true; done
rm -f "$STICK"

# Scenario "shift": same head.bin and p1.img, but p1 placed at LBA 4096
# (BPB hidden sectors then wrong): is anything tied to the p1 position?
python3 "$P/assemble-stick.py" create --head "$OUT/head.bin" --p1 "$OUT/p1-A.img" \
  --out "$STICK" --size 8G --p1-lba 4096 | tee -a "$OUT/assemble.txt"
for m in uefi-sb bios; do bash "$P/boot-qemu.sh" "$STICK" "$m" shift "$OUT" || true; done
rm -f "$STICK"

column -t -s $'\t' "$OUT/results.tsv"
