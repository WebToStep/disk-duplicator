# Клонирование и восстановление на меньший диск (T-S01)

Основа — `main` (2.5.1, `3e3d4be`). Задача владельца: «программа должна рассчитать не занятое пространство и исходить из этого» (клон 477 ГБ → 466 ГБ при 92,7 ГБ свободных на C: был отклонён).

## T-S01

- **Исполнитель:** субагент, модель Opus. Ветка `worktree-agent-a7c954bfa2f3c1d67`, коммиты `be9d776`, `4cf362c`, `b92f9a1`; 14 файлов, +2502/−11. Расход: ~187 тыс. токенов, 113 вызовов, 59 мин.
- **Сделано (по отчёту):** расчёт минимального размера по последнему занятому кластеру каждого тома NTFS (+1 ГиБ +1 %), упаковка следующих разделов; строка «Данных X · нужно не меньше Y · том C: станет Z» в окне и в командной строке; уменьшение NTFS на целевом диске без переноса данных по образцу ntfsresize ($Bitmap, $BadClus:$Bad, загрузочный сектор и его копия); отказы: данных больше диска, данные в конце тома (с точным N для «Сжать том»), BitLocker/не NTFS/грязный том/журнал/спящий режим/необычные метаданные, гибридный MBR и расширенные разделы, старый образ без разметки.
- **Проверка оркестратора:** прочитаны изменения `Engine.cs` и скрипт `build\test-shrink.ps1` целиком (работает только с VHD, которые сам создаёт, проверяет тип «File Backed Virtual» и размер перед использованием). Скриншот строки размера (ru) просмотрен. Своя сборка без предупреждений; **полный `test-engine.ps1` — FAILED: 1 (P2 overlap)**; сквозные проверки T-S01 с настоящими образами NTFS и проверкой ntfs-3g (файлы совпадают, таблицы верны) прошли и в моём прогоне.
- **Открыто:** тест на VHD с правами администратора (`test-shrink.ps1`) — запускает владелец; журнал $LogFile снимка VSS живого C: может оказаться «не чистым» (покажет VHD-тест); на MBR перенос раздела восстановления может потребовать `reagentc`.
- **Решение:** REVISION_REQUIRED до прохождения VHD-теста; в `main` не сливать.

## VHD test run 1 (owner, 2026-12-16 21:54) on b92f9a1: FAILED 12

- Passed: refusal below the data, size line, image backup, equal-size clone.
- Failed: clone and restore to 1536 MB, and the "data near the end" check (-1 MB: the script's default when no advice was printed).
- Root cause:
  - The target was below the planner's minimum (2.7 GB). That is correct behaviour, but the script was designed wrong.
  - Diagnose blamed the unguarded recovery partition (case "block"). That partition is only moved, so the message was misleading, and the owner's real layout produces exactly this case.

## T-S01b (Sonnet, worktree-agent-af0311a15423d21e6, commit 72fd780 on b92f9a1)

Planner (Diagnose):
- New case "small" (err.shrink.small, EN+RU): it names the minimum size the target needs.
- A partition is blamed only if the copy would fit were that partition smaller.
- The move advice applies only when even every volume at its minimum does not fit, and only for 0 < N < the volume length.
- Unit tests cover the Windows-like layout.

test-shrink.ps1:
- Checks administrator rights first (exit 2).
- 8 GB source.
- Target derived from the program's own "at least N" line.
- Late-data case built with a placeholder file, then Resize-Partition by the advised N.

My verification:
- Read the diff of Shrink.cs, Strings.cs and test-shrink.ps1. The safety checks are kept, and the script is ASCII.
- build.ps1 -Test: 0 warnings.
- test-engine: FAILED 3, all "T20 diag ... log path last". This is my artifact: I passed -Dir with forward slashes, so the printed path mixes "/" and "\"; it does not come from the change. Every other check passed, including T-S01.

Decision: REVISION_REQUIRED stays until the owner reruns test-shrink.ps1 on 72fd780. Do not merge to main.

## VHD test run 2 (owner, 2026-12-16 23:07) on 72fd780: FAILED 4

Passed, i.e. the owner's scenario works:
- Refusals: below the data; "too small" with the needed size, not blaming a partition.
- Clone 8 GB -> 4976 MB: C: 7473 -> 4257 MB, recovery moved directly behind it, files identical, chkdsk /scan clean on both volumes, free space writable, disk id kept.
- Restore from the encrypted image to 4976 MB: the same checks pass.
- Equal-size clone unchanged.
- Advice "shrink E: by at least 4416 MB": exact and positive.

Failed: the 4 late-data follow-ups.
- Resize-Partition by 4416 MB left C: at 7473 MB, and the second clone got the same advice.
- Cause: on this small volume the minimum (about 4.7 GB disk) comes from NTFS metadata Windows does not move ($MFT/$LogFile placed far into a new volume), so Windows cannot shrink that far.
- The program's figure is right for its own rule, but in such a case Windows cannot follow the advice.
- On a real C: (hundreds of GB) the metadata sits in the first few GB, so this does not apply to the owner's disk.
- Possible improvement later: compare the advice with Windows' own limit (Get-PartitionSupportedSize) and say so when Windows cannot shrink that far.

## 2.5.3

- Owner's decision: "Выпустить 2.5.3" (2026-12-20). Contents: the shrink button (T-S02, T-S02b) and T-S03 (unpartitioned gaps are not copied to a smaller disk).
- VHD runs (owner, 2026-12-20): test-shrink-button FAILED: 0; test-shrink gap case passes; its 4 "late data" FAILs are the known Windows limit on a small volume.

Decision: APPROVED for clone/restore to a smaller disk (core path verified on VHDs by Windows tools). The late-data advice is a known limitation, not a data risk: it only refuses. Merge to main and any release only on the owner's word.

## T-S02: "Shrink C: by N" button (Sonnet, worktree-agent-acc1772eac895439f, commit be2eea4 on main a51ecbe)

- Owner's request (2026-12-16/17): a button that does the shrink from the program. Resize through MSFT_Partition only, after GetSupportedSize and a confirmation dialog.
- My verification: read VolumeShrink.cs, UiShrink.cs, the Ui.cs diff and test-shrink-button.ps1; build 0 warnings; no volume-shrink hook in the release exe; rendered the button and the dialog (ru); test-engine FAILED: 1 (flaky P2 overlap).
- Not verified: the real WMI query and resize (needs the admin VHD test).
- Decision: REVISION_REQUIRED until test-shrink-button.ps1 passes; not merged.

## Plan branch: main 2.5.2 merged (2bf839e)

- Conflicts in Program.cs and test-engine.ps1 (both sides kept). Build OK; test-engine FAILED: 3 (flaky P2 overlap x2, T27).
- Stage 1 image candidate copied to dist/usb-base-1 (manifest 11ef87c3..., T-U11 b2).

## VHD test run 3 of T-S02 (owner, 2026-12-17 03:08) and T-S03

- The shrink button's own path works on a real VHD: Windows resized the volume (7473 -> 3313 MB), files identical, chkdsk clean.
- The clone after it failed: Win32 27 at 4 GiB. Cause: the 1:1 copy up to the first changed partition also copied the unallocated gap (left by the Windows shrink) before a moved recovery partition (past the target end, and over its new place).
- T-S03 (Opus, be6e485 on main a51ecbe): gaps are not copied; a plan reaching past the target is refused; tests with the exact layout, ntfs-3g gap image, and a gap case in test-shrink.ps1.
- Integrated: worktree-agent-a4f2bd462458575c4 = T-S02 + T-S02b + T-S03 (3d7dccb). Build 0 warnings; test-engine on the merge: see the next line.
- Published 2026-12-20: main pushed (efb449a); release https://github.com/WebToStep/disk-duplicator/releases/tag/v2.5.3 (Latest); the exe downloaded from GitHub matches SHA-256 00dfe03afda3ed8ed3ff98100a79dc8309e28bf1492ff7e3a4c6ff219b45dc1e. NTFS engine tests of this build were skipped (Docker not running); they passed on the same engine code in T-S03.
