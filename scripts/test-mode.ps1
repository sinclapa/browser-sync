<#
.SYNOPSIS
    Runs BrowserSync in isolation, against throwaway browser profiles. Your real bookmarks,
    database, logs and installed host are not involved.

.DESCRIPTION
    Everything differs from the real setup:
      - host:      port 18787, data in %LOCALAPPDATA%\BrowserSync-Test
      - extension: a generated copy in artifacts\extension-test with its own ID and port. Each
                   host refuses the other's extension, so a mix-up fails instead of syncing.
      - browsers:  separate profiles kept in the same test data folder.

    Don't sign in to the test browser profiles: that would bring your real bookmarks in.

    A new Edge profile may start with a copy of your existing favourites, because Edge imports
    them on first run. They are copies: changing or deleting them there doesn't affect yours.

.PARAMETER Reset
    Start over: deletes the test data folder, profiles included. Close the test browsers first.

.PARAMETER BuildOnly
    Build the test host and extension without starting anything.

.EXAMPLE
    .\scripts\test-mode.ps1
#>
[CmdletBinding()]
param([switch]$Reset, [switch]$BuildOnly)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$testData = Join-Path $env:LOCALAPPDATA 'BrowserSync-Test'
$hostDir = Join-Path $repoRoot 'artifacts\test-host'
$extensionDir = Join-Path $repoRoot 'artifacts\extension-test'
$hostExe = Join-Path $hostDir 'BrowserSync.Host.exe'

# Public half of a key made for the test build only; Chromium derives the extension ID from it.
# HostInstance.TestExtensionId must match.
$testKey = 'MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA1oFUvCs80NuEKjIwJM7dLxvN6n3GIu/+W9d/+zQe5U4l3Gj0BUMybMDVFJDy2f4w+8LiN6rJIL8Y6YBm/DxCFLS1GEKx98gYoOvsmNCVwKqNEnN8S+6xAralAvf9s3+djiORTd69LFxO6pe9IDBZN6qZdsZ4z/MvrOSwSqyoJEDIgSOuxAL+WCFCMeqOtaXxX/CVQYx9rdqVnsZQrEQxgmP3m5Z9HBt7vMDQcWXnOx2YA3MJYoMVAUOHbfBeGp+rq+C1HVkcR/25FIutCN5UPIgWH6wc+cjeKMVs3B1sVMfWcxSaxdeUCCyRxGP4WC18FNiqFySVcpEdr1qEitk6JQIDAQAB'

# Matched by path: the real host has the same process name and must be left alone.
$running = Get-Process -Name 'BrowserSync.Host' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $hostExe }
if ($running) {
    Write-Host '==> Stopping the previous test host' -ForegroundColor Cyan
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 10
}

if ($Reset -and (Test-Path $testData)) {
    Write-Host "==> Deleting $testData" -ForegroundColor Cyan
    Remove-Item $testData -Recurse -Force
}

Write-Host '==> Building the test host' -ForegroundColor Cyan
dotnet build (Join-Path $repoRoot 'src\BrowserSync.Host\BrowserSync.Host.csproj') --output $hostDir --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }

Write-Host '==> Generating the test extension' -ForegroundColor Cyan
if (Test-Path $extensionDir) { Remove-Item $extensionDir -Recurse -Force }
Copy-Item (Join-Path $repoRoot 'extension') $extensionDir -Recurse

$manifestPath = Join-Path $extensionDir 'manifest.json'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
$manifest.name = 'BrowserSync TEST'
$manifest.key = $testKey
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10))

$constantsPath = Join-Path $extensionDir 'src\constants.js'
$constants = [IO.File]::ReadAllText($constantsPath)
$testConstants = $constants.Replace('ws://127.0.0.1:8787/ws', 'ws://127.0.0.1:18787/ws')
# Never hand over a "test" extension that still points at the real host.
if ($testConstants -eq $constants) { throw "Could not change the port in $constantsPath." }
[IO.File]::WriteAllText($constantsPath, $testConstants)

if ($BuildOnly) { return }

Write-Host '==> Starting the test host and browsers' -ForegroundColor Cyan
Start-Process -FilePath $hostExe -ArgumentList '--test-mode' -WorkingDirectory $hostDir

$browsers = @(
    @{ Name = 'chrome'; Paths = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe", "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe" }
    @{ Name = 'edge'; Paths = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe" }
)
foreach ($browser in $browsers) {
    $exe = $browser.Paths | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $exe) { Write-Warning "$($browser.Name) not found"; continue }
    $userData = Join-Path $testData "$($browser.Name)-profile"
    Start-Process -FilePath $exe -ArgumentList "--user-data-dir=`"$userData`"", '--no-first-run', '--no-default-browser-check', '--disable-sync'
}

Write-Host ''
Write-Host 'First time only, in EACH of the two windows that just opened:' -ForegroundColor Yellow
# Browsers ignore these addresses on the command line, so they have to be typed.
Write-Host '  go to chrome://extensions (or edge://extensions), turn on Developer mode, Load unpacked, and choose'
Write-Host "  $extensionDir"
Write-Host '  (after later runs of this script, press the reload icon there instead)'
Write-Host 'Do not sign in to these windows.' -ForegroundColor Yellow
Write-Host 'Edge may show copies of your favourites (it imports them on first run); yours are unaffected.'
Write-Host ''
Write-Host "Test data and logs: $testData"
