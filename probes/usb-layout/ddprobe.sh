#!/bin/sh
# Guest side of probe T-U02. Installed into the live system through the
# overlay /live/zz-ddprobe.squashfs (live-boot stacks every *.squashfs in
# /live), started by systemd as root. Waits for the Xfce desktop, checks
# firmware / Secure Boot / DDDATA, writes to DDDATA and reports on the serial
# port, ending with one "DDPROBE-DONE ..." line for the host.
#
# The report is collected in a file and written to /dev/ttyS0 at the end with
# a fresh open: agetty on ttyS0 calls vhangup(), which breaks file
# descriptors opened on the port before it.
R=/run/ddprobe.txt
: > $R
log() { echo "DDPROBE $*" >> $R; }

i=0
until pgrep -x xfdesktop >/dev/null && pgrep -x xfce4-panel >/dev/null; do
  i=$((i + 1))
  if [ $i -gt 900 ]; then echo "DDPROBE-DONE result=FAIL reason=no-desktop" > /dev/ttyS0; exit 1; fi
  sleep 1
done
desk=$(cut -d' ' -f1 /proc/uptime)
log "desktop up at uptime ${desk}s"

if [ -d /sys/firmware/efi ]; then
  fw=UEFI
  v=$(od -An -t u1 /sys/firmware/efi/efivars/SecureBoot-8be4df61-93ca-11d2-aa0d-00e098032b8c 2>/dev/null | awk '{print $NF}')
  if [ "$v" = 1 ]; then sb=ON; else sb=OFF; fi
else
  fw=BIOS; sb=NA
fi
log "firmware=$fw secureboot=$sb (efivar SecureBoot)"
dmesg | grep -i -E 'secure ?boot' | head -3 | sed 's/^/DDPROBE dmesg: /' >> $R
log "cmdline: $(cat /proc/cmdline)"
log "medium: $(findmnt -n -o SOURCE,FSTYPE,OPTIONS /run/live/medium)"
build=$(cat /run/live/medium/live/dd-build-id 2>/dev/null)
log "build-id: $build"
boot_dev=$(readlink -f /dev/disk/by-label/DDBOOT 2>/dev/null)
data_dev=$(readlink -f /dev/disk/by-label/DDDATA 2>/dev/null)
log "by-label: DDBOOT=$boot_dev DDDATA=$data_dev"
lsblk -o NAME,SIZE,FSTYPE,LABEL,PARTTYPE,MOUNTPOINTS | sed 's/^/DDPROBE lsblk: /' >> $R

p2=FAIL
if [ -b "$data_dev" ]; then
  mp=$(findmnt -n -o TARGET -S "$data_dev" | head -1)
  own=0
  if [ -z "$mp" ]; then
    mp=/mnt/dddata; mkdir -p "$mp"
    mount -t exfat -o rw "$data_dev" "$mp" && own=1
  fi
  log "DDDATA mounted at $mp: $(findmnt -n -o FSTYPE,OPTIONS "$mp")"
  if findmnt -n -o OPTIONS "$mp" | grep -q '^rw'; then
    mkdir -p "$mp/probe"
    if [ -f "$mp/probe/history.txt" ]; then
      log "p2 history before this boot:"
      sed 's/^/DDPROBE   | /' "$mp/probe/history.txt" >> $R
    else
      log "p2 history before this boot: none"
    fi
    line="boot build=$build fw=$fw sb=$sb at=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "$line" >> "$mp/probe/history.txt"
    sync
    if tail -1 "$mp/probe/history.txt" | grep -qF "$line"; then p2=RW; fi
    hist=$(wc -l < "$mp/probe/history.txt")
    if [ $own = 1 ]; then umount "$mp"; fi
  fi
fi
log "DDPROBE-DONE result=OK fw=$fw sb=$sb dddata=$p2 history_lines=${hist:-0} build=$build desktop_uptime=$desk"

for _ in 1 2 3 4 5; do
  cat $R > /dev/ttyS0 && exit 0
  sleep 2
done
exit 1
