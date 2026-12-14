# T-U04: the engine under Mono on Debian 13 - findings

Probe only: `src/` unchanged. Run on a Windows 11 host (csc.exe of .NET Framework 4, C# 5) and in unprivileged `debian:trixie` (13.8) containers.

## Files

- `compile-engine.ps1`: non-UI sources, /noconfig, no WPF.
- `WpfShim.cs`: WPF/UI stand-ins; this is the coupling.
- `make-probe-src.sh`: scratch copy of src + 4 patches.
- `NativeLinuxShim.cs`, `Posix.cs`: RawDevice file I/O over libc.
- `CryptoLinuxShim.cs`: AesGcm via CNG on Windows, OpenSSL elsewhere.
- `CliLauncher.cs`: Cli.Run by reflection.
- `run-selftests.sh`.
- `RawIoProbe.cs`: Q6.
- `CryptoVectors.cs`: Q5.
- `HttpProbe.cs`, `webkit-window.py`, `ui-probe.sh`: Q7.

Reproduce:

1. `sh make-probe-src.sh <tmp>/psrc`
2. `compile-engine.ps1 -Out <tmp> -Src <tmp>\psrc -Name patched -Extra "<full paths of WpfShim.cs;NativeLinuxShim.cs;CryptoLinuxShim.cs;Posix.cs>"`
3. In a trixie container with Mono: `run-selftests.sh /t/patched.exe /t/run`

## 1. Mono in Debian 13

trixie/main ships mono-runtime, mono-complete and libmono-system-*4.0-cil, version 6.12.0.199+dfsg-6 (tarball Apr 2025). No external repo needed; the mono-project archive and the WineHQ fork were not tried. libcrypto.so.3 (OpenSSL 3.5.9) is in the base image.

Installed sizes (--no-install-recommends, bare trixie):

| Set | Size |
|---|---|
| mono-runtime | 56.0 MB |
| + system-core + system-management (minimal working set) | 56.2 MB |
| + system-web-extensions (only for JavaScriptSerializer) | 104 MB |
| mono-complete | 329 MB |

/usr/lib/mono is 30 MB. Replacing JavaScriptSerializer (own JSON code, or DataContractJsonSerializer at +1.2 MB) keeps the runtime at about 57 MB.

## 2. Self-tests under Mono

The unchanged test exe runs nothing:
- Program.Main cannot be JIT-compiled: PresentationFramework not found.
- Cli.Run by reflection also fails: TypeLoadException on DiskInfo.GoodBrush (PresentationCore).

Probe build: same sources and csc, no WPF, plus WpfShim and 4 patches:
- SetErrorMode/AttachConsole guarded;
- 8 kernel32 file calls of RawDevice moved to libc;
- MoveFileExW replaced by rename(2);
- AesGcm moved to OpenSSL.

Results: with mono-complete 25 of 31 runs pass; with the minimal set 23 (report and stats need System.Web.Extensions).

- **OK:** kdf, health, report, identity, retry, snapreg, diaglog, io-selftest x2, rescue, stats, part, plan, estimate, where, report-url; backup (encrypted, plain, compressed), verify; verify with a wrong password returns rc 1 as expected; restore and clone produce SHA-256-identical data.
- **Partial:**
  - pipeline 114 ok / 38 FAIL and vss 49 / 7: all failures are "file held open" or lock release, an fd artifact of the probe shim;
  - backuprescue 29 / 3: FSCTL_SET_SPARSE.
- **Fail:** protect, list, health: FindFirstVolumeW, then WMI.

Cross-format: a 67 MiB encrypted and compressed image made by the Windows exe was restored under Mono, and one made under Mono was restored by the Windows exe; both came out SHA-256-identical. The images differ by 0.3 % in size (zlib vs .NET Deflate); the format is the same.

## 3. Failure classes

| Class | Behaviour under Mono |
|---|---|
| WPF (Program.Main, DiskInfo) | Blocks everything, including the CLI |
| kernel32 P/Invoke | EntryPointNotFoundException |
| bcrypt | DllNotFoundException |
| WMI | Assembly loads; queries throw NotImplementedException |
| Registry | HKCU emulated in ~/.mono/registry (lost on a live system); HKLM keys null |
| Win32 paths (`\\.\PhysicalDriveN`, `\\?\Volume{}`) | Used in Disks, DiskIdentity, ErrorReport, Health, PartLayout, Rescue |
| Other | System.Web.Extensions; WindowsPrincipal.IsInRole(Administrator) is true for root; SoundPlayer constructs (playback untested) |

## 4. Compile-time coupling and dependency map

Compiled with /noconfig and only System, System.Core, System.Management and System.Web.Extensions, just 2 files fail without WPF:
- **Disks.cs**, lines 34/36/53/54/101: Brush, SolidColorBrush, Color, Visibility in DiskInfo.
- **Program.cs**: MainUi (l.26), Application, MessageBox*, DispatcherUnhandledExceptionEventArgs, MainUi members (145-158).

WpfShim.cs (~60 lines) is enough to cover both. Other compile facts:
- Without System.Management the first error is Disks.cs:611.
- build.ps1 relies on csc.rsp (~40 implicit references); the Linux build should use /noconfig.
- 42 DllImports in 7 files: Native 28, Crypto 7, Disks 2, ErrorReport 2, Engine 1, Protect 1, Ui 1.

**Portable as is (15):** ImageFormat, Pipeline, PartPlan, PartDemo, Perf, Strings, PartLayoutTests, PartPlanTests, P2Tests, T12Tests, T21Tests, T22Tests, T27Tests (needs the JSON assembly), T29Tests, T30Tests (T29/T30 not run).

**Needs the platform layer (16):**

| File | Windows dependencies |
|---|---|
| Crypto | bcrypt AesGcm -> OpenSSL; Kdf portable |
| Engine | MoveFileExW |
| Native | 28 P/Invokes, RawDevice handle type, DeviceErrors Win32 codes -> errno table, KeepAwake; TolerantRead/TestHooks portable |
| Disks (heaviest) | WMI (shadow copies, volumes, MSFT_*), 2 imports, 36 Native calls, VolumeLock, DiskSource, VSS, enumeration, WPF in DiskInfo |
| DiskIdentity | IOCTLs -> udev |
| Health | WMI + SMART -> smartctl; scoring portable |
| Protect | WMI, registry, QueryDosDeviceW |
| Rescue | volume open, FSCTL_GET_NTFS_VOLUME_DATA/QUERY_USN_JOURNAL, GetDiskFreeSpaceExW, FSCTL_SET_SPARSE; logic portable |
| PartLayout | IOCTL_STORAGE_QUERY_PROPERTY |
| ErrorReport | HKCU, GlobalMemoryStatusEx, GetTickCount64, PhysicalDrive, JSON |
| Stats | HKCU, HKLM, JSON |
| DiagLog | HKLM version |
| Sounds | SoundPlayer/ALSA |
| T23Tests | VolumeLock |
| T24Tests | FSCTL_SET_SPARSE |
| Program | Split: Cli portable after the AttachConsole guard; Main is UI only |

**UI only (3):** Ui, UiPartitions, UpdateGlow.

**Windows-only feature (1):** Updater.

## 5. Crypto

- Encryption: AES-256-GCM via CNG (ChainingModeGCM), 12-byte nonce, 16-byte tag, AAD per record; status 0xC000A002 -> false.
- KDF: PBKDF2-HMAC-SHA256 written out on HMACSHA256, 200,000 iterations (max 2,000,000). Key check: HMAC(key, "ddup-key-check")[0..16].
- kdf-selftest passes under Mono: the written-out PBKDF2 equals Mono's Rfc2898DeriveBytes(SHA256).
- CryptoVectors: 21 GCM vectors (0 .. 1 MiB+3, AAD 0/13/64) and 6 PBKDF2 vectors are identical between Windows CNG and Linux OpenSSL EVP (P/Invoke from Mono). 18 foreign ciphertexts were decrypted each way and a flipped tag was refused: "crypto parity OK" both ways.
- PBKDF2 200k speed: .NET 0.82-0.89 s, Mono 1.15-2.36 s.

Parity plan: IAeadCipher in IPlatform, a shared Kdf, a committed vectors file checked by test-engine, and a cross-format image round trip.

## 6. Raw I/O from Mono

Works under Mono:
- open(O_RDWR|O_CREAT|O_CLOEXEC), ftruncate to 6 GiB sparse, lseek, pwrite/pread64 at 5 GiB+4096, EOF returns 0, fsync.
- open(O_RDONLY|O_DIRECT) + posix_memalign(4096) with aligned pread64. An unaligned read gives EINVAL on overlayfs/ext4 and is accepted on tmpfs and the Docker host share.
- errno via SetLastError + Marshal.GetLastWin32Error: ENOENT 2, EBADF 9, EINVAL 22, ENOTTY 25 (BLKGETSIZE64 on a file).

Mono specifics that affect the design:
- A libc fd wrapped in new SafeFileHandle(fd, true) is NOT closed by Dispose. Platform.Linux needs its own SafeHandle that calls close(2), so the type of RawDevice.Handle must change.
- FileStream.SafeFileHandle is a plain fd, but disposing only the handle leaves the fd open while the stream lives (the cause of the shim artifact above).
- Win32 codes and errno collide (38, 23, 121), so DeviceErrors needs a separate errno -> IoClass table.

Block ioctls needed: BLKGETSIZE64, BLKSSZGET, BLKPBSZGET, BLKFLSBUF, BLKRRPART, BLKROGET, BLKDISCARD, SG_IO, HDIO_GET_IDENTITY. Not tested on a real block device (needs loop + root).

## 7. UI window

HttpListener under Mono on 127.0.0.1:<random port> with a one-time key:
- page 200 (1398 B, 0.1 s on first request incl. JIT), API 200 (<1 ms);
- 403 without the key;
- connections on the other interface refused.

Options, added on top of xfce4+lightdm (362 MB), timed under Xvfb:

| Option | Added | Window | Page | Warm start | Behaviour |
|---|---|---|---|---|---|
| (a) firefox-esr 153.9 --kiosk | +314 MB (0 if Firefox is the image's browser) | 3.0 s | 3.9 s | 3.7 s | Closes with Alt+F4 only; needs a prepared profile |
| (b) python3-gi + gir1.2-webkit2-4.1 (WebKitGTK 2.54.3) | +455 MB (+452 on top of Firefox) | 0.27 s | 0.6 s | 0.77 s | Own window; navigation outside 127.0.0.1 blocked; no context menu |
| (c) cog / surf / Epiphany / Chromium | +448 / +452 / +502 / +620 MB | not run | | | |

Of WebKit's 112 packages: libllvm19 127 MB and mesa-libgallium 42 MB (likely in a real-hardware image anyway), libwebkit2gtk 97 MB, libjavascriptcoregtk 33 MB.

## 8. Verdict

Mono is viable for the engine. With the same sources and the same csc.exe, 4 mechanical patches and probe-quality Linux I/O and OpenSSL layers, 25 of 31 engine runs passed under Mono 6.12 on Debian 13. They include encrypted and compressed backup, verify, restore and clone, with images crossing Windows <-> Linux both ways.

Risks:
1. Mono 6.12 is the last line (the project moved to WineHQ). Debian 13 carries it; later Debian releases may not.
2. Speed: the encode stage of a 512 MiB backup takes 6.2 s under Mono vs 1.9 s under .NET Framework (totals 7.9-10 s vs 3.9-5.2 s; 51-65 vs 98-130 MB/s). PBKDF2 is 1.4-2.8x slower. Clone is unaffected. Not profiled.
3. SafeFileHandle cannot carry a libc fd.
4. Win32 and errno codes collide.
5. Size: Mono adds 56 MB; avoid System.Web.Extensions. WebKitGTK adds ~450 MB unless Mesa is counted as already present or Firefox kiosk is used.
6. build.ps1 depends on csc.rsp.

Alternative: modern .NET (8/10, linux-x64, self-contained, trimmed, ~30-70 MB).
- Cost: needs the SDK, MSBuild and runtime packs, which goes against the csc-only rule (owner decision). The source work is similar: JavaScriptSerializer and System.Management are missing there too.
- Gain: a maintained runtime, a faster JIT, built-in AesGcm and an fd-backed SafeFileHandle.
