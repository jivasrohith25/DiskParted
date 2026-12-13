<#
Practice run on a throwaway virtual disk before touching a real drive.
Run in an administrator PowerShell window.

  .\practice-on-vhd.ps1            # create a 2 GB virtual disk with: [gap 400 MB][NTFS "Practice" 1000 MB + test files]
  (now use DiskParted on the "Msft Virtual Disk": click the unallocated space left of Practice, then "Add to Practice", then Apply)
  .\practice-on-vhd.ps1 -Verify    # check every test file is intact and the partition grew
  .\practice-on-vhd.ps1 -Cleanup   # detach and delete the virtual disk
#>
param([switch]$Verify, [switch]$Cleanup)
$ErrorActionPreference = 'Stop'
$dir = 'C:\DiskPartedTest'
$vhd = Join-Path $dir 'practice.vhdx'
$hashFile = Join-Path $dir 'hashes.json'

function Get-PracticePartition {
    $disk = Get-DiskImage -ImagePath $vhd | Get-Disk
    Get-Partition -DiskNumber $disk.Number | Where-Object { (Get-Volume -Partition $_ -ErrorAction SilentlyContinue).FileSystemLabel -eq 'Practice' }
}

if ($Cleanup) {
    Dismount-DiskImage -ImagePath $vhd -ErrorAction SilentlyContinue | Out-Null
    Remove-Item $dir -Recurse -Force
    'Removed.'
    return
}

if ($Verify) {
    $p = Get-PracticePartition
    if (-not $p) { throw 'Practice partition not found or not readable. If a move is unfinished, resume it in DiskParted.' }
    $root = "$($p.DriveLetter):\"
    $expected = Get-Content $hashFile | ConvertFrom-Json
    $bad = 0
    foreach ($e in $expected) {
        $h = (Get-FileHash (Join-Path $root $e.Name) -Algorithm SHA256).Hash
        if ($h -ne $e.Hash) { "MISMATCH $($e.Name)"; $bad++ }
    }
    "Partition offset {0:N0}, size {1:N1} MB" -f $p.Offset, ($p.Size / 1MB)
    if ($bad) { "$bad file(s) damaged." } else { "All $($expected.Count) files intact." }
    & chkdsk "$($p.DriveLetter):" | Select-Object -Last 6
    return
}

New-Item -ItemType Directory -Force $dir | Out-Null
if (Test-Path $vhd) { throw "$vhd exists. Run with -Cleanup first." }
"create vdisk file=`"$vhd`" maximum=2048 type=expandable`nselect vdisk file=`"$vhd`"`nattach vdisk" | diskpart | Out-Null
Start-Sleep 2
$disk = Get-DiskImage -ImagePath $vhd | Get-Disk
Initialize-Disk -Number $disk.Number -PartitionStyle GPT
$placeholder = New-Partition -DiskNumber $disk.Number -Size 400MB
$p = New-Partition -DiskNumber $disk.Number -Size 1000MB -AssignDriveLetter
Format-Volume -Partition $p -FileSystem NTFS -NewFileSystemLabel Practice -Confirm:$false | Out-Null
Remove-Partition -DiskNumber $disk.Number -PartitionNumber $placeholder.PartitionNumber -Confirm:$false

$root = "$((Get-Partition -DiskNumber $disk.Number -PartitionNumber $p.PartitionNumber).DriveLetter):\"
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
$hashes = foreach ($i in 1..20) {
    $bytes = New-Object byte[] (Get-Random -Minimum 1MB -Maximum 40MB)
    $rng.GetBytes($bytes)
    $name = "test$i.bin"
    [IO.File]::WriteAllBytes((Join-Path $root $name), $bytes)
    [pscustomobject]@{ Name = $name; Hash = (Get-FileHash (Join-Path $root $name) -Algorithm SHA256).Hash }
}
$hashes | ConvertTo-Json | Set-Content $hashFile
"Practice disk ready: disk $($disk.Number), volume $root with $($hashes.Count) test files, unallocated gap on its left."
"Now open DiskParted, click the unallocated space left of 'Practice' on the virtual disk, choose 'Add to Practice', then Apply."
