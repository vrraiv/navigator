<#
.SYNOPSIS
    Publishes Navigator to %LocalAppData%\Navigator\app\ and creates clickable Desktop & Start Menu shortcuts.
.DESCRIPTION
    The published app is self-contained: it carries its own .NET runtime, so it starts the same way on every device
    regardless of which .NET runtimes are installed or where. Only building needs an SDK (.NET 8 or later).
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

$minSdkMajor = 8
$verifyTimeoutSeconds = 90
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projectFile = Join-Path $repoRoot 'SkydiveWin\SkydiveWin.csproj'
$installDir = Join-Path $env:LOCALAPPDATA 'Navigator\app'
$stagingDir = "$installDir.staging"
$previousDir = "$installDir.previous"
$exePath = Join-Path $installDir 'Navigator.exe'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Navigator.lnk'
$startMenuShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Navigator.lnk'

function Stop-InstalledNavigator {
    $running = Get-Process -Name 'Navigator' -ErrorAction SilentlyContinue
    foreach ($proc in $running) {
        try {
            if ($proc.Path -and $proc.Path.StartsWith("$installDir\", [StringComparison]::OrdinalIgnoreCase)) {
                Write-Host "Stopping running Navigator (PID $($proc.Id))..."
                $proc.CloseMainWindow() | Out-Null
                if (-not $proc.WaitForExit(3000)) {
                    $proc.Kill()
                    $proc.WaitForExit(3000) | Out-Null
                }
            }
        }
        catch {
            # Ignore process access or exit races.
        }
    }
}

# The dotnet on PATH may be a runtime-only host while the SDK lives in the per-user location, so check each for an SDK.
function Find-DotnetSdk {
    $candidates = @()
    $onPath = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($onPath) { $candidates += $onPath.Source }
    $candidates += Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
    $candidates += Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'

    foreach ($candidate in ($candidates | Select-Object -Unique)) {
        if (-not (Test-Path $candidate)) { continue }
        foreach ($line in @(& $candidate --list-sdks)) {
            if ($line -match '^(\d+)\.' -and [int]$Matches[1] -ge $minSdkMajor) {
                return $candidate
            }
        }
    }

    throw "No .NET SDK $minSdkMajor or later found. Checked: $($candidates -join '; '). Install one from https://dotnet.microsoft.com/download/dotnet/8.0"
}

function Remove-DirectoryIfPresent([string]$Path) {
    if (Test-Path $Path) {
        Remove-Item -Recurse -Force $Path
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
    Remove-DirectoryIfPresent $stagingDir
    Remove-DirectoryIfPresent $previousDir
    if (Test-Path $installDir) {
        Remove-Item -Recurse -Force $installDir
        Write-Host "Removed install directory: $installDir"
    }
    Write-Host 'Navigator uninstalled.'
    exit 0
}

$dotnet = Find-DotnetSdk
Write-Host "Using .NET SDK host: $dotnet"

# An interrupted swap leaves the only install in $previousDir. Restore it before starting again.
if ((Test-Path $previousDir) -and -not (Test-Path $installDir)) {
    Move-Item $previousDir $installDir
}

# Publish to a clean staging folder first, so a failed build leaves the current install untouched and no stale files remain.
Remove-DirectoryIfPresent $stagingDir
Write-Host "Publishing Navigator (Release, win-x64, self-contained) ..."
& $dotnet publish $projectFile -c Release -r win-x64 --self-contained true -o $stagingDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

foreach ($required in @('Navigator.exe', 'coreclr.dll', 'hostfxr.dll', 'wpfgfx_cor3.dll')) {
    if (-not (Test-Path (Join-Path $stagingDir $required))) {
        throw "Published output is incomplete: $required not found in $stagingDir"
    }
}

Stop-InstalledNavigator
Remove-DirectoryIfPresent $previousDir
if (Test-Path $installDir) {
    # Navigator reads .env from, and can write logs to, its own folder. Carry both over to the new install.
    foreach ($keep in @('.env', 'logs')) {
        $source = Join-Path $installDir $keep
        if (Test-Path $source) {
            Copy-Item $source $stagingDir -Recurse -Force
        }
    }
    Move-Item $installDir $previousDir
}
try {
    Move-Item $stagingDir $installDir
}
catch {
    if ((Test-Path $previousDir) -and -not (Test-Path $installDir)) {
        Move-Item $previousDir $installDir
    }
    throw
}
Remove-DirectoryIfPresent $previousDir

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
    $verifyOut = Join-Path ([System.IO.Path]::GetTempPath()) "navigator-install-verify-$PID.txt"
    Remove-Item $verifyOut -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath $exePath -ArgumentList '--verify-overlay', '--verify-out', "`"$verifyOut`"" -PassThru
    $null = $proc.Handle # Keeps ExitCode readable after exit in Windows PowerShell 5.1.
    if (-not $proc.WaitForExit($verifyTimeoutSeconds * 1000)) {
        $proc.Kill()
        throw "Installed binary verification did not finish within $verifyTimeoutSeconds seconds"
    }
    $report = @(if (Test-Path $verifyOut) { Get-Content $verifyOut })
    Remove-Item $verifyOut -ErrorAction SilentlyContinue
    if ($proc.ExitCode -ne 0) {
        $report | Write-Host
        throw "Installed binary verification failed with exit code $($proc.ExitCode)"
    }
    $report | Select-String -Pattern 'AllPassed|LiveWebView2' | ForEach-Object { Write-Host $_.Line }
    if ($report -match '=Skipped') {
        Write-Warning 'Some checks were skipped. Sign in with the display active and run -Verify again for a full check.'
    }
}

Write-Host 'You can now launch Navigator from your Desktop or Start Menu.'
