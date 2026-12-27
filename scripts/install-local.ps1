<#
.SYNOPSIS
    Publishes Navigator to %LocalAppData%\Navigator\app\ and creates clickable Desktop & Start Menu shortcuts.
.EXAMPLE
    .\scripts\install-local.ps1
    .\scripts\install-local.ps1 -Verify
    .\scripts\install-local.ps1 -SkipDesktopShortcut
    .\scripts\install-local.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [switch]$SkipDesktopShortcut,
    [switch]$Verify,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projectFile = Join-Path $repoRoot 'SkydiveWin\SkydiveWin.csproj'
$installDir = Join-Path $env:LOCALAPPDATA 'Navigator\app'
$exePath = Join-Path $installDir 'Navigator.exe'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Navigator.lnk'
$startMenuShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Navigator.lnk'

function Stop-InstalledNavigator {
    $running = Get-Process -Name 'Navigator' -ErrorAction SilentlyContinue
    foreach ($proc in $running) {
        try {
            if ($proc.Path -and $proc.Path.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase)) {
                Write-Host "Stopping running Navigator (PID $($proc.Id))..."
                $proc.CloseMainWindow() | Out-Null
                if (-not $proc.WaitForExit(3000)) {
                    $proc.Kill()
                }
            }
        }
        catch {
            # Ignore process access or exit races.
        }
    }
}

if ($Uninstall) {
    Stop-InstalledNavigator
    foreach ($lnk in @($desktopShortcut, $startMenuShortcut)) {
        if (Test-Path $lnk) {
            Remove-Item -Force $lnk
            Write-Host "Removed shortcut: $lnk"
        }
    }
    if (Test-Path $installDir) {
        Remove-Item -Recurse -Force $installDir
        Write-Host "Removed install directory: $installDir"
    }
    Write-Host 'Navigator uninstalled.'
    exit 0
}

Stop-InstalledNavigator

Write-Host "Publishing Navigator (Release, win-x64) to $installDir ..."
New-Item -ItemType Directory -Force -Path $installDir | Out-Null

dotnet publish $projectFile -c Release -r win-x64 --no-self-contained -o $installDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path $exePath)) {
    throw "Published binary not found at $exePath"
}

# Use repo root as working directory when a repo-local .env file exists so ANTHROPIC_API_KEY resolves seamlessly.
$workingDir = if (Test-Path (Join-Path $repoRoot '.env')) { $repoRoot } else { $installDir }

$wsh = New-Object -ComObject WScript.Shell

function New-AppShortcut([string]$ShortcutPath) {
    $parent = Split-Path -Parent $ShortcutPath
    if (-not (Test-Path $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $sc = $wsh.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $exePath
    $sc.WorkingDirectory = $workingDir
    $sc.IconLocation = "$exePath,0"
    $sc.Description = 'Navigator Desktop Agent'
    $sc.Save()
    Write-Host "Created shortcut: $ShortcutPath"
}

New-AppShortcut $startMenuShortcut
if (-not $SkipDesktopShortcut) {
    New-AppShortcut $desktopShortcut
}

Write-Host ''
Write-Host "Installed Navigator to: $exePath"
Write-Host "Working directory:      $workingDir"

if ($Verify) {
    Write-Host 'Running post-install --verify-overlay self-check...'
    $verifyOut = Join-Path ([System.IO.Path]::GetTempPath()) 'navigator-install-verify.txt'
    Remove-Item $verifyOut -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath $exePath -ArgumentList '--verify-overlay', '--verify-out', $verifyOut -Wait -PassThru
    if (Test-Path $verifyOut) {
        Get-Content $verifyOut | Select-String -Pattern 'AllPassed|LiveWebView2'
        Remove-Item $verifyOut -ErrorAction SilentlyContinue
    }
    if ($proc.ExitCode -ne 0) {
        throw "Installed binary verification failed with exit code $($proc.ExitCode)"
    }
}

Write-Host 'You can now launch Navigator from your Desktop or Start Menu.'
