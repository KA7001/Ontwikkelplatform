$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$pidFile = Join-Path $PSScriptRoot 'visma-circle-pids.txt'

function Stop-PoCProcess {
    param(
        [int]$ProcessId
    )

    try {
        Stop-Process -Id $ProcessId -Force -ErrorAction Stop
    }
    catch {
        Write-Host "Process $ProcessId was already stopped or could not be stopped."
    }
}

if (Test-Path $pidFile) {
    $processIds = Get-Content $pidFile | Where-Object { $_ -match '^\d+$' } | ForEach-Object { [int]$_ }
    foreach ($processId in $processIds) {
        Stop-PoCProcess -ProcessId $processId
    }

    Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
    Write-Host 'Stopped PoC services from PID file.'
    return
}

$processes = Get-CimInstance Win32_Process |
    Where-Object {
        $_.Name -eq 'dotnet.exe' -and
        $_.CommandLine -and
        $_.CommandLine -like '*dotnet-poc*'
    }

foreach ($process in $processes) {
    Stop-PoCProcess -ProcessId [int]$process.ProcessId
}

Write-Host 'Stopped PoC services discovered from command lines.'