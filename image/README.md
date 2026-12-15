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
  Disk Duplicator, Files, Browser, Drivers, Shut down.

## Language and `stick.json`

Locales `en_US.UTF-8` and `ru_RU.UTF-8` are generated at build time. At every boot the
service `dd-stick-setup.service` (before the display manager) finds the exFAT volume
labelled `DDDATA`, mounts it on `/media/DDDATA` and reads `DiskDuplicator/stick.json`:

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
  that have no driver, kernel firmware load errors, a short guide and the result of this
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

## Measured (T-U10, first full build)

- ISO 1 157 627 904 bytes (budget 1 400 000 000), squashfs 1 061 482 496 bytes, 943 packages,
  kernel 7.3.4+deb13 from backports. Build: 10 minutes with a warm package cache.
- Desktop (marker) after 25-31 s in QEMU: UEFI + Secure Boot 27 s, UEFI 31 s, BIOS 27 s.
- DDDATA scenario: session `LANG=ru_RU.UTF-8`, `/lib/firmware/dd-test/dummy.bin` present,
  `DiskDuplicator/logs/drivers-<date>.log` written to the disk.
