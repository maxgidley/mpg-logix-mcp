<#
.SYNOPSIS
    Builds mpg-logix-mcp on this PC and registers it with Claude Code.

.DESCRIPTION
    1. Checks .NET 10, Studio 5000 Logix Designer and the Logix Designer SDK (its service and client package).
    2. Builds the server against this PC's own SDK client package (never one copied from elsewhere).
    3. Publishes it to -InstallDir (default %LOCALAPPDATA%\mpg-logix-mcp\server).
    4. Registers it with Claude Code for your user (unless -SkipRegister), and prints the
       Claude Desktop setting to paste.

    Run it again after pulling changes: it rebuilds and re-registers. Close Claude first, so the
    running server does not lock its files.

.EXAMPLE
    .\install.ps1
.EXAMPLE
    .\install.ps1 -EnableLiveWrites -EnableDownload
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'mpg-logix-mcp\server'),
    [string]$Name = 'mpg-logix',
    [switch]$EnableLiveWrites,
    [switch]$EnableDownload,
    [switch]$SkipApprovalPrompt,
    [switch]$SkipRegister,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$sdkFolder = 'C:\Users\Public\Documents\Studio 5000\Logix Designer SDK\dotnet'
$problems = @()

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Ok($text) { Write-Host "   OK  $text" -ForegroundColor Green }
function Bad($text) { Write-Host "   !!  $text" -ForegroundColor Red; $script:problems += $text }

Step 'Checking this PC'
$sdks = & dotnet --list-sdks 2>$null
if ($sdks -match '^10\.') { Ok ".NET 10 SDK" } else { Bad ".NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0" }

$logix = Get-ChildItem 'C:\Program Files (x86)\Rockwell Software\Studio 5000\Logix Designer\ENU' -Directory -ErrorAction SilentlyContinue |
    Where-Object Name -match '^v(\d+)$' | ForEach-Object { [int]$Matches[1] } | Sort-Object
$usable = @($logix | Where-Object { $_ -ge 31 })
if ($usable.Count -gt 0) { Ok "Logix Designer versions: $($logix -join ', ') (the SDK uses v31 and later)" }
else { Bad "No Logix Designer v31 or later found. Install a licensed Studio 5000 Logix Designer." }

$service = Get-Service LdSdkService -ErrorAction SilentlyContinue
if (-not $service) { Bad "The Logix Designer SDK service (LdSdkService) is not installed. Install the Logix Designer SDK." }
elseif ($service.Status -ne 'Running') { Bad "LdSdkService is $($service.Status). Start it (Services, or: Start-Service LdSdkService as administrator)." }
else { Ok "LdSdkService is running" }

$package = Get-ChildItem $sdkFolder -Filter 'RockwellAutomation.LogixDesigner.CSClient.*.nupkg' -ErrorAction SilentlyContinue |
    Sort-Object { [version]($_.BaseName -replace '^RockwellAutomation\.LogixDesigner\.CSClient\.', '') } | Select-Object -Last 1
if ($package) {
    $sdkVersion = $package.BaseName -replace '^RockwellAutomation\.LogixDesigner\.CSClient\.', ''
    Ok "SDK client package $sdkVersion"
} else { Bad "No RockwellAutomation.LogixDesigner.CSClient package in $sdkFolder. Install the Logix Designer SDK." }

if (Test-Path 'HKLM:\SOFTWARE\WOW6432Node\Rockwell Software\FactoryTalk Logix Echo') { Ok "FactoryTalk Logix Echo (for online testing)" }
else { Write-Host "   --  FactoryTalk Logix Echo not found: online work needs it (or a real controller)." -ForegroundColor Yellow }

if ($problems.Count -gt 0) {
    Write-Host "`nFix the problems above, then run install.ps1 again." -ForegroundColor Red
    exit 1
}

Step "Building against SDK client $sdkVersion"
if (-not $SkipTests) {
    & dotnet test (Join-Path $repo 'MpgLogixMcp.slnx') -c Release -p:RockwellSdkVersion=$sdkVersion --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "The tests failed; nothing was installed." -ForegroundColor Red; exit 1 }
    Ok 'Tests passed'
}
$running = Get-Process mpg-logix-mcp -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$InstallDir*" }
if ($running) {
    Write-Host "The server is running from $InstallDir (Claude is open). Close Claude and run install.ps1 again." -ForegroundColor Red
    exit 1
}
& dotnet publish (Join-Path $repo 'src\MpgLogix.Server\MpgLogix.Server.csproj') -c Release -o $InstallDir -p:RockwellSdkVersion=$sdkVersion --nologo -v q
if ($LASTEXITCODE -ne 0) { Write-Host "The build failed; see above." -ForegroundColor Red; exit 1 }
$exe = Join-Path $InstallDir 'mpg-logix-mcp.exe'
Ok "Installed to $exe"

$envArgs = @()
$envJson = @()
if ($EnableLiveWrites) { $envArgs += @('-e', 'MPG_LOGIX_ENABLE_LIVE_WRITES=1'); $envJson += '"MPG_LOGIX_ENABLE_LIVE_WRITES": "1"' }
if ($EnableDownload) { $envArgs += @('-e', 'MPG_LOGIX_ENABLE_DOWNLOAD=1'); $envJson += '"MPG_LOGIX_ENABLE_DOWNLOAD": "1"' }
if ($SkipApprovalPrompt) { $envArgs += @('-e', 'MPG_LOGIX_SKIP_APPROVAL_PROMPT=1'); $envJson += '"MPG_LOGIX_SKIP_APPROVAL_PROMPT": "1"' }

if (-not $SkipRegister) {
    Step 'Registering with Claude Code'
    if (Get-Command claude -ErrorAction SilentlyContinue) {
        & claude mcp remove $Name --scope user 2>$null | Out-Null
        & claude mcp add $Name --scope user @envArgs -- $exe
        if ($LASTEXITCODE -eq 0) { Ok "Registered as '$Name' for your user" }
        else { Write-Host "   !!  claude mcp add failed; register it by hand (see README)." -ForegroundColor Red }
    } else {
        Write-Host "   --  Claude Code (claude) is not on PATH; skipped. See README to register by hand." -ForegroundColor Yellow
    }
}

Step 'Claude Desktop'
$exeJson = $exe -replace '\\', '\\'
$envBlock = if ($envJson.Count) { ",`n      `"env`": { $($envJson -join ', ') }" } else { '' }
Write-Host "To use it in Claude Desktop, add this under `"mcpServers`" in claude_desktop_config.json:"
Write-Host @"
    "$Name": {
      "command": "$exeJson"$envBlock
    }
"@

Write-Host "`nDone. Restart Claude, then ask it to run logix_status." -ForegroundColor Green
