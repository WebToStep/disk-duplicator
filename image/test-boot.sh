#!/bin/bash
# Boots the live ISO in QEMU/KVM in three modes and waits for the DD-BOOT-OK marker on the serial port.
# Run inside a debian:trixie container with --privileged --device /dev/kvm.
# Input:  $OUT/live-image-amd64.hybrid.iso   Output: $OUT/boot-<mode>.{serial.log,png}, $OUT/boot-summary.txt
set -uo pipefail

OUT="${OUT:-/out}"
ISO="${ISO:-$OUT/live-image-amd64.hybrid.iso}"
TIMEOUT="${TIMEOUT:-300}"
DDDATA="${DDDATA:-}"          # DDDATA=1: attach a small exFAT disk labelled DDDATA (stick.json lang=ru + a dummy firmware file)
SUFFIX=""
[ -n "$DDDATA" ] && SUFFIX="-dddata"
MODES="${MODES:-uefi-sb uefi bios}"   # subset of modes to run
TMP=/tmp/ddtest
mkdir -p "$TMP" "$OUT"
export DEBIAN_FRONTEND=noninteractive

if ! command -v qemu-system-x86_64 >/dev/null; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends qemu-system-x86 qemu-utils ovmf seabios socat netpbm >/dev/null
fi
if [ -n "$DDDATA" ] && ! command -v mkfs.exfat >/dev/null; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends exfatprogs exfat-fuse fuse3 >/dev/null
fi
[ -e /dev/kvm ] || { echo "no /dev/kvm"; exit 2; }
[ -f "$ISO" ] || { echo "no ISO: $ISO"; exit 2; }

FW=/usr/share/OVMF
# Common devices: ISO attached as a USB mass storage device (like a stick), not as a CD.
common=(-m "${MEM:-3072}" -smp 2 -cpu host -enable-kvm -display none -vga std
        -device qemu-xhci,id=xhci
        -drive "if=none,id=stick,format=raw,file=$ISO,readonly=on"
        -device usb-storage,bus=xhci.0,drive=stick,bootindex=0
        -netdev user,id=n0 -device virtio-net-pci,netdev=n0
        -device usb-tablet)

# Data disk like the second partition of the stick: exFAT, label DDDATA (needs a privileged container)
make_dddata() {
    local img="$TMP/dddata.img" loop
    rm -f "$img"
    dd if=/dev/zero of="$img" bs=1M count=64 2>/dev/null
    mkfs.exfat -L DDDATA "$img" >/dev/null || return 1
    loop=$(losetup -f --show "$img") || return 1
    mkdir -p "$TMP/mnt"
    mount.exfat-fuse -o rw "$loop" "$TMP/mnt" >/dev/null 2>&1 || { losetup -d "$loop"; return 1; }
    mkdir -p "$TMP/mnt/DiskDuplicator/drivers/firmware/dd-test"
    printf '{"format":1,"lang":"ru"}' > "$TMP/mnt/DiskDuplicator/stick.json"
    echo "dummy firmware" > "$TMP/mnt/DiskDuplicator/drivers/firmware/dd-test/dummy.bin"
    umount "$TMP/mnt"; sleep 1; losetup -d "$loop"
    cp "$img" "$TMP/dddata.orig"
}
read_dddata() {   # prints the drivers log(s) written by the guest
    local img="$TMP/dddata.img" loop
    loop=$(losetup -f --show "$img") || return 1
    mount.exfat-fuse -o ro "$loop" "$TMP/mnt" >/dev/null 2>&1 && {
        ls -l "$TMP/mnt/DiskDuplicator/logs/" 2>/dev/null
        cp "$TMP/mnt/DiskDuplicator/logs/"drivers-*.log "$OUT/" 2>/dev/null
        umount "$TMP/mnt"; }
    sleep 1; losetup -d "$loop"
}
if [ -n "$DDDATA" ]; then
    make_dddata || { echo "cannot create the DDDATA disk (needs --privileged and fuse)"; exit 2; }
    common+=(-drive "if=none,id=data,format=raw,file=$TMP/dddata.img"
             -device usb-storage,bus=xhci.0,drive=data)
fi

run_mode() {
    local mode="$1"; shift
    case " $MODES " in *" $mode "*) ;; *) return 0 ;; esac
    local log="$OUT/boot-$mode$SUFFIX.serial.log" png="$OUT/boot-$mode$SUFFIX.png"
    local mon="$TMP/mon-$mode.sock" ppm="$TMP/$mode.ppm"
    rm -f "$log" "$png" "$mon"
    : > "$log"
    qemu-system-x86_64 "${common[@]}" "$@" \
        -serial "file:$log" -monitor "unix:$mon,server,nowait" \
        >"$TMP/qemu-$mode.out" 2>&1 &
    local pid=$! start=$SECONDS marker="" i
    for ((i = 0; i < TIMEOUT; i++)); do
        # Optional: press Enter a few times to pass a boot menu that has no timeout (KICK=1)
        if [ -n "${KICK:-}" ] && [ "$i" -ge 15 ] && [ "$i" -lt 60 ] && [ $((i % 5)) -eq 0 ] && [ -S "$mon" ]; then
            echo "sendkey ret" | socat - "UNIX-CONNECT:$mon" >/dev/null 2>&1
        fi
        marker=$(grep -a 'DD-BOOT-OK' "$log" | head -n 1)
        [ -n "$marker" ] && break
        kill -0 "$pid" 2>/dev/null || break
        sleep 1
    done
    local wall=$((SECONDS - start))
    if [ -n "$marker" ]; then sleep 20; fi   # let the desktop finish drawing
    if [ -S "$mon" ]; then
        echo "screendump $ppm" | socat - "UNIX-CONNECT:$mon" >/dev/null 2>&1
        sleep 2
        [ -s "$ppm" ] && pnmtopng "$ppm" > "$png" 2>/dev/null
        echo quit | socat - "UNIX-CONNECT:$mon" >/dev/null 2>&1
    fi
    sleep 1; kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
    if [ -n "$DDDATA" ]; then echo "$mode: files on the DDDATA disk after the boot:"; read_dddata; fi
    if [ -n "$marker" ] && [ -n "$DDDATA" ]; then
        # scenario checks: Russian session, firmware copied (marker + evidence lines), drivers log on the stick
        local ok=1
        case "$marker" in *"LANG=ru_RU.UTF-8"*) ;; *) echo "$mode: FAIL session LANG is not ru_RU.UTF-8"; ok=0 ;; esac
        case "$marker" in *"USERFW=1"*) ;; *) echo "$mode: FAIL USERFW is not 1"; ok=0 ;; esac
        case "$marker" in *"DRVLOG=none"*|*"DRVLOG= "*) echo "$mode: FAIL no drivers log"; ok=0 ;; esac
        grep -a 'DD-STICK-FWFILE /lib/firmware/dd-test/dummy.bin' "$log" >/dev/null \
            || { echo "$mode: FAIL dummy firmware not in /lib/firmware"; ok=0; }
        grep -a 'DD-STICK-' "$log" | tr -d '\r'
        [ "$ok" = 1 ] || marker=""
    fi
    if [ -n "$marker" ]; then
        echo "$mode: PASS wall=${wall}s marker: $marker"
        return 0
    fi
    echo "$mode: FAIL (no marker in ${wall}s); see $log and $TMP/qemu-$mode.out"
    cp "$TMP/qemu-$mode.out" "$OUT/boot-$mode$SUFFIX.qemu.out" 2>/dev/null
    return 1
}

exec > >(tee "$OUT/boot-summary.txt") 2>&1
fail=0
{
    # (a) UEFI with Secure Boot ON, Microsoft keys enrolled
    cp "$FW/OVMF_VARS_4M.ms.fd" "$TMP/vars-sb.fd"
    run_mode uefi-sb -machine q35,smm=on,accel=kvm \
        -global driver=cfi.pflash01,property=secure,value=on \
        -drive "if=pflash,format=raw,unit=0,file=$FW/OVMF_CODE_4M.secboot.fd,readonly=on" \
        -drive "if=pflash,format=raw,unit=1,file=$TMP/vars-sb.fd" || fail=1

    # (b) UEFI without Secure Boot
    cp "$FW/OVMF_VARS_4M.fd" "$TMP/vars-nosb.fd"
    run_mode uefi -machine q35,accel=kvm \
        -drive "if=pflash,format=raw,unit=0,file=$FW/OVMF_CODE_4M.fd,readonly=on" \
        -drive "if=pflash,format=raw,unit=1,file=$TMP/vars-nosb.fd" || fail=1

    # (c) legacy BIOS (SeaBIOS)
    run_mode bios -machine pc,accel=kvm || fail=1
}

case " $MODES " in *" uefi-sb "*)
grep -q 'SB=1' "$OUT/boot-uefi-sb$SUFFIX.serial.log" 2>/dev/null \
    && echo "uefi-sb: Secure Boot confirmed inside the guest (SB=1)"  \
    || { echo "uefi-sb: Secure Boot NOT confirmed (no SB=1)" ; fail=1; }
;; esac
exit $fail
