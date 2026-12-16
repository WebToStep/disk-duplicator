#!/bin/sh
# T-S01: checks a disk image written by a shrinking clone or restore, with the ntfs-3g tools (unprivileged, no mount).
#   check-ntfs.sh <disk image> <sha list from make-ntfs.sh>
# Every NTFS partition: ntfsfix -n (no changes), ntfsinfo -m, ntfsresize --info; every file of the list is read with ntfscat
# and its sha256 compared. Prints "CHECK OK" at the end when everything holds, "CHECK FAILED: <what>" otherwise.
img=$1; list=$2
fail=0
sfdisk -d "$img" > /tmp/table.txt 2>/tmp/sfdisk.err || { echo "CHECK FAILED: sfdisk cannot read the table"; cat /tmp/sfdisk.err; exit 1; }
if grep -qi "warn\|corrupt\|mismatch" /tmp/sfdisk.err; then echo "sfdisk complains:"; cat /tmp/sfdisk.err; fail=1; fi
sfdisk --verify "$img" > /tmp/verify.txt 2>&1 || { echo "CHECK FAILED: sfdisk --verify"; cat /tmp/verify.txt; fail=1; }
grep -iv "no errors detected" /tmp/verify.txt | grep -i "problem\|error" && fail=1
for n in 1 2 3 4; do
    line=$(grep "^$img$n :" /tmp/table.txt) || continue
    start=$(echo "$line" | sed 's/.*start= *\([0-9]*\).*/\1/'); size=$(echo "$line" | sed 's/.*size= *\([0-9]*\).*/\1/')
    dd if="$img" of=/tmp/p$n.vol bs=512 skip=$start count=$size status=none
    if [ "$(dd if=/tmp/p$n.vol bs=1 skip=3 count=4 status=none)" != "NTFS" ]; then rm -f /tmp/p$n.vol; continue; fi
    echo "--- partition $n: start $start, $size sectors"
    ntfsfix -n /tmp/p$n.vol > /tmp/fix.txt 2>&1 || { echo "CHECK FAILED: ntfsfix -n on partition $n"; fail=1; }
    cat /tmp/fix.txt
    ntfsinfo -m -f /tmp/p$n.vol > /tmp/info.txt 2>&1 || { echo "CHECK FAILED: ntfsinfo on partition $n"; cat /tmp/info.txt; fail=1; }
    grep -i "Volume Size in Clusters\|Cluster Size:\|Volume Flags\|Free Clusters" /tmp/info.txt
    ntfsresize --info --no-progress-bar -f /tmp/p$n.vol > /tmp/rs.txt 2>&1 || { echo "CHECK FAILED: ntfsresize --info on partition $n"; fail=1; }
    grep -i "volume size\|device size\|in use\|error\|inconsisten\|might resize" /tmp/rs.txt
    # The boot sector's sector count leaves the last sector of the partition for the backup boot sector, which must match.
    dd if=/tmp/p$n.vol bs=512 count=1 status=none > /tmp/boot.bin
    dd if=/tmp/p$n.vol bs=512 skip=$((size - 1)) count=1 status=none > /tmp/backup.bin
    cmp -s /tmp/boot.bin /tmp/backup.bin || { echo "CHECK FAILED: the backup boot sector of partition $n differs"; fail=1; }
    hidden=$(od -An -t u4 -j 28 -N 4 /tmp/boot.bin | tr -d ' ')
    [ "$hidden" = "$start" ] || { echo "CHECK FAILED: partition $n starts at $start, its boot sector says $hidden"; fail=1; }
    grep " $n /" "$list" | while read sum part path; do
        got=$(ntfscat -f /tmp/p$n.vol "$path" 2>/dev/null | sha256sum | cut -c1-64)
        if [ "$got" != "$sum" ]; then echo "CHECK FAILED: $path on partition $n"; echo bad > /tmp/badfile; fi
    done
    echo "files of partition $n: $(grep -c " $n /" "$list") compared"
    rm -f /tmp/p$n.vol
done
[ -f /tmp/badfile ] && { fail=1; rm -f /tmp/badfile; }
if [ $fail -eq 0 ]; then echo "CHECK OK"; else echo "CHECK FAILED"; fi
