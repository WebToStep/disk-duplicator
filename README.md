# Disk Duplicator

Disk cloning and backup for Windows 10/11, including the system disk — in a single executable of about 0.8 MB with nothing to install.

[Русская версия](README.ru.md)

## ⬇ [Download DiskDuplicator.exe](https://github.com/WebToStep/disk-duplicator/releases/latest/download/DiskDuplicator.exe)

One file, about 0.8 MB, Windows 10/11 x64. No installation — download and run. The program is free; if it helped, there is a "coffee for the author" link in the bottom-right corner of the window. [All versions](https://github.com/WebToStep/disk-duplicator/releases) · [How to start](#download)

![Main window](docs/backup-en.png)

## Features

| Mode | What it does |
|---|---|
| **Disk → File** | Saves a whole disk into one `.ddup` image: compressed, optionally encrypted, integrity-checked |
| **File → Disk** | Restores a disk from a `.ddup` image |
| **Disk → Disk** | Clones a disk directly, sector by sector, with every partition |
| **Verify image** | Reads an image end to end and checks every block |
| **Disk health** | Shows health, temperature, running time, SSD wear and all S.M.A.R.T. attributes of every drive |
| **Partitions** | Preview only: shows the partition tables as a map and plans changes on a virtual copy. Nothing is written to a disk |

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
- **A disk with read errors is copied in rescue mode**: everything readable first, damaged areas later, what cannot be read is zeros in the copy and is listed, and the job ends with its own result, "finished with data loss". An interrupted clone of such a disk can be continued. See [A disk with read errors](#a-disk-with-read-errors-rescue-mode).
- **Portable**: one `.exe`, no installer, no runtime to download. It uses .NET Framework 4.8, which ships with Windows 10 and 11.
- **Updates itself**: tells you when a new version is out and installs it in one click.
- English and Russian interface, chosen from the system language; a button switches it.

![Copy in progress](docs/run-en.png)

## New in 2.5.0 (for users of 2.4.0 and earlier)

- **Rescue mode** for a clone or a backup of a disk with bad sectors, and **resume** of an interrupted clone: [A disk with read errors](#a-disk-with-read-errors-rescue-mode).
- **A backup or a clone of a disk with bad sectors now ends with exit code 3, not 0**, and the window says "finished with data loss". In 2.4.0 and earlier the job finished as a success, with a warning about the zeros at the end of the output. Scripts that test for exit code 0 need to handle 3 (see [Exit codes](#exit-codes)).
- **An unknown read error stops the job.** In 2.4.0 and earlier a read error that was not clearly a bad sector could become zeros in the copy without a stop; now the job stops with the error. Only damaged areas of a disk that still answers become zeros, and they are always reported.
- **A disk that stops answering is reported as gone**, instead of the rest of it being copied as zeros.
- **The first sector of the target is cleared at the start of every new clone or restore to a physical disk** (together with its partition table), so an interrupted copy can never be mistaken for a finished disk, and an unfinished rescue copy cannot be resumed onto other data.
- On a failing source disk a snapshot is replaced by a lock of the volume where possible: [Snapshots and a failing source disk](#snapshots-and-a-failing-source-disk).
- A [diagnostic log](#diagnostic-log) is written for every job, locally.
- [Anonymous statistics](#anonymous-statistics) (on by default) and [error reports](#error-reports).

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

## Partitions

![Partitions](docs/partitions-en.png)

The **Partitions** page is a preview. It works in read-only mode and changes nothing on your disks (the banner at the top of the page says so).

- Every disk is shown with its partition style (GPT, MBR or RAW), sector sizes, health and any problems found in the partition table, and as a map: a bar whose segments are proportional to the partitions and the unallocated space. System and protected partitions carry a lock.
- Click a segment to see its details and what could be done with it. An operation that is not possible is shown disabled, with the reason.
- Operations (create, delete, format, shrink, extend, label, letter, hide, active) are added to a queue that works on a virtual copy of the disk; the map below shows the result. You can undo and redo, **Check** the plan against the disk as it is now, and **Simulate** it step by step.
- **Apply** is switched off in this version: writing to disks is planned for a later version, after tests on virtual disks.

## Boot USB

> **New in 2.6.0.** Creating and updating the stick has been tested on virtual disks, and booting in virtual machines. Booting from it on real computers has not been tested yet.

![Boot USB: choosing a drive](docs/usb-choose-en.png)

The **Boot USB** page makes a USB drive that starts any x64 computer into a light Debian desktop. It boots on UEFI (also with Secure Boot on) and on older BIOS computers. The desktop has a file manager, document, photo, PDF and video viewers, a browser and office files, so you can open your files and copy them to another disk even when Windows will not start. A copy of Disk Duplicator is kept on the drive; running it inside the started system is planned for a later version.

- **One button.** Choose the drive and press **Create**. The program downloads the system image (about 1.15 GB), checks it, writes it to the drive, adds itself, reads back what was written, removes its temporary files and says **Done**. There is nothing else to set. If you already have the image files, press **I already have the downloaded image…** and choose their folder instead of downloading.
- **A lost connection does not lose the download.** While the network is away the program says that it is waiting and tries again for about five minutes; **Stop** works at once. If the download fails, is stopped or the program is closed, what has arrived stays in the temporary folder, and the next attempt (also after a restart of the program) continues from there. The result is accepted only after its size and SHA-256 match. The kept data is removed after a successful run, or after 7 days, when the program starts.
- **The drive is erased.** Before anything is written, the program lists the volumes that will be erased and asks you to confirm. The content cannot be recovered.
- **Two partitions.** The first holds the system. The second, **DDDATA**, is an exFAT partition: Windows shows it as a normal drive, and so does the started system. Copy rescued files and disk images there. Updates leave it untouched.

![Boot USB: creating the drive](docs/usb-run-en.png)

- **Updating.** A drive made earlier by the program offers **Update** instead of **Create**. **Update the program** copies the current version of Disk Duplicator to the drive in a few seconds; nothing is downloaded. **Update the system** downloads the newest system and writes it again; this takes several minutes. Your files stay.
- **An interrupted drive.** If creating or updating was stopped, the drive may not start a computer until the work is finished. Plug it in and press **Finish**.
- If a computer refuses to start from the drive, open its UEFI settings and either enable **Microsoft 3rd-party UEFI CA** (a Secure Boot key) or turn Secure Boot off.

![Boot USB: ready](docs/usb-done-en.png)

### Drivers

If the system lacks a driver for your hardware, add it to the drive:

- put firmware files in `DiskDuplicator\drivers\firmware\` (sub-folders are kept) and Debian `.deb` packages in `DiskDuplicator\drivers\`, both on the **DDDATA** partition;
- on the started system, the **Drivers** desktop icon opens a window listing devices that have no driver, with a short guide on where each file goes;
- Windows drivers (`.inf`) do not work in this system;
- unsigned kernel modules (`.ko`) load only with Secure Boot turned off. Firmware files and signed packages work with Secure Boot on.

### Requirements

- A USB drive of at least 8 GB (the program checks for 7 GB of actual capacity).
- A computer with 2 GB of RAM to start the system on.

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

## Error reports

![Error report question](docs/report-en.png)

If an operation fails or the program crashes, it can send a short error report to the developers, so the cause can be found.

- After a failed operation or a crash the program asks **Send an error report to the developers?**. Nothing is sent without your yes, unless you ticked **Always send, don't ask**.
- **What will be sent?** shows the exact text of the report before you decide. That text is what gets sent, nothing more.
- The report contains:
  - the versions of the program, Windows and .NET Framework, the processor, the number of cores, the memory and how long Windows has been running;
  - the operation and its options, never the password;
  - for each disk: model, firmware, bus, size, sector size, partition table type, the partitions (file system, size, used space) and a health summary (health percentage, temperature, NVMe media errors, reallocated sectors);
  - the error: its message, type, code and call stack, and the last 40 lines of the log.
- The report never contains disk serial numbers, file paths or file names, volume labels, the user, domain and computer names (also the name of the computer an image was made on), e-mail or IP addresses. Such text is replaced before the report is written. Where a file name cannot be told from the words after it, the rest of that line is replaced too.
- A random install number identifies the installation. It is created only when the first report is sent or queued, and is stored in the registry under `HKCU\Software\DiskDuplicator` as `ReportId`. **Reset install number** under **Options** deletes it; the next report gets a new one.
- The same error is sent at most once per run of the program; repeats are only saved on your computer.
- The server does not store IP addresses. Reports are kept for 90 days.

A copy of every report stays on your computer in `%LOCALAPPDATA%\DiskDuplicator\reports`; the last 20 are kept. A report that could not be sent (no connection) waits in the `outbox` folder inside it and is sent at the next start. After a crash the report is not sent at once: it is queued and goes at the next start. Waiting reports are deleted after 14 days, and at most 20 are kept.

To change the setting, open **Options** and choose **Error reports: ask / send always / don't send**. Choosing **don't send** also deletes the reports waiting to be sent.

The same setting is the registry value `SendReports`, which can also be set directly to `ask`, `always` or `never`:

```powershell
reg add HKCU\Software\DiskDuplicator /v SendReports /t REG_SZ /d never /f
```

- `ask` is the default: the program asks.
- `always` sends without asking. The **Always send, don't ask** tick sets this value.
- `never` sends nothing, and the reports waiting in `outbox` are deleted at the next start; the local copy is still written.

From the command line, `--send-report` sends a report when a command fails. The flag is the consent for that run when the setting is `ask` or `always`; with `never` nothing is sent even with the flag. Without the flag nothing is sent, but the local copy is still written.

## Anonymous statistics

Separately from error reports, the program sends a few anonymous numbers so the developer can see which versions are in use and how often operations fail. **It is on by default.** There is no notice or question at the first start: the first start already sends the start message, so turn it off in **Options** before you begin if you do not want it.

What is sent, as exactly these fields and nothing else:

- once when the program starts (the window, or a command-line run that does a job; not for `list`, `health`, `update` or wrong arguments):

  ```json
  {"id":"3f9c0a7be1d24c58a6d0b1e97c42f5a0","v":"2.5.0","os":"Windows 11 Pro 10.0.26100.4351","lang":"en"}
  ```

- once when an operation ends (and when the program crashes):

  ```json
  {"id":"3f9c0a7be1d24c58a6d0b1e97c42f5a0","v":"2.5.0","kind":"job_failed","mode":"clone","code":1450,"detail":"type:diskioexception,vss,src:usb,dst:nvme"}
  ```

  `kind` is `job_ok`, `job_partial` (finished with data loss, or the copy may be inconsistent), `job_failed`, `job_cancelled`, `device_lost` (the source or target disk disappeared) or `crash`. `mode` is `backup`, `restore`, `clone`, `verify` or empty. `code` is the Windows error code of the failure, if there is one. `detail` is a short line made only from a fixed vocabulary: the name of the exception type (for a crash, only this), the key of the program's own error message, the options that were on (`rescue`, `resume`, `vss`, `verifywrite`), the pass of rescue mode, the bus type of the source and target (`usb`, `sata`, `nvme`, or `file`) and, when data could not be read, only the order of magnitude (`lost<1mb`, `lost<1gb`, `lost>=1gb`). Anything else is dropped before sending.

- `id` is a random installation number (32 hex digits) stored in the registry under `HKCU\Software\DiskDuplicator` as `StatsId`. It is not the number used by error reports. **Reset install number** under **Options** deletes both.

**Never sent:** disk serial numbers, disk models or sizes, file or folder names, volume labels, the user name, the computer name, the text of any message, or anything typed in the window. The server does not store IP addresses (its code is in [`server/`](server/), you can read exactly what it keeps). Sending runs in the background with a few seconds of timeout, never repeats, and never changes the result of an operation or delays it; if the server cannot be reached, nothing happens. This is different from [error reports](#error-reports): they contain far more (disk details, log lines, the error text), are sent only with your consent, and go to a different server.

To turn it off:

- in the window: **Options**, switch **Send anonymous usage statistics** off; the setting is the registry value `StatsOn` (`on` / `off`);
- for one command-line run: `--no-stats`;
- always, for everything: set the environment variable `DISKDUPLICATOR_NO_STATS=1`.

The command line sends statistics too, and the setting above applies to it as well.

## Diagnostic log

Every job (backup, restore, clone, verify, from the window or the command line) writes a diagnostic log for the developer: what was opened, which disks, every step and every warning or error, in English. **It is a local file. Nothing is sent anywhere**; error reports are a separate thing and need your consent.

- **Where:** one file per job in the folder `DiskDuplicator-logs` next to `DiskDuplicator.exe`; if that folder cannot be written, or if the program runs from the job's own source disk (a log there would change what is being copied), in `%LOCALAPPDATA%\DiskDuplicator\logs`.
- **How many:** the newest 20 files are kept, older ones are deleted.
- **Never written:** the password (only whether there was one and where it came from), disk serial numbers, volume labels, volume GUID names and the change markers of volumes used by resume. The user profile folder and the user name inside paths are replaced by `%USERPROFILE%` and `%USERNAME%`.
- **What is in it:** disk models, sizes, bus types and the volumes (letter, file system, offset), the options of the job, health values if they were read, the shown messages, damaged areas and their offsets. If you send the file to somebody, they will see the disk models.
- **In the window:** after a job that ended with an error or with data loss the button **Open log folder** appears. **On the command line** the last line of the output is `Diagnostic log: <path>`.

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

### A disk with read errors (rescue mode)

![Rescue mode: pass 2 of 3](docs/rescue-en.png)

**What it is.** A disk with bad sectors is copied in two steps, as data-recovery tools do: first everything that reads easily, then the damaged areas, a little at a time. A copy of a failing disk is not made worse by hammering it: reads that fail are not repeated at once.

**When it starts.** By itself. A **clone** or a **backup** of a physical disk starts in normal mode; at the first read error that means a damaged place of a disk that still answers, the rest of the job continues in rescue mode. Nothing needs to be switched on. It does not apply when the source is a file, nor to restore and verify. A disk that stops answering at all is not "damaged areas": the job stops and reports that the disk is gone.

**The three passes** (the window shows "Rescue mode, pass N of 3"):

1. **Everything that reads easily.** The disk is read in order. A failed block is left for later, and a few more blocks after it are skipped: 1 MiB at first, doubling with every further error up to 64 MiB, and back to 1 MiB after 8 MiB are read without an error. This way a bad region is crossed quickly.
2. **Narrowing.** Each skipped area is read in small pieces from its start up to the first failure, then from its end backwards. Most of what was skipped is recovered; only the core of the damage stays.
3. **Last attempts.** What is left is read in 64 KiB pieces, and a failed piece sector by sector, but only while failed reads stay fast (under 3 seconds each) and fewer than 16 fail in a row. Whatever still cannot be read is zeros in the copy.

**The time budget.** All the time spent on failed reads, in all passes together, is limited: **30 minutes** by default. In the window it is **Minutes for damaged areas** under **Options** (clone and backup); on the command line `--rescue-budget N`. When the time is used up, passes 2 and 3 stop, and in pass 1 every further error skips 64 MiB at once; what was not read is zeros and is reported as not read because of the time limit. **0** means that damaged areas are not read again: one pass, with large skips from the first error (the quickest, with the largest loss). A disk without read errors never enters rescue mode, so the setting does not matter for it.

![Finished with data loss](docs/rescuedone-en.png)

**What you see.**

- While it runs: the pass, and the line "Not read so far: X in N areas".
- At the end: the result **Finished with data loss** (not "Done"), the line "Not read: X in N areas. These areas are zeros in the copy", the list of the lost areas with their offsets, and the volume that each area belongs to where it is known (the first 20 are listed in the window, the rest are in the map file of a clone or, for a backup, in the diagnostic log, up to 200); the details open on their own. The **Open log folder** button leads to the [diagnostic log](#diagnostic-log). If nothing was lost but the copy may be inconsistent (see below), the result reads **Finished, the copy may be inconsistent** and the exit code is also 3.
- On the command line: the line `Finished with data loss: ...` instead of `OK`, the same list, and **exit code 3** ([Exit codes](#exit-codes)).
- The copy holds **zeros** in every lost area. Nothing else is invented: the rest of the copy is what the source returned.
- If everything was read in the end (the passes recovered all damaged areas), the log says "All damaged areas were read in the end: nothing is lost", and the result is an ordinary success.

**Resuming an interrupted clone.** A clone of a failing disk can take many hours, and disks that fail may also drop off the bus. Once a clone has entered rescue mode, it keeps a record of what the target has confirmed. If the job is then stopped (the **Stop** button), the program or the computer dies (the last saved record is used, up to about 30 seconds old, if the checks below pass), or the source or target disk disappears, the progress is not lost. A clone that never met a read error is not resumable: start it again.

![Continue the unfinished copy](docs/resume-en.png)

- **In the window:** start the same clone again (same source disk, same target disk). The program finds the unfinished copy and asks whether to **Continue** or **Start over**. Continuing does not read again what is already copied. **Start over** erases the target and copies everything from the beginning.
- **On the command line:** the same clone command with `--resume` (and `--yes`). If the source was written to in the meantime, add `--resume-changed` (see below).
- **Do not open the volumes of the target disk before resuming.** While a rescue copy is unfinished, the target has no partition table (its first sector holds a marker of this copy), so Windows shows it as an empty, uninitialized disk. Do not initialize or format it: that destroys the copy. Connect both disks and run the clone again.
- **If the source changed** since the interruption (for example Windows kept writing to a volume that the first run read through a snapshot), the question changes:

  ![The source has changed](docs/resumechanged-en.png)

  Continuing may give a copy that is inconsistent: what is already copied and what is copied now come from different states of the source. **Start over** is the safe choice. **Continue anyway** (`--resume-changed`) goes on, and the job then ends with a warning and exit code 3.
- **When resuming is refused** (nothing is written then; the message gives the reason): there is no unfinished copy of this source to this target; the target is another disk, or its marker or copied data are not what they were (the disk was initialized, formatted, written to, or swapped); the target is smaller or has another sector size; the source is not the disk that was being copied, or its start differs; the options differ (**Use all the space of the target disk** / `--no-grow` must be the same as in the first run); the saved data of the copy is missing or damaged; the source changed and `--resume-changed` was not given.
- **Where the progress is kept:** a small map file (and a file with the first block of the disk) in the folder `DiskDuplicator-rescue` next to the exe, or in `%LOCALAPPDATA%\DiskDuplicator\rescue`. **Never on the source disk**: a folder on the source disk is not used, and if no other folder can be written the copy goes on without saved progress and says so. Progress is saved only for what the target has confirmed to have stored, about every 30 seconds. A copy that ended with lost areas keeps its map as a record (marked finished; it cannot be continued); a copy without losses deletes it.
- A new clone or restore to the same target deletes the map of an unfinished copy to it, and the first sector of the target is cleared first, so the old copy can no longer be resumed onto other data.
- **Not every stop can be continued.** If the state of the target is no longer known (a write or verification error, a read error that is not a damaged area, the target lost while the partition table was written at the very end), the saved progress is deleted and the log says to run the clone again from the start.
- **Verify after writing** during a resume covers only what the resumed run writes.
- Resume exists for clone only. A backup to an image is not resumed.

**Backup of a failing disk.** The image is written in order, but passes 2 and 3 come back to earlier places, so after the first error the rest of the disk is first read into a **temporary file next to the image** (`<image>.partial.rescue.tmp`; the log says how large it may get), and the image is written from that file afterwards; the file is deleted at the end. It needs room on the drive of the image: up to the used data of the rest of the disk, in addition to the image itself. For a source whose health is known to be bad the program tells this before the job starts. **Without enough room** (or if the file cannot be created) the backup does not fail: it reads straight into the image in one pass, trying each damaged area right away within the time limit, and says so in a warning; areas that cannot be read are zeros in the image. **The image stays a valid `.ddup`** in both cases: the format is unchanged, `verify` and `restore` work as usual, and the lost areas are zeros.

**The target may drop out too.** If the target disk disconnects during a clone and comes back, the program checks that it is the same disk and goes on from the last confirmed point; if that cannot be confirmed, it stops and writes nothing more.

### Snapshots and a failing source disk

A snapshot (VSS) keeps the volume as it was by saving every later change to it, so a snapshot makes the source disk **write** - which a failing disk should not be asked to do. A snapshot is therefore avoided or removed, but only where a **lock** of the volume can take its place: a locked volume cannot change while it is read. So:

- **Windows deletes a snapshot by itself** (for example, when it runs out of room for it): the job stops with a message. Nothing is mixed in silently.
- **A clone or a backup meets a damaged area** and switches to rescue mode: each volume that has a snapshot is **locked** first; once the lock holds, the program deletes the snapshot itself and the copy goes on. The list of used clusters of the volume is read again; areas that were taken for free space before but are in use now are copied after all. A volume that cannot be locked (it is in use, such as the system volume) **keeps its snapshot** and is still read from it; the log says so.
- **A volume read partly from its snapshot and partly directly** gets one warning, and the job ends with exit code 3: the copy of that volume may be inconsistent. A volume read entirely one way gets no such warning. A resumed clone keeps this warning when an earlier run of the same copy read a volume both ways.
- **A volume copied in two runs.** When an interrupted copy is continued, a volume that an earlier run read from a snapshot or without protection (neither locked nor from a snapshot) and that is read again now gets a warning, and the job ends with exit code 3: its copy may be inconsistent. A volume copied completely before the interruption is not affected.
- **A copy resumed more than once.** If a volume was read without protection (neither locked nor from a snapshot) in an earlier run of a resumed copy, every later run that finishes warns that this volume may be inconsistent. A volume copied from a snapshot in one run and partly in a later run is warned in every run after that, even if the last run reads nothing of it.
- **Snapshots turned off.** Turning snapshots off (--no-vss or the unticked box) means no snapshots are made, not that the source is unprotected: a resumed copy of a failing disk still locks its NTFS volumes, and an ordinary copy locks them when rescue mode starts. A volume that cannot be locked, or that was read (in part or in full) before its lock, is reported as possibly inconsistent (exit code 3). A backup of a failing disk with snapshots off takes no locks (the image may be stored on one of its volumes) and reads its volumes live, as in 2.4.0 and earlier: if Windows writes to them during the backup, the image of such a volume may be inconsistent, and the program does not warn about it.
- **If the health of the source disk is bad** (the status "bad", or a score in the red band, as shown in the window or read by the command line before the job), each volume is locked instead of getting a snapshot, for a clone and for a backup, and the log says why. A volume that cannot be locked gets its snapshot as usual. A disk whose health was not read is treated as before. Resuming an interrupted clone does not make snapshots: it locks the volumes.
- **A volume read with neither a lock nor a snapshot** (its lock and its snapshot both failed on a disk in bad health, a resumed clone could not lock it, or a snapshot failed before the job switched to rescue mode) gets a warning, and the job ends with exit code 3: its copy may be inconsistent. A snapshot that fails on a healthy disk, with no rescue mode, keeps the old outcome: a warning, exit code 0.
- **A locked volume cannot be used by other programs** until the job ends; the log tells which volumes are locked, and they are released however the job ends.
- **Resuming** a copy whose first run read volumes through snapshots almost always finds the source "changed", because Windows kept writing to it; the message explains this.
- **A new job to the same target** (a fresh clone or a restore) ends an interrupted rescue copy to it: its saved progress is deleted and the first sector of the target is cleared before anything else is written, so that copy cannot be resumed onto other data.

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

At the end of **Options** are the [error report](#error-reports) setting (**ask**, **send always**, **don't send**) and the **Reset install number** button, then the **Send anonymous usage statistics** switch (see [Anonymous statistics](#anonymous-statistics)). They are kept for the program as a whole, not per job.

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
- **Shut down the computer when finished** (off by default). After a successful run, once the finish signal has played (if the sound is on; a few seconds), the computer shuts down at once, whether or not the program window is in front; there is no countdown. After an error, a stop, or a run with warnings the computer stays on, so the message remains on screen. The shutdown is not forced: a program with unsaved work can hold it.

Both settings can also be changed while the job is running, with the switches under the animation.

## Safety checks

Before anything is written to a target disk, the program checks that:

- the target is not the disk Windows is running from (such disks are not even listed as targets);
- the source and the target are different disks;
- the target is large enough: at least as large as the source disk, or, for a smaller target, large enough for the data (see the limitations);
- the image file is not stored on the target disk;
- the password is correct and the image header is valid.

Writing to a disk then requires an explicit confirmation: a dialog naming the disk, with a checkbox that must be ticked. On the command line the same is done with `--yes`.

## Limitations

- **Whole disks only.** Individual partitions cannot be selected.
- **A smaller target works if the data fits.** Before writing, the program reads how much of each NTFS volume is in use and shows the smallest target it needs. The largest NTFS volume (normally C:) is then made smaller, and the partitions after it (such as the recovery partition) move up behind it. Every volume keeps 1 GB plus 1% of free room after its last used cluster. If data lies close to the end of a volume, the program names the exact amount to shrink it by first. For an NTFS volume of a connected disk the clone screen then offers a **Shrink** button: after a confirmation Windows itself shrinks that volume and nothing is copied yet; if Windows cannot free that much, the program says how much it can, and the volume stays as it is. Unpartitioned space between partitions is not copied to a smaller disk. Volumes that are not NTFS, BitLocker volumes and volumes that cannot be read from a snapshot are never made smaller. An image made by a version before 2.5.2 can only be restored to a disk at least as large as the one in the image. A larger target works, see [A target larger than the source](#a-target-larger-than-the-source). On an MBR disk no more than 2 TB can be used.
- **A clone keeps the source's disk identifier.** While both disks are attached to one computer, Windows keeps one of them offline.
- **Snapshots and free-space skipping are NTFS only.** Other partitions (EFI, FAT32, exFAT, Linux) are copied as they are, in full.
- **Dynamic disks, Storage Spaces and BitLocker**: copied as raw sectors. A BitLocker volume is read through the snapshot in unlocked form, so the image holds decrypted data — protect it with a password. This case has not been tested.
- A lost image password cannot be recovered.
- **Rescue mode has not been tried on real failing hardware yet.** It is tested on plain files and virtual disks with simulated read errors, lost devices and lost target caches. A real failing disk may behave in ways a simulation does not (slow reads of many seconds, a drive that resets itself, USB bridges that hide errors). Do not count on rescue mode as the only copy of data you cannot lose: copy the most important files separately first.
- Rescue mode reads a damaged disk gently, but it cannot undo damage. A disk that is dying may stop answering at any moment; the job then stops and reports the disk as gone, with the progress saved for a clone.
- The source disk must stay connected as the same disk for a resume; a source that was changed is a risk to the consistency of the copy (see above).
- A volume that is locked for a failing disk is unavailable to other programs until the job ends.
- Resume is for a clone of one physical disk to one physical disk; there is no resume for a backup or a restore.

## Testing status

Automated tests cover the image format and the copy engine (403 checks, run on plain files with simulated faults: bad areas, a lost source, a target that loses its write cache, an interrupted and resumed copy, snapshots and locks, the diagnostic log, error reports and statistics) and a real-disk run on virtual disks: clone, image, restore, file-by-file comparison and `chkdsk`. Writing to a larger disk was tested on virtual disks, 1 GB to 3 GB, with GPT (data partition followed by a recovery partition) and MBR layouts, with the option on and off. Verify after writing was exercised in these tests, and the engine test confirms that a deliberately damaged target is detected. A live 477 GB NVMe system disk was imaged and verified.

For rescue mode the real-disk script has a section (`build\test-disks.ps1 -Rescue`, with the test build) that uses virtual disks: a clone with a bad area, a clone stopped part-way and continued, the same onto a larger target, and a refused continuation onto another disk. The read errors there are simulated by the test build; **no real failing disk has been used**.

The self-update was run end to end against a real release: download, verification, replacement, restart of the new file.

The disk health page was checked on one SATA hard disk and one NVMe SSD.

Not yet covered: restoring onto physical hardware and booting from the result, disks with 4K native sectors, MBR system disks. Dropping a file into the elevated window, the taskbar progress and the sleep prevention were not machine-tested. Test a restore before you rely on a backup.

## Command line

```
DiskDuplicator.exe list
DiskDuplicator.exe health
DiskDuplicator.exe update [check]
DiskDuplicator.exe backup  disk:1 D:\backup.ddup --password-env DDUP_PASSWORD [--no-compress] [--no-vss] [--no-smart] [--rescue-budget N]
DiskDuplicator.exe restore D:\backup.ddup disk:2 --password-env DDUP_PASSWORD --yes [--no-grow] [--verify-write] [--check-first]
DiskDuplicator.exe clone   disk:1 disk:2 --yes [--no-grow] [--verify-write] [--rescue-budget N] [--resume | --resume-changed]
DiskDuplicator.exe verify  D:\backup.ddup --password-stdin < password.txt
```

| Option | Meaning |
|---|---|
| `--password-env NAME` | Password for an encrypted image, read from the environment variable `NAME` |
| `--password-stdin` | Password for an encrypted image, read as one line from standard input (a pipe or a redirected file) |
| `--password P` | Password on the command line. Still accepted, but other programs can see it and it may stay in the shell history, so a warning is printed. Use one of the two above |
| `--no-compress` | Store blocks uncompressed |
| `--no-vss` | Read volumes directly, without a snapshot |
| `--no-smart` | Copy free space too |
| `--no-grow` | Keep the original partition sizes on a larger target |
| `--verify-write` | After writing, read the target back and compare (restore and clone) |
| `--check-first` | Restore: read and check the whole image before the target disk is touched |
| `--rescue-budget N` | Backup and clone: minutes for damaged areas of a failing source, all passes together (default 30; `0`: damaged areas are not read again, one pass with large skips). See [rescue mode](#a-disk-with-read-errors-rescue-mode) |
| `--resume` | Clone only: continue an interrupted rescue copy of the same source to the same target. Nothing is written unless every check passes |
| `--resume-changed` | Clone only: as `--resume`, also when the source was written to since the interruption (the copy may then be inconsistent; the job ends with exit code 3) |
| `--shutdown` | Shut the computer down one minute after a successful run. Not done if the run finished with warnings (the log says so; the exit code stays 0) |
| `--yes` | Required to overwrite a disk |
| `--send-report` | Send an error report if the command fails (see [Error reports](#error-reports)) |
| `--no-stats` | Send no anonymous usage statistics in this run (see [Anonymous statistics](#anonymous-statistics)) |
| `--log file` | Write the log to a file |
| `--lang en\|ru` | Language of messages |

Give the password only one way. Run it from an elevated prompt. A file path may be used in place of `disk:N` to read or write a raw disk image. `--resume` and `--resume-changed` are refused for any command but `clone`.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Success. Warnings, if there were any, are listed at the end of the output (and `OK` is printed) |
| `1` | The job failed or was stopped. The message is the last line; a stopped rescue copy says how to continue it |
| `2` | Wrong arguments, or `--yes` is missing for a command that overwrites a disk |
| `3` | The job finished, but data of the source could not be read (zeros in the copy), or the copy may be inconsistent (the source changed between the runs of a resumed copy, or a volume was read with neither a snapshot nor a lock). The output says `Finished with data loss` or `Finished, but the copy may be inconsistent` **instead of** `OK`, and lists the areas. Applies to clone and backup |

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
| 80 | 4 | PBKDF2 iterations (at most 2,000,000) |
| 84 | 16 | Key check, encrypted images since 2.3.2; zeros when absent |
| 100 | 28 | Reserved, zeros |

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

The key check is the first 16 bytes of HMAC-SHA256(key, `ddup-key-check`). It tells a wrong password apart from damage at the start of the image: if it does not match, the password is wrong; if it matches but the first record fails, the image is damaged. It reveals nothing about the key and does not make guessing cheaper, since each guess still costs the full PBKDF2 run. Older versions wrote these bytes as zeros and ignore them on reading, so the format version stays 1: older versions open new images, and images without the check open as before (there a failing first record can only be reported as a wrong password). A header asking for more than 2,000,000 PBKDF2 iterations, ten times the default, is refused as damaged or not supported instead of keeping the program busy.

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
- **Real-disk test**, from an elevated prompt. It creates 1 GB VHD files in the folder and touches only those; the folder must be empty:
  `build\test-disks.ps1 -Dir <empty folder> -Exe dist\DiskDuplicator.exe`
- **Rescue test**, from an elevated prompt, with the test build (the release exe has no fault hooks). It does the real-disk test and then the rescue section on VHD files of 1 GB and 2 GB:
  `build\test-disks.ps1 -Dir <empty folder> -Exe build\DiskDuplicator.test.exe -Rescue`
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
| `src/Rescue.cs` | Rescue mode: map, passes, resume, rescue backup |
| `src/DiskIdentity.cs`, `src/Protect.cs` | Which disk is which; which disks must never be written |
| `src/DiagLog.cs` | Diagnostic log |
| `src/ErrorReport.cs`, `src/Stats.cs` | Error reports and anonymous statistics (`server/` holds their receivers) |
| `src/Health.cs` | S.M.A.R.T. and NVMe health reading |
| `src/PartLayout.cs` | Read-only model of a disk's partition table (MBR, GPT) and its checks |
| `src/PartPlan.cs` | Partition planner: rules, virtual copy, simulation, safety checks |
| `src/PartDemo.cs`, `src/UiPartitions.cs` | Sample disks for screenshots; the Partitions page |
| `src/Updater.cs` | Update check and self-replacement |
| `src/Sounds.cs` | Start and finish signals, synthesized at run time |
| `src/Ui.cs`, `src/MainWindow.xaml` | Interface |
| `src/Strings.cs` | English and Russian texts |
| `src/Program.cs` | Entry point and command line |

## Disclaimer

This program writes directly to disks. Choosing the wrong target destroys its contents. It is provided as is, without warranty of any kind; see [LICENSE](LICENSE). Keep more than one backup of anything important.

## License

[MIT](LICENSE)
