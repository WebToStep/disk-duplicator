#!/bin/bash
# Boot a stick image in QEMU as a USB mass-storage device and wait for the
# probe marker on the serial console.
#
# Usage: boot-qemu.sh <stick.img> <mode> <tag> <outdir> [timeout_s]
#   mode: uefi-sb | uefi | bios
#
# Writes <outdir>/<tag>-<mode>.serial.log, <tag>-<mode>.png (desktop
# screendump) and appends one line to <outdir>/results.tsv:
#   tag mode PASS|FAIL seconds_to_marker image_marker probe_marker
# image_marker = "DD-BOOT-OK ..." from the image's own marker service (T-U01),
# probe_marker = "DDPROBE-DONE ..." from ddprobe.sh (firmware, SB, DDDATA).
#
# The stick is attached as qemu-xhci + usb-storage (bootindex 0); 2 vCPU,
# 3 GiB RAM, KVM. Nothing else is attached, so the firmware can only boot
# from the stick.
set -euo pipefail

IMG=$1; MODE=$2; TAG=$3; OUT=$4; TIMEOUT=${5:-600}
NAME="$TAG-$MODE"
RUN=$(mktemp -d /tmp/ddq.XXXXXX)
LOG="$OUT/$NAME.serial.log"
MON="$RUN/mon.sock"
: > "$LOG"

OVMF=/usr/share/OVMF
FW=()
case "$MODE" in
  uefi-sb)
    cp "$OVMF/OVMF_VARS_4M.ms.fd" "$RUN/vars.fd"
    MACHINE="q35,smm=on,accel=kvm"
    FW=(-global driver=cfi.pflash01,property=secure,value=on
        -drive "if=pflash,format=raw,unit=0,readonly=on,file=$OVMF/OVMF_CODE_4M.secboot.fd"
        -drive "if=pflash,format=raw,unit=1,file=$RUN/vars.fd")
    WANT='fw=UEFI sb=ON dddata=RW' ;;
  uefi)
    cp "$OVMF/OVMF_VARS_4M.fd" "$RUN/vars.fd"
    MACHINE="q35,accel=kvm"
    FW=(-drive "if=pflash,format=raw,unit=0,readonly=on,file=$OVMF/OVMF_CODE_4M.fd"
        -drive "if=pflash,format=raw,unit=1,file=$RUN/vars.fd")
    WANT='fw=UEFI sb=OFF dddata=RW' ;;
  bios)
    # SeaBIOS (QEMU default firmware), i440fx like most legacy-only PCs
    MACHINE="pc,accel=kvm"
    WANT='fw=BIOS sb=NA dddata=RW' ;;
  *) echo "unknown mode $MODE" >&2; exit 2 ;;
esac

START=$(date +%s)
qemu-system-x86_64 -machine "$MACHINE" -cpu host -smp 2 -m 3072 \
  "${FW[@]}" \
  -device qemu-xhci,id=xhci \
  -drive "if=none,id=stick,format=raw,cache=writeback,file=$IMG" \
  -device usb-storage,bus=xhci.0,drive=stick,removable=on,bootindex=0 \
  -vga std -display none \
  -serial "file:$LOG" \
  -monitor "unix:$MON,server,nowait" \
  -nic none >"$RUN/qemu.out" 2>&1 &
QPID=$!

RESULT=FAIL; SECS=-1; LINE=""
while true; do
  NOW=$(date +%s)
  if grep -a -q 'DDPROBE-DONE' "$LOG" 2>/dev/null; then
    SECS=$((NOW - START))
    LINE=$(grep -a -o 'DDPROBE-DONE.*' "$LOG" | head -1 | tr -d '\r')
    if echo "$LINE" | grep -qF "$WANT"; then RESULT=PASS; fi
    break
  fi
  if ! kill -0 $QPID 2>/dev/null; then LINE="qemu exited: $(head -c 300 "$RUN/qemu.out")"; break; fi
  if [ $((NOW - START)) -ge "$TIMEOUT" ]; then LINE="timeout"; break; fi
  sleep 2
done

if kill -0 $QPID 2>/dev/null; then
  # Let the desktop finish painting, then take the screendump.
  [ "$RESULT" = PASS ] && sleep 15
  echo "screendump $RUN/screen.png -f png" | socat - "UNIX-CONNECT:$MON" >/dev/null || true
  sleep 2
  cp "$RUN/screen.png" "$OUT/$NAME.png" 2>/dev/null || true
  # ACPI power button first so the guest unmounts cleanly, then quit.
  echo "system_powerdown" | socat - "UNIX-CONNECT:$MON" >/dev/null || true
  for _ in $(seq 1 60); do kill -0 $QPID 2>/dev/null || break; sleep 1; done
  echo "quit" | socat - "UNIX-CONNECT:$MON" >/dev/null 2>&1 || true
  wait $QPID 2>/dev/null || true
fi
rm -rf "$RUN"

IMGM=$(grep -a -o 'DD-BOOT-OK.*' "$LOG" | head -1 | tr -d '\r')
printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$TAG" "$MODE" "$RESULT" "$SECS" "${IMGM:-no DD-BOOT-OK}" "$LINE" \
  | tee -a "$OUT/results.tsv"
[ "$RESULT" = PASS ]
