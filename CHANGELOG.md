# Changelog

## 2.0.0

Renamed from "Partition Mover" to **DiskParted**. Data in `C:\ProgramData\PartitionMover` (move journal, partition-table backups) moves to `C:\ProgramData\DiskParted` on first run.

New interface: icon toolbar, a summary card for the selection, grouped sidebar actions (usable from the keyboard and screen readers), a partition table with usage bars, disk cards with hover details, numbered pending changes, and a log that stays hidden until needed.

Turned the single-purpose "add space on the left" tool into a full partition manager.

- Pending-operations workflow with a live preview, Undo, Discard and Apply.
- New main window: all disks on one map, partition list, action panel, context menus, log.
- Partitions: create, delete (optionally wiping), format (including FAT32 over 32 GB), resize, and move left **and right**
  (resumable). Also merge, split, allocate free space, clone, align, wipe, and convert NTFS ⇄ FAT32.
  Settings: drive letter, label, hide/unhide, active flag, type and serial number.
- Disks: migrate Windows, clone disk, MBR ⇄ GPT without data loss, partition recovery, initialize, delete all, wipe,
  online/offline, read-only, health, surface test.
- Tools: chkdsk, optimize/TRIM, wipe free space, speed test, practice virtual disks, boot-file repair, partition-table restore.
- MBR disks, FAT32 and exFAT are now supported for moves.
- Integration test suite on throwaway virtual disks.

## 1.0.0

- Add unallocated space on the left of an NTFS partition on a GPT disk (resumable move), and extend into space on the right.
