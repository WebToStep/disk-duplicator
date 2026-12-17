#!/bin/sh
# T-S01: synthetic disks with real NTFS volumes for the shrink tests. Runs in a Debian container (ntfs-3g, dosfstools, fdisk),
# unprivileged: the volumes are made in plain files (mkntfs, ntfscp) and copied into the disk image at their offsets.
#   make-ntfs.sh <dir> gpt   EFI (FAT), MSR, NTFS "C:" with files, NTFS recovery with a file; 202 MiB
#   make-ntfs.sh <dir> mbr   NTFS "C:" with files, NTFS recovery (type 0x27) with a file; 154 MiB
#   make-ntfs.sh <dir> tail  as gpt, but the only big file of C: lies at the end of the volume (most of C: is free)
#   make-ntfs.sh <dir> gap   as gpt, but C: is 80 MiB of its 128 MiB slot (as after a shrink in Windows): 48 MiB unallocated,
#                            filled with random junk, lie between C: and the recovery partition (T-S03)
# Writes <dir>/<kind>.img and <dir>/<kind>.sha (sha256 and NTFS path of every file, per partition number).
set -e
dir=$1; kind=$2
cd "$dir"
M=1048576
mkvol() { rm -f "$1"; truncate -s $(($2 * M)) "$1"; mkntfs -F -Q -q -s 512 -c 4096 -p $4 -H 255 -S 63 -L "$3" "$1" > /dev/null 2>&1; }
put() { # volume part name sizeKiB
    head -c $(($4 * 1024)) /dev/urandom > /tmp/put.bin
    ntfscp -f -q "$1" /tmp/put.bin "$3" > /dev/null
    echo "$(sha256sum /tmp/put.bin | cut -c1-64) $2 /$3" >> "$kind.sha"
}
rm -f "$kind.img" "$kind.sha"
if [ "$kind" = mbr ]; then
    truncate -s $((154 * M)) mbr.img
    printf 'label: dos\nunit: sectors\nstart=2048, size=262144, type=7\nstart=264192, size=49152, type=27\n' | sfdisk -q mbr.img
    mkvol c.vol 128 SYSTEM 2048
    i=0; while [ $i -lt 30 ]; do put c.vol 1 "file$i.bin" 1024; i=$((i + 1)); done
    put c.vol 1 small.txt 3
    mkvol r.vol 24 RECOVERY 264192
    put r.vol 2 winre.bin 2048
    dd if=c.vol of=mbr.img bs=$M seek=1 conv=notrunc status=none
    dd if=r.vol of=mbr.img bs=$M seek=129 conv=notrunc status=none
else
    truncate -s $((202 * M)) "$kind.img"
    cmib=128
    if [ "$kind" = gap ]; then cmib=80; fi
    printf 'label: gpt\nunit: sectors\nstart=2048, size=65536, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B\nstart=67584, size=32768, type=E3C9E316-0B5C-4DB8-817D-F92DF00215AE\nstart=100352, size=%d, type=EBD0A0A2-B9E5-4433-87C0-68B6B72699C7\nstart=362496, size=49152, type=DE94BBA4-06D1-4D40-A16A-BFD50179D6AC, attrs="RequiredPartition GUID:63"\n' $((cmib * 2048)) | sfdisk -q "$kind.img"
    rm -f efi.vol; truncate -s $((32 * M)) efi.vol; mkfs.vfat -F 16 -n EFI efi.vol > /dev/null
    mkvol c.vol $cmib SYSTEM 100352
    if [ "$kind" = tail ]; then
        # Fill the volume, add one file behind it, then empty the filler: little data, but it ends near the end of the volume.
        i=0; while [ $i -lt 23 ]; do head -c $((4 * M)) /dev/urandom > /tmp/f.bin; ntfscp -f -q c.vol /tmp/f.bin "fill$i.bin" > /dev/null; i=$((i + 1)); done
        put c.vol 3 last.bin 4096
        ntfsls -i -f c.vol | awk '/fill[0-9]*\.bin/ { print $1 }' | while read n; do ntfstruncate -f c.vol "$n" 0x80 '' 0 > /dev/null 2>&1 || ntfstruncate -f c.vol "$n" 0x80 0 > /dev/null; done
    else
        i=0; while [ $i -lt 40 ]; do put c.vol 3 "file$i.bin" 1024; i=$((i + 1)); done
        put c.vol 3 small.txt 3
    fi
    mkvol r.vol 24 RECOVERY 362496
    put r.vol 4 winre.bin 2048
    dd if=efi.vol of="$kind.img" bs=$M seek=1 conv=notrunc status=none
    dd if=c.vol of="$kind.img" bs=$M seek=49 conv=notrunc status=none
    dd if=r.vol of="$kind.img" bs=$M seek=177 conv=notrunc status=none
    # The unallocated gap behind the shorter C: holds junk, as the freed end of a volume does.
    if [ "$kind" = gap ]; then head -c $((48 * M)) /dev/urandom > /tmp/junk.bin; dd if=/tmp/junk.bin of="$kind.img" bs=$M seek=129 conv=notrunc status=none; rm -f /tmp/junk.bin; fi
fi
rm -f c.vol r.vol efi.vol /tmp/put.bin /tmp/f.bin
echo "made $kind.img"
