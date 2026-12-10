# Disk Duplicator — instructions for Claude

## How work is organized

This project is developed in **orchestrator mode**. The main session plans, delegates to subagents, independently verifies their work and integrates only what passed. The full rules are in [docs/ORCHESTRATION.md](docs/ORCHESTRATION.md); follow them. The log of delegated tasks is in `.orchestration/`.

Short version:

- Code changes are made by subagents, each in its own git worktree and branch. Pick the weakest sufficient model: Haiku for lookups and trivial edits, Sonnet for regular development, Opus for architecture, hard algorithms and audits.
- A subagent's report is not proof. Read the diff, build, run the tests, then decide: APPROVED, REVISION_REQUIRED, REJECTED, BLOCKED or ESCALATED.
- Do not change `main` before the result is verified. No force push. Push and release only when the owner says so.
- Talk to the owner in Russian.

## Project facts

- One portable Windows executable. C# 5 only: the compiler is the one built into .NET Framework 4 (`csc.exe`), so no string interpolation, `?.`, `nameof`, `out var` or expression-bodied members. No NuGet packages, no MSBuild.
- UI is WPF with loose XAML (`src/MainWindow.xaml`, loaded by `XamlReader`, no `x:Class`); all wiring is in `src/Ui.cs`.
- Every user-visible string goes through `L.T` / `L.F` with English and Russian text in `src/Strings.cs`.
- Build: `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Test`. It must compile without warnings.
- Tests: `build\test-engine.ps1 -Dir <empty folder>` (no administrator rights). `build\test-disks.ps1` and `build\test-grow.ps1` need administrator rights and create their own VHD files; subagents do not run them.
- Starting `DiskDuplicator.exe` without arguments asks for elevation. To render the window without it: `build\DiskDuplicator.test.exe --screenshot <png> <backup|restore|clone|verify|run|health> <en|ru> [options|update]`.
- The program writes to raw disks. Never run it against a physical disk in a test.
- Screenshots and docs must not contain details of the owner's machine; the demo disks are used for them.
- Scripts in `build\` stay ASCII-only: Windows PowerShell 5.1 misreads UTF-8 without a BOM.
