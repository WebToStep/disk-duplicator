#!/bin/bash
# Boot test of an assembled stick: release outputs -> 8 GiB stick image -> QEMU as a USB stick.
# Run inside a debian:trixie container with --privileged --device /dev/kvm (never skipped without KVM: it fails):
#   docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --device /dev/kvm \
#       -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/test-stick.sh
# Input:  $REL (default /out/release): head.bin, p1.img.gz, usb-manifest.json (from release.sh)
# Output: $RES (default /out/stick-test): stick-<name>.serial.log, stick-<name>.png, summary.txt
#
# Steps (every step must pass, otherwise exit code 1):
#   1. the files match the manifest; p1.img.gz is unpacked, its SHA-256 must be rawSha256
#   2. assemble-stick.py create: 8 GiB stick, p2 exFAT DDDATA with DiskDuplicator/stick.json {"format":1,"lang":"ru"}
#   3. boot as qemu-xhci + usb-storage in uefi-sb, uefi and bios: DD-BOOT-OK, SB=1 (uefi-sb), LANG=ru_RU.UTF-8, STICK=yes/yes
#   4. one more boot (uefi-sb) with 2048 MB RAM
#   5. a file is written to p2, assemble-stick.py update with the same release, the file must be unchanged
#      and the updated stick must boot (bios) with the same checks
# Environment: MEM (3072), TIMEOUT (300 s per boot), KEEP=1 keeps the stick image, SHOT=drivers adds a screenshot of the Drivers window.
set -uo pipefail

SRC="$(cd "$(dirname "$0")" && pwd)"
OUT="${OUT:-/out}"
REL="${REL:-$OUT/release}"
RES="${RES:-$OUT/stick-test}"
MEM="${MEM:-3072}"
TIMEOUT="${TIMEOUT:-300}"
TMP="${TMPDIR_STICK:-/tmp/ddstick}"
STICK="$TMP/stick.img"
P1="$TMP/p1.img"
export DEBIAN_FRONTEND=noninteractive

mkdir -p "$TMP" "$RES"
rm -f "$RES"/stick-*.serial.log "$RES"/stick-*.png "$RES"/summary.txt
exec > >(tee "$RES/summary.txt") 2>&1

fail=0
bad() { echo "FAIL: $*"; fail=1; }
die() { echo "FATAL: $*"; exit 1; }

# --- the boot test needs KVM: without it the run fails loudly -----------------------------------
[ -e /dev/kvm ] || die "no /dev/kvm: the boot test cannot run (it is never skipped). Use a host with KVM and pass --device /dev/kvm."
[ -r /dev/kvm ] && [ -w /dev/kvm ] || die "/dev/kvm exists but is not usable (permissions)"

for f in head.bin p1.img.gz usb-manifest.json; do [ -s "$REL/$f" ] || die "missing release file: $REL/$f"; done

echo "== install tools"
if ! command -v qemu-system-x86_64 >/dev/null || ! command -v mkfs.exfat >/dev/null || ! command -v socat >/dev/null \
   || ! command -v pnmtopng >/dev/null || ! command -v python3 >/dev/null; then
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends qemu-system-x86 qemu-utils ovmf seabios socat netpbm \
        exfatprogs exfat-fuse fuse3 python3 gzip util-linux >/dev/null || die "cannot install tools"
fi
FW=/usr/share/OVMF
for f in OVMF_CODE_4M.secboot.fd OVMF_VARS_4M.ms.fd OVMF_CODE_4M.fd OVMF_VARS_4M.fd; do [ -f "$FW/$f" ] || die "missing $FW/$f"; done

# --- 1. release files against the manifest ----------------------------------------------------------
echo "== 1. release files"
python3 -I - "$REL" <<'EOF' || die "release files do not match the manifest"
import hashlib, json, os, sys
rel = sys.argv[1]
m = json.load(open(os.path.join(rel, "usb-manifest.json"), encoding="utf-8"))
def sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()
for f in m["files"]:
    p = os.path.join(rel, f["name"])
    assert os.path.getsize(p) == f["size"], "%s size" % f["name"]
    assert sha(p) == f["sha256"], "%s sha256" % f["name"]
    print("%-10s %12d bytes  sha256 ok" % (f["name"], f["size"]))
EOF
RAW=$(python3 -I -c 'import json,sys; m=json.load(open(sys.argv[1])); print([f for f in m["files"] if f["role"]=="p1"][0]["rawSha256"])' "$REL/usb-manifest.json")
rm -f "$P1"
gzip -dc "$REL/p1.img.gz" > "$P1" || die "cannot unpack p1.img.gz"
[ "$(sha256sum < "$P1" | cut -d' ' -f1)" = "$RAW" ] || die "unpacked p1.img.gz does not match rawSha256"
echo "p1.img.gz unpacked: rawSha256 ok"

# --- 2. assemble the stick (the model of the Windows program) --------------------------------------------
echo "== 2. create the stick"
rm -f "$STICK"
python3 -I "$SRC/tools/assemble-stick.py" create --head "$REL/head.bin" --p1 "$P1" --out "$STICK" --size 8G || die "assemble-stick create failed"
rm -f "$P1"

# p2 helpers: loop device over partition 2 (offset and size from the MBR), exfat-fuse or kernel exfat
p2_geom() {   # prints "<offset bytes> <size bytes>"
    python3 -I -c '
import struct, sys
with open(sys.argv[1], "rb") as f:
    mbr = f.read(512)
lba, cnt = struct.unpack("<II", mbr[462 + 8:462 + 16])
print(lba * 512, cnt * 512)' "$STICK"
}
P2LOOP=""
p2_mount() {  # p2_mount rw|ro -> mounted on $TMP/p2
    local g off len
    g=$(p2_geom); off=${g% *}; len=${g#* }
    P2LOOP=$(losetup -f --show -o "$off" --sizelimit "$len" "$STICK") || return 1
    mkdir -p "$TMP/p2"
    mount -t exfat -o "$1" "$P2LOOP" "$TMP/p2" 2>/dev/null && return 0
    mount.exfat-fuse -o "$1" "$P2LOOP" "$TMP/p2" >/dev/null 2>&1 && return 0
    losetup -d "$P2LOOP"; P2LOOP=""; return 1
}
p2_umount() {
    sync
    umount "$TMP/p2" 2>/dev/null || fusermount3 -u "$TMP/p2" 2>/dev/null || fusermount -u "$TMP/p2" 2>/dev/null
    sleep 1
    [ -n "$P2LOOP" ] && losetup -d "$P2LOOP"; P2LOOP=""
}

p2_mount rw || die "cannot mount p2 of the stick (needs --privileged)"
mkdir -p "$TMP/p2/DiskDuplicator"
printf '{"format":1,"lang":"ru"}' > "$TMP/p2/DiskDuplicator/stick.json"
p2_umount
echo "p2: exFAT, label DDDATA, DiskDuplicator/stick.json lang=ru"

# --- 3. boots ---------------------------------------------------------------------------------------------------
# boot <name> <mode> <mem>: boots $STICK, waits for the marker, checks it, takes a screenshot.
# Sets MARKER, WALL. Returns 0 on PASS.
MARKER=""; WALL=0
boot() {
    local name="$1" mode="$2" mem="$3" run="$TMP/run-$1" log="$RES/stick-$1.serial.log" png="$RES/stick-$1.png"
    local mach fwargs
    rm -rf "$run"; mkdir -p "$run"; : > "$log"
    fwargs=()
    case "$mode" in
        uefi-sb)
            cp "$FW/OVMF_VARS_4M.ms.fd" "$run/vars.fd"
            mach="q35,smm=on,accel=kvm"
            fwargs=(-global driver=cfi.pflash01,property=secure,value=on
                    -drive "if=pflash,format=raw,unit=0,file=$FW/OVMF_CODE_4M.secboot.fd,readonly=on"
                    -drive "if=pflash,format=raw,unit=1,file=$run/vars.fd") ;;
        uefi)
            cp "$FW/OVMF_VARS_4M.fd" "$run/vars.fd"
            mach="q35,accel=kvm"
            fwargs=(-drive "if=pflash,format=raw,unit=0,file=$FW/OVMF_CODE_4M.fd,readonly=on"
                    -drive "if=pflash,format=raw,unit=1,file=$run/vars.fd") ;;
        bios) mach="pc,accel=kvm" ;;
        *) die "unknown mode $mode" ;;
    esac
    qemu-system-x86_64 -machine "$mach" -cpu host -smp 2 -m "$mem" -enable-kvm -display none -vga std \
        "${fwargs[@]}" \
        -device qemu-xhci,id=xhci \
        -drive "if=none,id=stick,format=raw,cache=writeback,file=$STICK" \
        -device usb-storage,bus=xhci.0,drive=stick,removable=on,bootindex=0 \
        -netdev user,id=n0 -device virtio-net-pci,netdev=n0 -device usb-tablet \
        -serial "file:$log" -monitor "unix:$run/mon.sock,server,nowait" -qmp "unix:$run/qmp.sock,server,nowait" \
        >"$run/qemu.out" 2>&1 &
    local pid=$! start=$SECONDS i
    MARKER=""
    for ((i = 0; i < TIMEOUT; i++)); do
        MARKER=$(grep -a -m1 'DD-BOOT-OK' "$log" | tr -d '\r')
        [ -n "$MARKER" ] && break
        kill -0 "$pid" 2>/dev/null || break
        sleep 1
    done
    WALL=$((SECONDS - start))
    if [ -n "$MARKER" ]; then
        sleep 20    # let the desktop finish drawing
        if [ "${SHOT:-}" = drivers ] && [ "$name" = "${SHOT_BOOT:-bios}" ]; then shot_drivers "$run" "$RES/stick-$name-drivers.png"; fi
    fi
    if [ -S "$run/mon.sock" ]; then
        echo "screendump $run/s.ppm" | socat - "UNIX-CONNECT:$run/mon.sock" >/dev/null 2>&1
        sleep 2
        [ -s "$run/s.ppm" ] && pnmtopng "$run/s.ppm" > "$png" 2>/dev/null
        # clean shutdown (ACPI power button) so exFAT on p2 is unmounted, then quit
        echo system_powerdown | socat - "UNIX-CONNECT:$run/mon.sock" >/dev/null 2>&1
        for i in $(seq 1 40); do kill -0 "$pid" 2>/dev/null || break; sleep 1; done
        echo quit | socat - "UNIX-CONNECT:$run/mon.sock" >/dev/null 2>&1
    fi
    sleep 1; kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
    cp "$run/qemu.out" "$RES/stick-$name.qemu.out" 2>/dev/null

    local ok=1 why=""
    [ -n "$MARKER" ] || { echo "$name: FAIL no DD-BOOT-OK in ${WALL}s (see $log)"; return 1; }
    case "$mode" in
        uefi-sb) case "$MARKER" in *" SB=1 "*) ;; *) ok=0; why="$why SB=1 missing;" ;; esac ;;
        # plain UEFI: this OVMF has no SecureBoot variable (SB=unknown) or it is 0; SB=1 would mean the wrong firmware
        uefi)    case "$MARKER" in *" SB=1 "*) ok=0; why="$why Secure Boot is on;" ;; esac ;;
    esac
    case "$mode" in uefi*) case "$MARKER" in *"FW=uefi"*) ;; *) ok=0; why="$why FW=uefi missing;" ;; esac ;;
                    bios)  case "$MARKER" in *"FW=bios"*) ;; *) ok=0; why="$why FW=bios missing;" ;; esac ;; esac
    case "$MARKER" in *"LANG=ru_RU.UTF-8"*) ;; *) ok=0; why="$why LANG is not ru_RU.UTF-8;" ;; esac
    case "$MARKER" in *"STICK=yes/yes"*) ;; *) ok=0; why="$why STICK is not yes/yes;" ;; esac
    if [ "$ok" = 1 ]; then
        echo "$name: PASS wall=${WALL}s mode=$mode mem=${mem}M"
        echo "   $MARKER"
        return 0
    fi
    echo "$name: FAIL wall=${WALL}s mode=$mode mem=${mem}M:$why"
    echo "   $MARKER"
    return 1
}

# Opens the Drivers window: a click on its desktop icon through QMP (absolute pointer) and Return, then takes a screenshot.
# Icons: 5 icons in a column at the left, top to bottom: Disk Duplicator, Files, Browser, Drivers, Shut down (Drivers is the 4th, y about 500).
shot_drivers() {
    local run="$1" out="$2"
    python3 -I - "$run/qmp.sock" "${DRIVERS_X:-76}" "${DRIVERS_Y:-500}" <<'EOF'
import json, socket, sys, time
path, x, y = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
W, H = 1280, 800
s = socket.socket(socket.AF_UNIX); s.connect(path); f = s.makefile("rw")
def send(o):
    f.write(json.dumps(o) + "\n"); f.flush(); time.sleep(0.15)
f.readline()
send({"execute": "qmp_capabilities"})
def ev(*e): send({"execute": "input-send-event", "arguments": {"events": list(e)}})
def pos(): ev({"type": "abs", "data": {"axis": "x", "value": x * 32767 // W}}, {"type": "abs", "data": {"axis": "y", "value": y * 32767 // H}})
def btn(down): ev({"type": "btn", "data": {"button": "left", "down": down}})
pos(); time.sleep(0.5)
btn(True); btn(False)          # selects the icon; Return (below) starts it
EOF
    sleep 1; echo "sendkey ret" | socat - "UNIX-CONNECT:$run/mon.sock" >/dev/null 2>&1
    sleep 15   # the Drivers window gathers lspci/lsusb/dmesg
    echo "screendump $run/d.ppm" | socat - "UNIX-CONNECT:$run/mon.sock" >/dev/null 2>&1
    sleep 2
    [ -s "$run/d.ppm" ] && pnmtopng "$run/d.ppm" > "$out" 2>/dev/null
}

echo "== 3. boots (RAM ${MEM} MB)"
for mode in uefi-sb uefi bios; do
    boot "$mode" "$mode" "$MEM" || bad "boot $mode"
done
echo "== 4. boot with 2048 MB RAM"
boot "uefi-sb-2g" uefi-sb 2048 || bad "boot uefi-sb with 2048 MB"

# --- 5. update keeps p2 ----------------------------------------------------------------------------------------------------
echo "== 5. update with the same release; p2 must stay"
p2_mount rw || die "cannot mount p2"
mkdir -p "$TMP/p2/DiskDuplicator/user-data"
head -c 3000000 /dev/urandom > "$TMP/p2/DiskDuplicator/user-data/keep.bin"
echo "written before the update $(date)" > "$TMP/p2/keep.txt"
BEFORE=$(cd "$TMP/p2" && sha256sum keep.txt DiskDuplicator/user-data/keep.bin DiskDuplicator/stick.json)
p2_umount
echo "$BEFORE"

P1U="$TMP/p1u.img"
gzip -dc "$REL/p1.img.gz" > "$P1U" || die "cannot unpack p1.img.gz"
python3 -I "$SRC/tools/assemble-stick.py" update --head "$REL/head.bin" --p1 "$P1U" --out "$STICK" || bad "assemble-stick update failed"
rm -f "$P1U"

p2_mount ro || die "cannot mount p2 after the update"
AFTER=$(cd "$TMP/p2" && sha256sum keep.txt DiskDuplicator/user-data/keep.bin DiskDuplicator/stick.json)
p2_umount
if [ "$BEFORE" = "$AFTER" ]; then echo "update: p2 files unchanged (keep.txt, keep.bin, stick.json): OK"; else bad "p2 changed by the update"; echo "$AFTER"; fi

boot "updated-bios" bios "$MEM" || bad "boot of the updated stick (bios)"
p2_mount ro || die "cannot mount p2 after the boot"
AFTER2=$(cd "$TMP/p2" && sha256sum keep.txt DiskDuplicator/user-data/keep.bin DiskDuplicator/stick.json)
p2_umount
[ "$BEFORE" = "$AFTER2" ] && echo "after the boot of the updated stick: p2 files unchanged: OK" || bad "p2 changed after the boot of the updated stick"

[ "${KEEP:-}" = 1 ] || rm -f "$STICK"
rm -rf "$TMP"/run-* "$TMP/p2"
echo "== result"
if [ "$fail" = 0 ]; then echo "STICK TEST: PASS"; else echo "STICK TEST: FAIL"; fi
exit "$fail"
