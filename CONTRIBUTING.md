# Contributing

Thanks for helping. This app writes to raw disks, so changes are held to a high bar for safety.

## Ground rules

1. **Never test write code on a real disk.** Use disk image files (unit tests) or virtual disks (`scripts/run-vhd-suite.ps1`).
2. **Every operation is a `PendingOp`** (`src/DiskParted.Core/Operations.cs`):
   - `Apply(World)` checks the change against the preview model and updates it. Throw `OpException` with a plain-language reason when the change is impossible. It must not touch the disk.
   - `Execute(ExecContext)` does the work. Re-read the live disks (`StorageSnapshot.Query()`) and check again before writing.
3. **Data moves must be resumable or atomic.** In-place moves go through `MoveEngine` and its journal. Anything that rewrites a partition table saves the old one first.
4. **Refuse rather than guess.** If the app can't be sure (unknown file system, layout mismatch, BitLocker), stop and say why.
5. Add a unit test for new logic, and a step in `VhdSuite.cs` for new write paths.

## Building and testing

```powershell
dotnet build -c Release
dotnet run -c Release --project tests\DiskParted.Tests     # must print "All tests passed."
.\scripts\run-vhd-suite.ps1                                   # admin; creates and deletes its own virtual disks
```

## Pull requests

- Keep them focused; describe what you tested and how.
- UI text: short, plain sentences. Say what will happen to the user's data.
- Match the existing style (`.editorconfig`).

## Ideas that would help

- WinPE bootable media so the Windows partition itself can be moved and resized offline.
- Moving FAT32/exFAT partitions with resizing (file-system-level resize).
- Dynamic disk support; primary ⇄ logical conversion.
- Translations.
