$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnetCommand) {
  throw "dotnet is not available on PATH. Install the .NET SDK first: https://dotnet.microsoft.com/download"
}

$dotnet = $dotnetCommand.Source
$env:VISMA_CIRCLE_DATA_DIR = Join-Path $root 'data'
$env:VISMA_CIRCLE_DATABASE_PATH = Join-Path $env:VISMA_CIRCLE_DATA_DIR 'visma_circle.db'
$env:VISMA_CIRCLE_OUTPUT_DIR = Join-Path $env:VISMA_CIRCLE_DATA_DIR 'output'

$localSettings = Join-Path $root 'config\local-settings.ps1'
if (Test-Path $localSettings) {
  . $localSettings
}

$pidFile = Join-Path $PSScriptRoot 'visma-circle-pids.txt'
$processIds = New-Object System.Collections.Generic.List[int]
$targetFramework = 'net10.0'
$services = @(
  'VismaCircle.Orchestrator',
  'VismaCircle.DesignService',
  'VismaCircle.PlannerAgent',
  'VismaCircle.CoderAgent',
  'VismaCircle.TesterAgent',
  'VismaCircle.DebugAgent',
  'VismaCircle.Ui'
)

foreach ($service in $services) {
  $dll = Join-Path $root "src\$service\bin\Debug\$targetFramework\$service.dll"
  if (-not (Test-Path $dll)) {
    throw "Missing $dll. Run: & '$dotnet' build VismaCircle.PoC.sln"
  }

  $process = Start-Process `
    -FilePath $dotnet `
    -ArgumentList @("`"$dll`"") `
    -WorkingDirectory $root `
    -WindowStyle Hidden `
    -PassThru
  $processIds.Add($process.Id) | Out-Null
}

Set-Content -Path $pidFile -Value ($processIds -join [Environment]::NewLine)
Write-Host 'All services started.'
Write-Host 'Open: http://127.0.0.1:8080'
if ($env:VISMA_CIRCLE_GIT_REMOTE_URL) {
  Write-Host "GitHub remote: $env:VISMA_CIRCLE_GIT_REMOTE_URL"
  Write-Host "Git branch: $env:VISMA_CIRCLE_GIT_BRANCH"
}
else {
  Write-Host 'GitHub remote: not configured. Set config/local-settings.ps1 to push generated output.'
}
Write-Host 'Keep this PowerShell window open while using the PoC.'
Read-Host 'Press Enter here to stop all services'

foreach ($processId in $processIds) {
  try {
    Stop-Process -Id $processId -Force -ErrorAction Stop
  }
  catch {
    Write-Host "Process $processId was already stopped or could not be stopped."
  }
}

Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
Write-Host 'Stopped all services.'
