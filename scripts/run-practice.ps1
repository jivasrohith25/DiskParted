# Legacy practice run (version 1): moves the "Practice" partition on a virtual disk left. Needs an administrator PowerShell.
# For the full test of every operation, use run-vhd-suite.ps1 instead.
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'DiskParted-practice.log'
Start-Transcript -Path $log -Force | Out-Null
try {
    $here = Split-Path -Parent $MyInvocation.MyCommand.Path
    $exe = Join-Path $here '..\tests\DiskParted.Tests\bin\Release\net9.0-windows\DiskParted.Tests.exe'
    & (Join-Path $here 'practice-on-vhd.ps1')
    '--- moving ---'
    & $exe vhd-move 'C:\DiskPartedTest\practice.vhdx'
    "mover exit code: $LASTEXITCODE"
    '--- verifying ---'
    & (Join-Path $here 'practice-on-vhd.ps1') -Verify
}
catch { "ERROR: $_" }
finally { Stop-Transcript | Out-Null }
