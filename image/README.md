# Live image of the bootable USB stick

Debian 13 (trixie) live system with Xfce, built with live-build. The Windows program
writes it to the stick (see `docs/BOOT_USB.md`, sections 3 and 5). This folder is the
recipe, the build script and the QEMU boot test.

## What is in the image

| Group | Packages |
|---|---|
| Base | kernel `linux-image-amd64` from trixie-backports (signed), `shim-signed`, `grub-efi-amd64-signed`, GRUB for BIOS; Secure Boot works |
| Hardware | `firmware-linux-free`, `-nonfree`, `-misc-nonfree`, `-iwlwifi`, `-realtek`, `-amd-graphics`, Intel and AMD microcode |
| Desktop | Xfce 4.20 (`xfce4`), whisker menu, xkb plugin, lightdm (autologin), Thunar, gvfs, NetworkManager |
| Look | Greybird theme, Papirus icons, Noto fonts (Sans 11), colour emoji, `librsvg2-common` (needed for SVG icons) |
| Disks | `ntfs-3g`, exFAT, FAT, ext4, Btrfs, XFS, `cryptsetup`, `smartmontools`, `parted`, `gparted`, udisks2 |
| Files | Firefox ESR (+ ru), Ristretto, Atril, Mousepad, Xarchiver (+ 7zip, unzip, thunar-archive-plugin), mpv, LibreOffice Writer and Calc (+ ru) |
| Program runtime | `mono-runtime`, `libmono-system-core4.0-cil`, `libmono-system-management4.0-cil`, `python3-gi`, `gir1.2-gtk-3.0`, `gir1.2-webkit2-4.1` |

`--apt-recommends false`: anything needed has to be listed in
`config/package-lists/dd.list.chroot`.

Image budget: **1 400 000 000 bytes** for the ISO. `build.sh` fails when it is exceeded.

## Layout and look

- One panel at the bottom (40 px): whisker menu button on the left, window buttons,
  tray, keyboard layout indicator, clock.
- Greybird (GTK and window manager) and Papirus icons are set in `/etc/skel` (xfconf
  channels `xsettings`, `xfwm4`, `xfce4-panel`, `xfce4-desktop`) and in
  `/etc/gtk-3.0/settings.ini`. The panel config exists in the user template, so there is no
  first-run "panel setup" dialog.
- Keyboard layouts `us,ru`, Alt+Shift switches (`/etc/default/keyboard` and an Xorg
  `00-keyboard.conf`).
- `xdg-user-dirs` updates are disabled (`/etc/xdg/user-dirs.conf`), so the folder
  `~/Desktop` with the launchers is the same in every language.
- Desktop icons (`/etc/skel/Desktop/*.desktop`, names in English and Russian):
  Disk Duplicator, Files, Browser, Drivers, Shut down, top to bottom. xfdesktop places the icons in the
  directory listing order of `~/Desktop` (on the live system a tmpfs, which lists the newest file first), and
  `/etc/skel` is copied in the alphabetical order of the file names, so the files are named `1-shutdown`,
  `2-drivers`, `3-browser`, `4-files`, `5-disk-duplicator` (the visible names come from `Name=`). Checked with the
  same squashfs -> tmpfs copy in a dev container and on a screenshot of the booted image.
- xfdesktop asks "Untrusted application launcher" for a `.desktop` file on the desktop unless the file has the
  metadata `metadata::xfce-exe-checksum` = its SHA-256 (the executable bit alone is not enough). The autostart entry
  `/etc/xdg/autostart/dd-trust-launchers.desktop` runs `dd-trust-launchers`, which sets it with `gio set` for every
  launcher in `~/Desktop` at the start of each session (`libglib2.0-bin` and gvfs are in the image).

## Language and `stick.json`

Locales `en_US.UTF-8` and `ru_RU.UTF-8` are generated at build time. At every boot the
service `dd-stick-setup.service` (before the display manager) finds the exFAT volume
labelled `DDDATA`, mounts it on `/media/DDDATA` and reads `DiskDuplicator/stick.json`. It waits for the volume only
while the boot medium's disk has another partition that udev has not identified yet (at most about 9 s); when
DDDATA is already there, or there is nothing left to probe, there is no wait:

```json
{"format":1,"lang":"ru"}
```

- `lang`: `"ru"` (any value starting with `ru`, case-insensitive) selects Russian;
  everything else, a missing key, a broken file or a missing volume selects English.
- `format`: stick.json format version, currently 1; the image does not depend on it.
  The Windows program writes more fields (system version, date), the image ignores them.
- A UTF-8 BOM is accepted. The parser is 10 lines of `python3 -I` with a timeout.
- The language is applied through `/etc/default/locale` (read by PAM for the lightdm
  session) before lightdm starts.

## Drivers folder

On the DDDATA volume (visible in Windows):

```
DiskDuplicator\drivers\firmware\...   copied to /lib/firmware (same sub-folders), then udev is re-triggered
DiskDuplicator\drivers\*.deb          installed with dpkg -i, then depmod -a
DiskDuplicator\logs\drivers-<date>.log  log of what was done (written when drivers\ exists)
```

- It runs at every boot, before the display manager, in the live overlay (nothing is
  written to the PC). Every step has a timeout and errors are only logged, so a missing,
  read-only or broken DDDATA never blocks the boot (the service itself has a 90 s limit).
- The desktop icon "Drivers" opens a window (`dd-desktop drivers`) with PCI and USB devices
  that have no driver (host, ISA and PCI bridges are left out: they need none), kernel firmware load errors, a short guide and the result of this
  boot.
- Limits: Windows drivers (`.inf`) do not work in Linux; unsigned kernel modules (`.ko`)
  load only with Secure Boot turned off; firmware files and signed packages work with it on.

## Disks

- NTFS: only `ntfs-3g`. The kernel `ntfs3` driver, which udisks2 2.10 prefers by
  default (`ntfs_drivers=ntfs3,ntfs`), is blocked (`/etc/modprobe.d/dd-ntfs.conf`) and
  udisks2 is set to `ntfs_drivers=ntfs` (`/etc/udisks2/mount_options.conf`). Checked in
  trixie: ntfs-3g 2022.10.3 mounts a hibernated / Fast Startup volume read-only by itself
  ("Falling back to read-only mount because the NTFS partition is in an unsafe state"),
  also when `rw` is requested.
- BitLocker: udisks2 2.10 and cryptsetup 2.7 (`libblockdev-crypto`) detect BitLocker; the
  file manager shows the volume as locked and asks for the password or the 48-digit
  recovery key. Not verified end to end in this recipe (no BitLocker test volume).
- Internal disks are not auto-mounted (gvfs mounts only removable and hot-plug media);
  they are mounted on a click in Thunar.

## Desktop icon "Disk Duplicator"

Stage 1: opens `/media/DDDATA/DiskDuplicator` in Thunar (the Windows program lives there).

**TODO (stage 2):** start the Linux build of Disk Duplicator (`linux\app-<version>.pkg`)
from `dd-desktop app` (`config/includes.chroot_after_packages/usr/local/bin/dd-desktop`,
function `cmd_app`) instead of opening the folder.

## Build

Needs Docker (output dir is mounted as /out). One container at a time, limited to 3 CPUs and 6 GB:

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --name dd-s0-tu01-build \
        -v <repo>/image:/image:ro -v dd-s0-tu01-cache:/work/cache -v <outdir>:/out debian:trixie bash /image/build.sh

Writes `live-image-amd64.hybrid.iso`, `sizes.txt`, `packages.txt`, `build.log` to
`<outdir>`. Prints the ISO size, squashfs size and package count and exits non-zero when the
ISO is over `ISO_BUDGET` (default 1400000000).

## Boot test

Needs /dev/kvm. QEMU runs with `-smp 2 -m 3072` (`MEM=2048` for the 2 GB check):

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --device /dev/kvm --name dd-s0-tu01-test \
        -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/test-boot.sh

Boots the ISO as a USB stick in UEFI + Secure Boot, UEFI and BIOS (`MODES="uefi bios"` selects).
PASS means the serial port got a `DD-BOOT-OK` line once `xfce4-session`, `xfdesktop` and
`xfce4-panel` run:

    DD-BOOT-OK <uptime> FW=<uefi|bios> SB=<1|0|na> KERNEL=... LOCKDOWN=... LANG=<session LANG> STICK=<found/mounted> USERFW=<n> DRVLOG=<path|none>

`DDDATA=1` attaches a 64 MB exFAT disk labelled DDDATA with
`DiskDuplicator/stick.json` = `{"format":1,"lang":"ru"}` and a dummy firmware file
`drivers/firmware/dd-test/dummy.bin`. The run passes only when the session LANG is
`ru_RU.UTF-8`, the file is in `/lib/firmware` and a drivers log exists (it is also read back
from the disk image). Output files get the suffix `-dddata`. This needs `--privileged`
(loop device, exfat-fuse).

On Git Bash for Windows prefix docker commands with `MSYS_NO_PATHCONV=1`.
Outputs: ISO, `sizes.txt`, `boot-<mode>.serial.log`, `boot-<mode>.png`, `boot-summary.txt`.


## Release: `head.bin`, `p1.img.gz`, manifest

`release.sh` turns the ISO into the files the Windows program downloads (`src/UsbFetch.cs`, layout in
`probes/usb-layout/FINDINGS.md`, `docs/BOOT_USB.md` sections 3, 5 and 7). It runs in the same container as
`build.sh`, after it:

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --name dd-s0-tu11-rel \
        -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/release.sh [iso] [tag]

`iso` defaults to `/out/live-image-amd64.hybrid.iso`, `tag` to `base-1`. Output in `<outdir>/release`:

| File | What |
|---|---|
| `head.bin` | exactly 1 048 576 bytes: GRUB `boot.img` (bytes 0..439) and `core.img` (LBA 1..57) with the prefix `(,msdos1)/boot/grub`; `tools/make-head.py` |
| `p1.img.gz` | `gzip -9 -n`, one member, of `p1.img`: exactly 2 GiB FAT32, label `DDBOOT`, BPB hidden sectors 2048 |
| `usb-manifest.json` | format 1, see below |
| `usb-manifest.json.sha256` | SHA-256 of `usb-manifest.json`: the value the program pins |
| `release.txt` | log of the run |

Contents of p1: `/EFI/BOOT/BOOTX64.EFI` (shim), `/EFI/BOOT/grubx64.efi` (signed GRUB), `/boot/grub/grub.cfg` (also in
`/boot/grub/x86_64-efi/`), `/boot/grub/i386-pc/*.mod`, `/live/vmlinuz`, `/live/initrd.img`,
`/live/filesystem.squashfs`, `/live/dd-build-id`. Menu (5 s, default first): "Disk Duplicator", "safe graphics
(nomodeset)", "load to RAM (toram)". The script fails on a missing file, wrong sizes, ISO files that do not match the
ISO's `sha256sum.txt`, a broken FAT, p1 contents above 1 900 000 000 bytes, a gzip that is not a single member, or
`p1.img.gz` above 1 600 000 000 bytes (`UsbFetch.MaxP1Size`). `p1.img` is deleted at the end (`KEEP_RAW=1` keeps it).

Manifest (the same rules as `UsbFetch.ParseManifest`; `minApp` is `MIN_APP`, default 2.6.0):

```json
{"format":1,"base":"base-1","minApp":"2.6.0",
 "files":[{"role":"head","name":"head.bin","size":1048576,"sha256":"<hex>"},
          {"role":"p1","name":"p1.img.gz","size":<n>,"sha256":"<hex>","rawSize":2147483648,"rawSha256":"<hex>"}]}
```

(one line in the file). `head.bin` is always rewritten together with p1: core.img and the i386-pc modules on p1 come
from the same GRUB build.

### Pinning the hash in the program

The program trusts only the SHA-256 of the manifest. After a release is built and tested:

1. publish `head.bin`, `p1.img.gz` and `usb-manifest.json` as the files of the release `<tag>` (owner's decision);
2. put the tag and the content of `usb-manifest.json.sha256` into `UsbFetch.DefaultPin` (`Tag`, `ManifestSha256`) in
   `src/UsbFetch.cs` and release a new version of the program. Do not edit the manifest after hashing: one changed byte
   (including the final line feed) changes the hash.

## Stick test

`test-stick.sh` assembles a stick from the release files exactly as the Windows program does
(`tools/assemble-stick.py`, the reference model of the writer) and boots it:

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --device /dev/kvm --name dd-s0-tu11-stick \
        -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/test-stick.sh

1. checks the files against the manifest and the unpacked `p1.img.gz` against `rawSha256`;
2. `create`: 8 GiB stick, p2 exFAT `DDDATA` with `DiskDuplicator/stick.json` `{"format":1,"lang":"ru"}`;
3. boots it as `qemu-xhci` + `usb-storage` in `uefi-sb`, `uefi` and `bios` (2 vCPU, 3072 MB). Each boot needs the
   `DD-BOOT-OK` line with `SB=1` (uefi-sb), `LANG=ru_RU.UTF-8` and `STICK=yes/yes`;
4. one more `uefi-sb` boot with 2048 MB;
5. writes files to p2, runs `update` with the same release, checks that the p2 files are byte-identical, boots the
   updated stick in `bios` and checks the files again.

Exit code 1 on any failure. Without `/dev/kvm` it stops with an error: the boot test is never skipped silently.
Output in `<outdir>/stick-test`: `summary.txt`, `stick-<name>.serial.log`, `stick-<name>.png`. `SHOT=drivers` also
opens the Drivers window (click on its icon and Return through QEMU) and saves `stick-bios-drivers.png`;
`KEEP=1` keeps the stick image in the container's `/tmp/ddstick`.

## GitHub Actions

`.github/workflows/boot-image.yml`, manual (`workflow_dispatch`, input `tag`). One job on `ubuntu-latest`: enable KVM
(udev rule; the job fails if `/dev/kvm` is not writable), build the ISO in `debian:trixie` (`build.sh`), run
`release.sh`, run `test-stick.sh`, upload `head.bin`, `p1.img.gz`, `usb-manifest.json`,
`usb-manifest.json.sha256` as the artifact `usb-release-<tag>` and logs/screenshots as `boot-test-<tag>`. It writes the
manifest hash to the job summary. It does **not** create or publish a release. The `docker run` lines are the same as
above, without the CPU and memory limits (the hosted runner has its own).

## Measured (T-U10, first full build)

- ISO 1 157 627 904 bytes (budget 1 400 000 000), squashfs 1 061 482 496 bytes, 943 packages,
  kernel 7.3.4+deb13 from backports. Build: 10 minutes with a warm package cache.
- Desktop (marker) after 25-31 s in QEMU: UEFI + Secure Boot 27 s, UEFI 31 s, BIOS 27 s.
- DDDATA scenario: session `LANG=ru_RU.UTF-8`, `/lib/firmware/dd-test/dummy.bin` present,
  `DiskDuplicator/logs/drivers-<date>.log` written to the disk.

## Measured (T-U11)

- Second full build (desktop order, launcher trust, Drivers filter): ISO 1 159 495 680 bytes, squashfs
  1 063 936 000 bytes, 945 packages. Release `base-1`: `p1.img.gz` 1 148 672 534 bytes (limit 1 600 000 000).
- Stick test (8 GiB stick made by `assemble-stick.py`): uefi-sb, uefi, bios, uefi-sb with 2048 MB and the update
  followed by a bios boot all PASS; marker after 25-27 s of guest uptime (QEMU/KVM, 2 vCPU).
- DDDATA wait (`dd-stick-setup`): with DDDATA the volume is found at once (0 wait steps); without DDDATA (the ISO
  attached as a stick, its second partition is identified by udev) there is no wait either, marker after 23-25 s,
  where it was 27-31 s with the fixed 4 x 1 s plus settle loop of T-U10. The wait (at most about 9 s) remains only for
  a second partition that udev cannot identify (for example an unformatted p2).
- Single runs vary by a few seconds, and an occasional run on a busy host took longer (one boot 47 s, one 105 s);
  the pass criterion is the marker within `TIMEOUT` (300 s), not the time.
