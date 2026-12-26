# Install displacer_llama on the game PC (must run elevated, e.g. via the
# elevated SSH session, or from an Administrator PowerShell).
#
# Creates a scheduled task triggered AT SYSTEM BOOT, running as SYSTEM
# (LocalSystem), highest privilege. It therefore:
#   - starts before any user logon (no unlock needed),
#   - has a high-integrity token, so WMI Win32_ProcessStartTrace works,
#   - sees process starts in every session, including the interactive desktop.
# The daemon itself is headless (no console, no tray, no scans).
param(
    [string]$InstallDir = "C:\ProgramData\displacer_llama",
    [string]$TaskName = "displacer_llama",
    # Disable hibernation + hybrid sleep (sleep becomes pure S3 standby:
    # no hiberfil.sys RAM/GPU dump to the SSD, fast sleep). The daemon
    # still kills llama-server before any suspend, so this is belt-and-
    # braces. Re-enable any time with: powercfg /hibernate on
    [bool]$DisableHibernate = $true
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (Test-Path "$here\publish\displacer_llama.exe") {
    $exeSrc = "$here\publish\displacer_llama.exe"
} elseif (Test-Path "$here\displacer_llama.exe") {
    $exeSrc = "$here\displacer_llama.exe"   # already deployed next to this script
} else {
    throw "displacer_llama.exe not found next to this script (or in publish\) - run 'dotnet publish -c Release -o publish' first."
}
New-Item -ItemType Directory -Force $InstallDir | Out-Null
$dstExe = Join-Path $InstallDir 'displacer_llama.exe'
if ($exeSrc -ne $dstExe) { Copy-Item $exeSrc $dstExe -Force }
foreach ($f in 'displacer.txt', 'llama.txt', 'games.txt') {
    $dst = Join-Path $InstallDir $f
    if (-not (Test-Path $dst)) { Copy-Item (Join-Path $here $f) $dst }  # never clobber local edits
}
# Add newly introduced settings to an existing config without overwriting
# the user's values. This keeps upgrades safe on the remote PC.
function Ensure-DisplacerSetting {
    param([string]$Path, [string]$Name, [string]$Value)
    if (-not (Test-Path $Path)) { return }
    $lines = Get-Content $Path
    $matches = @($lines | Where-Object { $_ -match "^\s*$Name\s*=" })
    if ($matches.Count -eq 0) { Add-Content -Path $Path -Value "$Name = $Value" }
}
$configPath = Join-Path $InstallDir 'displacer.txt'
Ensure-DisplacerSetting $configPath 'startup_delay_seconds' '15'
Ensure-DisplacerSetting $configPath 'log_llama_output' 'true'
Ensure-DisplacerSetting $configPath 'kill_on_suspend' 'true'
Ensure-DisplacerSetting $configPath 'kill_on_shutdown' 'true'
# Let the normal user edit games.txt / llama.txt / displacer.txt.
try { & icacls $InstallDir /grant "Users:(OI)(CI)M" >$null 2>&1 } catch { }
if ($DisableHibernate) {
    # Hybrid sleep (on by default on this PC) writes RAM + GPU state to
    # hiberfil.sys on every sleep - slow, and wears the SSD. Turning it
    # off makes sleep pure standby (S3, RAM stays powered, zero disk
    # writes). powercfg /hibernate off removes hiberfil.sys entirely.
    try { & powercfg /hibernate off >$null 2>&1 } catch { }
    # Sleep subgroup GUID 238c9fa8-0aad-41ed-83f4-97be242c8f20;
    # Allow hybrid sleep 94ac6d29-73ce-41a6-809f-6363ba21b47e (AC+DC off);
    # Hibernate after 9d7815a6-7ee4-497e-8888-515a05f02364 (0 = never).
    try { & powercfg /setacvalueindex SCHEME_CURRENT 238c9fa8-0aad-41ed-83f4-97be242c8f20 94ac6d29-73ce-41a6-809f-6363ba21b47e 0 >$null 2>&1 } catch { }
    try { & powercfg /setdcvalueindex SCHEME_CURRENT 238c9fa8-0aad-41ed-83f4-97be242c8f20 94ac6d29-73ce-41a6-809f-6363ba21b47e 0 >$null 2>&1 } catch { }
    try { & powercfg /setacvalueindex SCHEME_CURRENT 238c9fa8-0aad-41ed-83f4-97be242c8f20 9d7815a6-7ee4-497e-8888-515a05f02364 0 >$null 2>&1 } catch { }
    try { & powercfg /setdcvalueindex SCHEME_CURRENT 238c9fa8-0aad-41ed-83f4-97be242c8f20 9d7815a6-7ee4-497e-8888-515a05f02364 0 >$null 2>&1 } catch { }
    Write-Host "Hibernation disabled, hybrid sleep off: sleep is now pure standby (no hiberfil.sys writes)."
}
try { & schtasks /Delete /TN $TaskName /F >$null 2>&1 } catch { }  # may not exist yet
schtasks /Create /TN $TaskName `
    /TR "`"$dstExe`"" `
    /SC ONSTART /RL HIGHEST /RU SYSTEM /F
Write-Host "Installed to $InstallDir"
Write-Host "Scheduled task '$TaskName': at system boot, run as SYSTEM, highest."
Write-Host "Edit $InstallDir\games.txt to add your own games; $InstallDir\llama.txt to change the model/arguments."
Write-Host "NOTE: llama.txt must use ABSOLUTE paths - as SYSTEM, %USERPROFILE% is the system profile, not Alan's."
Write-Host "NOTE: the daemon kills llama-server before suspend/shutdown and relaunches on resume."
