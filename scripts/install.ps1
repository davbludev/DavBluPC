<#
.SYNOPSIS
    Publishes DavBluPC (Release, self-contained win-x64) to %LOCALAPPDATA%\DavBluPC\app,
    optionally creates a Start Menu shortcut, enables Windows autostart, and launches DavBluPC.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "DavBluPC\app"),
    [switch]$EnableAutoStart,
    [switch]$Launch,
    [switch]$ShowDashboard,
    [switch]$CreateStartMenuShortcut
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

Write-Host "=== DavBluPC Release Installer ===" -ForegroundColor Cyan
Write-Host "Install directory: $InstallDir"

# Stop any running DavBluPC instance cleanly before overwriting binaries
$running = Get-Process -Name "DavBluPC" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running DavBluPC instance(s)..." -ForegroundColor Yellow
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep -Milliseconds 800
    $stillRunning = Get-Process -Name "DavBluPC" -ErrorAction SilentlyContinue
    if ($stillRunning) {
        $stillRunning | Stop-Process -Force
        Start-Sleep -Milliseconds 400
    }
}

$stagingDir = Join-Path $env:TEMP ("DavBluPC_stage_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

try {
    Write-Host "Publishing DavBluPC (Release, win-x64, self-contained)..." -ForegroundColor Cyan
    dotnet publish (Join-Path $RepoRoot "src\DavBluPC.Overlay\DavBluPC.Overlay.csproj") `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:PublishReadyToRun=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $stagingDir `
        --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for DavBluPC.Overlay" }

    Write-Host "Publishing davblupc-bridge (Release, win-x64, single-file)..." -ForegroundColor Cyan
    $bridgeStaging = Join-Path $stagingDir "bridge_tmp"
    dotnet publish (Join-Path $RepoRoot "src\DavBluPC.StdioBridge\DavBluPC.StdioBridge.csproj") `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $bridgeStaging `
        --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for DavBluPC.StdioBridge" }

    Copy-Item (Join-Path $bridgeStaging "davblupc-bridge.exe") (Join-Path $stagingDir "davblupc-bridge.exe") -Force
    Remove-Item $bridgeStaging -Recurse -Force

    if (Test-Path $InstallDir) {
        Remove-Item $InstallDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item (Join-Path $stagingDir "*") $InstallDir -Recurse -Force
}
finally {
    if (Test-Path $stagingDir) {
        Remove-Item $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$exePath = Join-Path $InstallDir "DavBluPC.exe"
$bridgePath = Join-Path $InstallDir "davblupc-bridge.exe"

if ($CreateStartMenuShortcut) {
    $startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
    $shortcutPath = Join-Path $startMenuDir "DavBluPC.lnk"
    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($shortcutPath)
    $sc.TargetPath = $exePath
    $sc.Arguments = "--show"
    $sc.WorkingDirectory = $InstallDir
    $sc.IconLocation = "$exePath,0"
    $sc.Description = "DavBluPC Desktop Automation MCP Server"
    $sc.Save()
    Write-Host "Start Menu shortcut created: $shortcutPath" -ForegroundColor Green
}

if ($EnableAutoStart) {
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    Set-ItemProperty -Path $runKey -Name "DavBluPC" -Value "`"$exePath`""
    # Clear any Task Manager StartupApproved disable flag if present
    $approvedKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
    if (Test-Path $approvedKey) {
        Remove-ItemProperty -Path $approvedKey -Name "DavBluPC" -ErrorAction SilentlyContinue
    }
    # Persist autoStart=true in config.json (preserving existing settings)
    $configDir = Join-Path $env:LOCALAPPDATA "DavBluPC"
    $configPath = Join-Path $configDir "config.json"
    New-Item -ItemType Directory -Force -Path $configDir | Out-Null
    if (Test-Path $configPath) {
        $cfg = Get-Content $configPath -Raw | ConvertFrom-Json
        $cfg | Add-Member -NotePropertyName "autoStart" -NotePropertyValue $true -Force
        $cfg | ConvertTo-Json -Depth 5 | Set-Content $configPath -Encoding UTF8
    } else {
        @{ host = "127.0.0.1"; port = 17890; autoStart = $true } | ConvertTo-Json | Set-Content $configPath -Encoding UTF8
    }
    Write-Host "Windows autostart enabled -> `"$exePath`"" -ForegroundColor Green
}

if ($Launch) {
    $args = if ($ShowDashboard) { @("--show") } else { @("--minimized") }
    Start-Process -FilePath $exePath -ArgumentList $args -WorkingDirectory $InstallDir
    Write-Host "Launched DavBluPC ($($args -join ' '))" -ForegroundColor Green
}

Write-Host ""
Write-Host "Installed executables:" -ForegroundColor Cyan
Write-Host "  Daemon: $exePath"
Write-Host "  Bridge: $bridgePath"
Write-Host "  MCP URL: http://127.0.0.1:17890/mcp"
