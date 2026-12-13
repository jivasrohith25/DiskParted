# Runs every write operation on throwaway virtual disks and verifies the results.
# Needs an administrator PowerShell. Creates C:\DiskPartedSuite (about 1-2 GB used while running) and removes the disks afterwards.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$log = Join-Path $env:TEMP 'DiskParted-vhd-suite.log'
Start-Transcript -Path $log -Force | Out-Null
try {
    dotnet build (Join-Path $root 'tests\DiskParted.Tests') -c Release | Out-Null
    $exe = Join-Path $root 'tests\DiskParted.Tests\bin\Release\net9.0-windows\DiskParted.Tests.exe'
    & $exe vhd-suite 'C:\DiskPartedSuite'
    "exit code: $LASTEXITCODE"
}
finally { Stop-Transcript | Out-Null; "Log saved to $log" }
