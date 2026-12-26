# Requires elevated PowerShell (Administrator).
# Registers a hidden boot-time task for the executable in the publish directory.
param(
    [string]$TaskName = "TitleProxy",
    [string]$ExePath = "C:\Users\tmxn\source\repos\title-proxy\publish\title-proxy.exe"
)
$ErrorActionPreference = "Stop"

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from elevated PowerShell (Administrator)."
}
if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Published executable not found: $ExePath"
}

# Keep output in a readable log if Task Scheduler rejects the registration.
$logPath = Join-Path $PSScriptRoot "task-register.log"
$quotedExePath = '"' + $ExePath + '"'
$output = & schtasks /Create /TN $TaskName `
    /TR $quotedExePath `
    /SC ONSTART /RL HIGHEST /RU SYSTEM /F 2>&1
$exitCode = $LASTEXITCODE
$output | Out-File -LiteralPath $logPath -Encoding utf8
if ($exitCode -ne 0) {
    throw "schtasks failed with exit code $exitCode. See $logPath"
}

Write-Host "Scheduled task '$TaskName': at system boot, run as SYSTEM, highest privilege, no console."
Write-Host "Executable: $ExePath"
Write-Host "Start it now with: Start-ScheduledTask -TaskName '$TaskName'"
