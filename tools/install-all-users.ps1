# Builds HydraClaude and installs it for every user of this PC (Program Files + machine-wide
# registration), then starts it as the signed-in user. Run from a normal PowerShell window:
#
#   powershell -ExecutionPolicy Bypass -File tools\install-all-users.ps1
#
# It asks for administrator rights once. Do not run it from inside the Claude app (a Claude Code
# terminal): Windows hands that sandbox its own private copy of %LOCALAPPDATA% and HKCU, so the
# build and registration would land where nothing else can see them.

param([switch]$Elevated)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$exe = Join-Path $env:LOCALAPPDATA 'ClaudeProfiles\HydraClaude.exe'

if (-not $Elevated) {
    $p = Start-Process powershell -Verb RunAs -Wait -PassThru -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
    if ($p.ExitCode -ne 0) { Write-Host "Install failed (exit $($p.ExitCode))."; exit $p.ExitCode }
    # Started from here, not from the admin window, so HydraClaude runs with normal rights.
    Start-Process (Join-Path $env:ProgramFiles 'HydraClaude\HydraClaude.exe')
    Write-Host 'HydraClaude installed for all users and started.'
    exit 0
}

try {
    # A running copy locks the exe the build replaces.
    Get-Process HydraClaude -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    & cmd /c "`"$repo\build.cmd`""
    if ($LASTEXITCODE -ne 0) { throw 'build failed' }

    $t = Start-Process $exe -ArgumentList '--selftest' -Wait -PassThru -NoNewWindow
    if ($t.ExitCode -ne 0) { throw 'selftest failed' }

    $i = Start-Process $exe -ArgumentList '--install-machine' -Wait -PassThru
    if ($i.ExitCode -ne 0) { throw '--install-machine failed' }
    exit 0
}
catch {
    Write-Host $_
    Read-Host 'Press Enter to close'
    exit 1
}
