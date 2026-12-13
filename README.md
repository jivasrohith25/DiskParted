# DiskParted

A free, open-source partition manager for Windows 10 and 11.

Changes are queued as **pending operations** and shown on the disk map first. Nothing is written to a disk until you click **Apply**. That gives you the usual partition-manager features, plus moves that survive a power cut: an interrupted move resumes where it stopped.

> **Back up first.** This app rewrites partition tables and moves raw disk data. It has many safety checks (see [Safety](#safety)), but a failing disk or a bug can still lose data. Try new operations on a practice virtual disk first (**Tools > Create a practice virtual disk**).

## Features

### Partitions
| Feature | Notes |
|---|---|
| Create, delete, format | NTFS, FAT32, exFAT, ReFS. FAT32 **above 32 GB** is supported (Windows' own format refuses it). Delete can also zero the data. |
| Resize / move | Drag the edges or the middle of the partition. Shrink and extend use Windows' resize. Moves left or right copy the data with this app's own resumable engine. |
| Extend into space on the **left** | What Disk Management can't do: the partition moves left, then grows. |
| Merge | Merge unallocated space into a partition (either side), or merge two partitions. In that case the second partition's files go into a folder on the first. |
| Split | Shrinks a partition and creates a new one in the space freed. |
| Allocate free space | Moves free space from one partition to a neighbouring one. |
| Clone partition | Copies a partition into unallocated space on any disk. It can also be made larger. |
| Drive letter, label, hide/unhide, set active (MBR), partition type, serial number | |
| Align partition | Moves a partition to a 1 MB boundary (for SSDs and 4K drives). |
| Convert NTFS ⇄ FAT32 without data loss | FAT→NTFS in place. NTFS→FAT32 by copying the files out and back. |
| Wipe partition | Zeros, random, 3-pass or 7-pass. |
| Check (chkdsk), optimize/TRIM, wipe free space, surface test, speed test, explore, properties | Run immediately; not queued. |

### Disks
| Feature | Notes |
|---|---|
| Migrate Windows to another disk | Copies the EFI, MSR, Windows and recovery partitions to a new SSD or HDD. Windows is read from a Volume Shadow Copy, so it can keep running. Only used space is copied. Windows grows to fill the new disk, and the copy is made bootable. |
| Clone disk | Copies every partition. The copy gets new disk and partition IDs, so both disks can stay connected. If the source holds Windows, the copy is made bootable. |
| Convert MBR ⇄ GPT without data loss | For data disks the app rewrites the partition table itself (it saves a backup of the old one first). The Windows disk is converted with Microsoft's MBR2GPT. |
| Partition recovery | Searches unallocated space for NTFS, FAT32 and exFAT partitions that were deleted, and adds them back. |
| Initialize, delete all partitions, wipe disk, online/offline, read-only | |
| Disk health | Model, firmware, temperature, wear, power-on hours, read/write errors. |
| Surface test | Reads every sector and lists unreadable ones. |
| Practice virtual disks | Create, attach and detach `.vhdx` files to try things safely. |
| Repair Windows boot files | Runs `bcdboot` for the running Windows. |

### Not included (yet)
Bootable rescue media (WinPE), Windows To Go, dynamic disks, primary⇄logical conversion, SSD secure erase, and moving the *running* Windows partition (that needs a reboot into a pre-boot environment). Pull requests are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md).

## Download and run

1. Get `DiskParted.exe` from the Releases page, or build it (below).
2. Run it. It asks for administrator rights; it needs them to read and write disks.
3. Click a disk, partition or unallocated space, then pick an action on the left or right-click it.
4. Check the **Pending operations** list and the map, then click **Apply**.

Run the app from a different drive than the one you are changing (the app refuses otherwise).

## Safety

- **Preview first.** Every operation is checked against a model of the disks, so impossible changes are refused before anything is written. When you click Apply, the app first checks that the disks still match the preview.
- **Resumable moves.** Moves are journaled in `C:\ProgramData\DiskParted\move-journal.json`. Chunks are copied in an order that keeps a resume safe: the journal never trails the real position by more than the shift. If the PC loses power, start the app again and it offers to resume. The unit tests simulate crashes with torn (half-finished) writes in both directions.
- **Verified copies.** Every block that is moved or cloned is read back and compared.
- **Partition table backups.** MBR/GPT conversions save the old table to `C:\ProgramData\DiskParted\layout-backups` first. **Tools > Restore a saved partition table** puts it back.
- **Refuses dangerous targets.** The app never takes these offline: the running Windows partition, the EFI partition it booted from, drives holding a page file, the drive the app runs from, and BitLocker volumes (for moves and clones).
- **Asks before forcing.** If programs have files open on a drive, you choose whether to force it offline.

What it can't protect against: a failing disk, deleting the journal during a move, or bugs. An interrupted move leaves that drive unreadable until it is resumed. Don't format or "repair" it in that state.

## Build

Requires the [.NET 9 SDK](https://dotnet.microsoft.com/download) on Windows.

```powershell
dotnet build -c Release
dotnet run -c Release --project tests\DiskParted.Tests              # unit tests (disk image files, no admin)
dotnet publish src\DiskParted.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist
```

### Testing on virtual disks (admin)

The unit tests never touch a real disk. To test the real write paths, the integration suite creates three throwaway virtual disks and runs every operation on them. It checks file hashes and runs `chkdsk` after each step. It refuses to touch any disk it did not create.

```powershell
# administrator PowerShell
.\scripts\run-vhd-suite.ps1
```

## Project layout

- `src/DiskParted.Core`: everything that touches disks.
  - `Model.cs`, `Operations.cs`: the preview model and every pending operation (checks, preview, execution).
  - `BlockMover.cs`, `MoveEngine.cs`, `MoveJournal.cs`: resumable in-place moves, copy, wipe, surface scan.
  - `DriveLayout.cs`: raw GPT/MBR partition tables via `IOCTL_DISK_*_DRIVE_LAYOUT_EX`.
  - `FileSystems.cs`: NTFS/FAT/exFAT boot sectors and the FAT32 formatter.
  - `Clone.cs`: shadow copies, used-cluster copying, clone disk/partition, migrate OS.
  - `Convert.cs`: MBR⇄GPT, NTFS⇄FAT32, partition recovery.
  - `DiskOps.cs`, `Storage.cs`, `Tools.cs`: Windows Storage cmdlets, the disk inventory, and the immediate tools.
- `src/DiskParted.App`: the WinForms interface.
- `tests/DiskParted.Tests`: unit tests and the virtual-disk integration suite.

## License

[MIT](LICENSE). This software comes with no warranty.
