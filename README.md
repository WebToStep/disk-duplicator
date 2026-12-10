# Disk Duplicator

Disk cloning and backup for Windows 10/11, including the system disk — in a single 160 KB executable with nothing to install.

[Русская версия](README.ru.md)

## ⬇ [Download DiskDuplicator.exe](https://github.com/WebToStep/disk-duplicator/releases/latest/download/DiskDuplicator.exe)

One file, about 160 KB, Windows 10/11 x64. No installation — download and run. The program is free; if it helped, there is a "coffee for the author" link in the bottom-right corner of the window. [All versions](https://github.com/WebToStep/disk-duplicator/releases) · [How to start](#download)

![Main window](docs/backup-en.png)

## Features

| Mode | What it does |
|---|---|
| **Disk → File** | Saves a whole disk into one `.ddup` image: compressed, optionally encrypted, integrity-checked |
| **File → Disk** | Restores a disk from a `.ddup` image |
| **Disk → Disk** | Clones a disk directly, sector by sector, with every partition |
| **Verify image** | Reads an image end to end and checks every block |
| **Disk health** | Shows health, temperature, running time, SSD wear and all S.M.A.R.T. attributes of every drive |

- **The system disk is copied while Windows is running.** NTFS volumes are read from a Volume Shadow Copy (VSS) snapshot, so the copy is consistent.
- **Fits a larger disk**: when the target is bigger than the source, the main partition is extended to use all of it. One switch turns this off.
- **Verify after writing** (optional): after a restore or clone, everything written is read back from the target disk and compared.
- **Every disk card shows a health percentage**: green from 80%, orange from 40 to 79%, red below 40%. You see it before you pick a disk, and a click opens the Disk health page.
- **Progress on the taskbar icon**, and the computer does not go to sleep while a job runs.
- **Opening an image**: drop a `.ddup` file on the program window or on `DiskDuplicator.exe`.
- **Whole disk, every partition**: partition table (GPT or MBR), EFI system partition, Windows, recovery partition, and anything else, including non-Windows partitions.
- **Free space is skipped** on NTFS volumes, so image size and copy time follow the used space, not the disk size.
- **Encryption**: AES-256-GCM with a key derived from your password (PBKDF2-HMAC-SHA256).
- **Tamper and damage detection**: a changed, reordered or missing block, a truncated file and a wrong password are all detected.
- **Unreadable sectors do not abort the job**: they are replaced with zeros and reported.
- **Portable**: one `.exe`, no installer, no runtime to download. It uses .NET Framework 4.8, which ships with Windows 10 and 11.
- **Updates itself**: tells you when a new version is out and installs it in one click.
- English and Russian interface, chosen from the system language; a button switches it.

![Copy in progress](docs/run-en.png)

## Disk health

![Disk health](docs/health-en.png)

The **Disk health** page reads each drive directly, without any other tool:

- **SATA and ATA drives**: the S.M.A.R.T. attribute table with current, worst, threshold and raw values.
- **NVMe drives**: the health log — spare space, percentage used, data read and written, unsafe shutdowns, media errors.
- **USB drives**: many USB adapters hide S.M.A.R.T.; the page then falls back to what Windows itself reports, or shows "no data".

Every drive gets one verdict:

| Verdict | Meaning |
|---|---|
| **GOOD** | Nothing worrying found |
| **CAUTION** | Reallocated, unstable or uncorrectable sectors; SSD life at 10% or less; NVMe media errors or overheating |
| **BAD** | An attribute has reached its failure threshold, NVMe spare space is below its threshold, or the drive raises a critical warning |

For SSDs the card also shows the life left and the total amount written. A verdict of CAUTION or BAD is a reason to back the drive up now.

The percentage shown next to the verdict, and on every disk card, is the program's own estimate from S.M.A.R.T. counters: the remaining life of an SSD; reallocated, pending and uncorrectable sectors; NVMe media errors and spare space. It is not a value reported by the drive and not a prediction of when a drive will fail. A drive that reports no health data shows no percentage.

The verdict follows common rules of thumb. Raw values of vendor-specific attributes are shown as plain numbers and may need the manufacturer's documentation to interpret.

## Download

**Direct link to the program: [DiskDuplicator.exe](https://github.com/WebToStep/disk-duplicator/releases/latest/download/DiskDuplicator.exe)** — always the latest version.

1. Click the link above. The browser saves `DiskDuplicator.exe` to your Downloads folder.
2. Double-click the file. There is nothing to install or unpack.
3. Windows asks for administrator rights — answer **Yes**. They are required for direct disk access.

If Windows shows "Windows protected your PC" (SmartScreen), click **More info**, then **Run anyway**. The warning appears because the file is not code-signed. If the browser says the file "is not commonly downloaded", choose **Keep**.

To check the download, compare its SHA-256 with the one on the [release page](https://github.com/WebToStep/disk-duplicator/releases/latest):

```powershell
Get-FileHash DiskDuplicator.exe
```

Other ways to get it:

- **Older versions**: the [Releases](https://github.com/WebToStep/disk-duplicator/releases) page — open a release and click `DiskDuplicator.exe` under **Assets**.
- **Source code**: [download as ZIP](https://github.com/WebToStep/disk-duplicator/archive/refs/heads/main.zip), or `git clone https://github.com/WebToStep/disk-duplicator.git`. The green **Code** button on GitHub gives the source only, not the program; to turn it into the `.exe`, see [Building](#building).

## Updates

![Update notice](docs/update-en.png)

At start the program asks GitHub, in the background, for the number of the latest release. If it is newer, a notice appears at the bottom left: **Version X is available** with an **Update** button. Nothing is installed until you press it.

Pressing **Update**:

1. downloads the new `DiskDuplicator.exe` from this project's release page;
2. checks its size and its SHA-256 against the values published with the release — a file that does not match is deleted and nothing changes;
3. puts the new file in place of the running one and restarts the program.

The previous version stays next to the program as `DiskDuplicator.exe.old` until the next start, then it is removed. The update is unavailable while a copy job is running.

Good to know:

- The only thing sent is an ordinary HTTPS request to `api.github.com`; no data about your computer or disks is included. Without internet access the check fails silently.
- The folder with the program must be writable. On a read-only medium the update fails with a message and the program keeps working.
- To switch the check off:

  ```powershell
  reg add HKCU\Software\DiskDuplicator /v CheckUpdates /t REG_DWORD /d 0 /f
  ```

- From the command line: `DiskDuplicator.exe update check` reports whether a newer version exists, `DiskDuplicator.exe update` installs it.

The release files are not code-signed. The update trusts GitHub's HTTPS connection and the checksum GitHub publishes for the release file; it does not protect against a compromise of the project's GitHub account.

## How to use

### Back up a disk to a file

1. Open **Disk → File**.
2. Pick the source disk. The disk Windows runs from is marked **SYSTEM**.
3. Choose where to save the image. Save it to a *different* disk than the one being copied.
4. Optional: enter a password twice to encrypt the image. Leave it empty for no encryption.
5. Press **Create image**.

Options:

- **Compress the image** — smaller file, slightly more CPU work.
- **Use a snapshot (VSS)** — required for a consistent copy of volumes that are in use, such as `C:`.
- **Skip free space on NTFS volumes** — needs the snapshot option.

The result of **Verify image** is shown as a clear screen, "The image is intact" or "The image is damaged". The details are opened only when there is a problem.

### Opening an image

Drop a `.ddup` file on the program window or on `DiskDuplicator.exe`, or choose **Open with** in Explorer. The program opens in **File → Disk** with the file already chosen.

### Restore a disk from a file

1. Open **File → Disk** and choose the `.ddup` file.
2. Enter the password if the image is encrypted.
3. Pick the target disk.
4. Press **Restore**, tick the confirmation box and confirm.

Everything on the target disk is replaced.

### Clone a disk to another disk

1. Open **Disk → Disk**.
2. Pick the source and the target disk.
3. Press **Clone**, tick the confirmation box and confirm.

### A target larger than the source

Both **File → Disk** and **Disk → Disk** have the option **Use all the space of the target disk**. It is on by default.

- **On.** The main partition is extended to fill the new disk. Example: a 32 GB disk written to a 120 GB one gives a 120 GB drive, ready to use.
- **Off.** The partitions keep their original sizes. In the same example 32 GB are used and 88 GB stay unallocated; you can extend or partition them later in Windows Disk Management.

How it works:

- On a GPT disk the last data partition grows — on a Windows disk that is `C:`. Partitions that follow it, usually the small recovery partition, are moved to the end of the disk.
- On an MBR disk the last partition grows, if it is NTFS.
- The file system is extended together with the partition. This works for NTFS.

When it does not apply, the disk is still written correctly and the extra space stays unallocated; the log says so:

- the disk has no partition of a suitable type (for example Linux partitions, or an MBR disk with an extended partition);
- the partition was enlarged but its file system could not be extended (not NTFS, or a locked BitLocker volume). Extend the volume in Disk Management.

With a target of the same size nothing is changed. A target only slightly larger than the source is handled correctly since 2.3.0; in 2.2.0 the moved recovery partition could be damaged in that case.

### Restoring the system disk

Windows cannot be overwritten from inside itself, and the program refuses to try. To restore the disk Windows boots from, use one of these:

- Boot from a WinPE rescue drive that includes .NET Framework 4.x (for example Win10XPE or Hiren's BootCD PE), and run `DiskDuplicator.exe` from there.
- Connect the disk to another computer and restore it there.

### Options

The options are folded away under **Options**; click the heading to open them. The small **i** next to an option explains it when you point at it. The password field has an eye button that shows what you typed.

### Verify after writing

**File → Disk** and **Disk → Disk** have the option **Verify after writing**. It is off by default.

- After the data is written, everything that was written is read back from the target disk and compared with what was written (checksums taken during the write; the source is not read again). This happens before the partition table is made active; afterwards the partition table itself is read back and checked too.
- It roughly doubles the time of the job.
- Free space that was skipped is not read, because nothing was written there.
- It confirms what the drive returns after the write. On a physical drive that answer may partly come from the drive's own cache, so this is a strong check, not an absolute one.
- If you stop the job during the read-back, the target disk is left without a partition table and cannot be used. Run the job again.

### When the job is finished

Two of the options apply to backup, restore and clone alike:

- **Play a sound when finished** (on by default). A short quiet signal marks the start. A longer and louder one, about five seconds, marks a successful finish; if the program window is not in front, it repeats once a minute until you return to the window. Turning the option off silences both.
- **Shut down the computer when finished** (off by default). After a successful run a 60-second countdown starts, with a **Cancel shutdown** button. After an error or a stop the computer stays on, so the message remains on screen. The shutdown is not forced: a program with unsaved work can hold it.

Both settings can also be changed while the job is running, with the switches under the animation.

### Diagnostic log

Every job writes a diagnostic log: a text file in the `DiskDuplicator-logs` folder next to the program, or in `%LOCALAPPDATA%\DiskDuplicator\logs` if that folder cannot be written. The newest 20 logs are kept. The log stays on your computer; the program sends nothing anywhere.

It records the program and Windows versions, the job and its options (for the password only whether one was set), the disks involved (number, model, bus, size), progress every 30 seconds, slow reads and writes, every read or write error with its Windows error code and position, and how the job ended. It does not contain the computer name, and your user folder is written as `%USERPROFILE%`. It is safe to attach to a bug report. When a job fails, the **Open log folder** button shows the file; on the command line its path is printed last.

## Damaged disks

When a disk being backed up or cloned has unreadable places, the program switches to a rescue copy by itself. There is nothing to turn on.

- **Easy data first.** At the first read error the damaged spot is left for later and the copy jumps ahead (1 MB, doubling up to 64 MB while errors continue). Everything that reads well is copied first, because a failing disk can get worse with every minute.
- **Then the damaged areas.** The status line says *Returning to skipped areas…*: the edges of each skipped area are read in 64 KB pieces. Last comes *Reading damaged areas sector by sector…*, which saves what can still be saved from the pieces that failed.
- **Time limit.** The second and third rounds stop once 30 minutes were spent on reads that failed. What is left counts as unreadable "because of the time limit". On the command line: `--rescue-budget <minutes>`; `0` skips the second look entirely.
- **Unreadable areas become zeros** in the copy, and they are counted. Under the progress bar a quiet line shows *Unreadable so far…*. The job ends with **Completed with unreadable areas** in yellow, the total, the number of areas, the largest one, and in the details up to 20 areas with offset, size and volume letter. On the command line the exit code is `3`.
- **Progress is kept (clone only).** A map of the copied and damaged areas is saved every 30 seconds (`rescue-<id>.map`) in the `DiskDuplicator-logs` folder next to the program, or in `%LOCALAPPDATA%\DiskDuplicator\logs`, never on the source disk itself; if both are on the source disk, progress is not saved and the program says so. Before each save the target is told to write its cache to the disk, so the map only lists data the target has confirmed. If the source or the target drops off, or the job is stopped, start the same clone again: the program asks *Continue* or *Start over* (on the command line `--resume`). What was copied before is neither read nor written again. The copy starts over, and says why, if the target was changed since (a stopped copy marks the first sector of the target and records samples of what it wrote), if the start of the source is different, or if the options differ. After a write or verification error the copy cannot be continued. After a run with losses the map is kept, so you can see where they are.
- **A target that cannot confirm.** Some USB adapters and card readers reject the request to write their cache to the disk. The copy then goes on normally, but the program says once that progress cannot be saved for this run: if it stops, it starts over next time.
- **A source that changed between runs.** With each save the program records a change marker of every NTFS volume of the source (the USN journal position, or, without a journal, NTFS figures that change on every write). Before continuing it compares them. If Windows mounted the source in between or files were changed, continuing would mix old and new data, so the program asks again, with *Start over* as the default; on the command line `--resume` then starts over and says why. *Continue anyway* (`--resume-changed`) is possible, but the job then ends with a warning and exit code `3`: check the copy's file system (`chkdsk`). So after a stop, reconnect the source and do not open or write to its volumes before continuing.
- **Images.** The `.ddup` format does not change. After the first read error the rest of the disk is collected in a side file next to the image (`<image>.rescue.tmp`, deleted at the end) and written into the image when the damaged areas are done. If the image's disk has no room for it, each damaged 1 MB block is rescued on the spot instead, in order; there, failed first reads count against the time limit too, and once it is used up the program skips ahead after each error as in the first round. What is skipped there is never read (an image is written in order) and counts as unreadable. An image backup cannot be continued after a stop.
- **Snapshots.** After the first read error, or when the health page shows a disk in a bad state, the disk is read directly without a VSS snapshot (a snapshot makes Windows write to the failing disk). Each NTFS volume is then locked, if Windows allows it, so it cannot change during the copy, and free-space skipping stays on for it; a locked volume is not accessible to Windows and programs until the job ends. Data copied before the snapshot was dropped comes from the snapshot, the rest from the volume as it is then: the program names these volumes, and the job ends with a warning (exit code `3`) because files written in between may be inconsistent. A volume that is in use (the system volume, or one with open files) cannot be locked: it is copied whole, and the program warns that files changed during the copy may be inconsistent; copy such a disk from another computer or a boot medium if you can. If the partition table itself cannot be read, the disk is copied sector by sector as it is, and the target's extra space is not used.

Honest limits:

- The program cannot repair a disk. Unreadable data is lost; it is zeros in the copy.
- A disk that drops off the bus is not retried. Reconnect it, then continue the clone. If the disk dropped off while the partition table was being written at the very end, the copy cannot be continued and must be started again.
- A read that hangs inside Windows cannot be interrupted: **Stop** takes effect when the read returns.
- If a disk is very bad, copy the most important disk first, and clone rather than image: only a clone can be continued.

## Safety checks

Before anything is written to a target disk, the program checks that:

- the target is not the disk Windows is running from (such disks are not even listed as targets);
- the source and the target are different disks;
- the target is at least as large as the source disk;
- the image file is not stored on the target disk;
- the password is correct and the image header is valid.

Writing to a disk then requires an explicit confirmation: a dialog naming the disk, with a checkbox that must be ticked. On the command line the same is done with `--yes`.

## Limitations

- **Whole disks only.** Individual partitions cannot be selected.
- **The target must not be smaller than the source disk**, even if the source is mostly empty. A larger target works, see [A target larger than the source](#a-target-larger-than-the-source). On an MBR disk no more than 2 TB can be used.
- **A clone keeps the source's disk identifier.** While both disks are attached to one computer, Windows keeps one of them offline.
- **Snapshots and free-space skipping are NTFS only.** Other partitions (EFI, FAT32, exFAT, Linux) are copied as they are, in full.
- **Dynamic disks, Storage Spaces and BitLocker**: copied as raw sectors. A BitLocker volume is read through the snapshot in unlocked form, so the image holds decrypted data — protect it with a password. This case has not been tested.
- A lost image password cannot be recovered.

## Testing status

Automated tests cover the image format and the copy engine, including simulated read errors, a source that drops off and continuing a stopped clone (94 checks), and a real-disk run on two virtual disks: clone, image, restore, file-by-file comparison and `chkdsk` (18 checks; with `-Rescue` and the test build also a rescue clone with a simulated bad area and a clone stopped and continued, onto an equal and a larger disk). Writing to a larger disk was tested on virtual disks, 1 GB to 3 GB, with GPT (data partition followed by a recovery partition) and MBR layouts, with the option on and off (75 checks). Verify after writing was exercised in these tests, and the engine test confirms that a deliberately damaged target is detected. A live 477 GB NVMe system disk was imaged and verified.

The self-update was run end to end against a real release: download, verification, replacement, restart of the new file.

The disk health page was checked on one SATA hard disk and one NVMe SSD.

Not yet covered: restoring onto physical hardware and booting from the result, disks with 4K native sectors, MBR system disks. Dropping a file into the elevated window, the taskbar progress and the sleep prevention were not machine-tested. Test a restore before you rely on a backup.

## Command line

```
DiskDuplicator.exe list
DiskDuplicator.exe health
DiskDuplicator.exe update [check]
DiskDuplicator.exe backup  disk:1 D:\backup.ddup --password "secret" [--no-compress] [--no-vss] [--no-smart]
DiskDuplicator.exe restore D:\backup.ddup disk:2 --password "secret" --yes [--no-grow] [--verify-write]
DiskDuplicator.exe clone   disk:1 disk:2 --yes [--no-grow] [--verify-write] [--resume [--resume-changed]] [--rescue-budget 30]
DiskDuplicator.exe verify  D:\backup.ddup --password "secret"
```

| Option | Meaning |
|---|---|
| `--password P` | Password for an encrypted image |
| `--no-compress` | Store blocks uncompressed |
| `--no-vss` | Read volumes directly, without a snapshot |
| `--no-smart` | Copy free space too |
| `--no-grow` | Keep the original partition sizes on a larger target |
| `--verify-write` | After writing, read the target back and compare (restore and clone) |
| `--resume` | Continue an unfinished clone of the same disks (otherwise it starts over) |
| `--resume-changed` | Continue it even if the source was written to since; the job then ends with a warning (exit code `3`) |
| `--rescue-budget N` | Minutes spent on failed reads of damaged areas, default 30; `0` = no second look (backup and clone) |
| `--shutdown` | Shut the computer down one minute after a successful run |
| `--yes` | Required to overwrite a disk |
| `--log file` | Write the log to a file |
| `--lang en\|ru` | Language of messages |

Run it from an elevated prompt. The exit code is `0` on success, `1` on failure, `2` for wrong arguments (the usage text is printed and nothing is done), `3` when the job finished but unreadable areas of the source are zeros in the copy, or the copy may be inconsistent (continued with `--resume-changed`, or read partly from snapshots and partly live). A file path may be used in place of `disk:N` to read or write a raw disk image.

## The `.ddup` format

A 128-byte header followed by records, one per 1 MiB block of the disk.

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Magic `DDUPIMG` `0x1A` |
| 8 | 2 | Version (1) |
| 10 | 2 | Header size (128) |
| 12 | 4 | Flags: 1 = encrypted, 2 = compressed |
| 16 | 4 | Block size |
| 20 | 4 | Sector size of the source disk |
| 24 | 8 | Size of the source disk |
| 32 | 16 | Random image id |
| 48 | 32 | PBKDF2 salt |
| 80 | 4 | PBKDF2 iterations |

Each record is `type (1) · index (8) · length (4) · payload · tag (16)`:

| Type | Payload |
|---|---|
| `0x10` META | Text description of the source disk and its volumes |
| `0x01` RAW | One block, stored as is |
| `0x02` DEFLATE | One block, deflate-compressed |
| `0x03` ZERO | A run of all-zero blocks (count) |
| `0x04` FREE | A run of blocks holding no file system data (count) |
| `0x7F` END | Total block count and a SHA-256 over every record header and tag |

In an encrypted image each payload is sealed with AES-256-GCM. The key comes from the password through PBKDF2-HMAC-SHA256 with 200,000 iterations and a random salt. The nonce is the record type and index; the associated data is the SHA-256 of the header plus the record type, index and length. Every record is therefore bound to its image, position and type.

An unencrypted image uses the first 16 bytes of SHA-256 over the same data as the tag, so damage is still detected.

The authoritative description is at the top of [src/ImageFormat.cs](src/ImageFormat.cs).

## Building

Only Windows is needed. The script uses the C# compiler that ships with .NET Framework, so there is no SDK to install.

```powershell
.\build.ps1
```

The result is `dist\DiskDuplicator.exe`. If PowerShell blocks the script, run `powershell -ExecutionPolicy Bypass -File build.ps1`.

The compiler supports C# 5 only, so the code avoids newer language features.

### Tests

```powershell
.\build.ps1 -Test
```

This also builds `build\DiskDuplicator.test.exe`, a variant that starts without elevation for tests on plain files.

- **Engine tests**, no administrator rights:
  `build\test-engine.ps1 -Dir <empty folder>`
- **Update test**, needs internet. It copies a build that calls itself 1.9.0 into the folder and lets it update to the latest release:
  `build\test-update.ps1 -Dir <empty folder>`
- **Real-disk test**, from an elevated prompt. It creates two 1 GB VHD files in the folder and touches only those:
  `build\test-disks.ps1 -Dir <empty folder> -Exe dist\DiskDuplicator.exe`
  With `-Rescue -Exe build\DiskDuplicator.test.exe` it also runs the rescue section (simulated bad area, stop and continue, onto a 2 GB VHD too).
- **Larger-target test**, from an elevated prompt. It creates 1 GB and 3 GB VHD files in the folder and touches only those:
  `build\test-grow.ps1 -Dir <empty folder> -Exe dist\DiskDuplicator.exe`

## Project layout

| File | Purpose |
|---|---|
| `src/Native.cs` | Windows API calls, raw device access |
| `src/Disks.cs` | Disk and volume listing, VSS snapshots, cluster bitmap, writing to a disk |
| `src/Crypto.cs` | AES-256-GCM through Windows CNG, key derivation |
| `src/ImageFormat.cs` | Reading and writing `.ddup` |
| `src/Engine.cs` | Backup, restore, clone, verify |
| `src/Health.cs` | S.M.A.R.T. and NVMe health reading |
| `src/Updater.cs` | Update check and self-replacement |
| `src/Sounds.cs` | Start and finish signals, synthesized at run time |
| `src/Ui.cs`, `src/MainWindow.xaml` | Interface |
| `src/Strings.cs` | English and Russian texts |
| `src/Program.cs` | Entry point and command line |

## Disclaimer

This program writes directly to disks. Choosing the wrong target destroys its contents. It is provided as is, without warranty of any kind; see [LICENSE](LICENSE). Keep more than one backup of anything important.

## License

[MIT](LICENSE)
