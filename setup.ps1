<#
.SYNOPSIS
Sets up this repository on Windows 11, then type-checks and runs the tests to show that it works.

.DESCRIPTION
Installs Node.js LTS and pnpm with winget when they are missing (Windows may ask to approve the
Node.js installer). pnpm then switches itself to the version package.json pins and installs the
packages that src/PublicApi/pnpm-lock.yaml pins. Running it again is safe.

From a fresh clone, in any terminal:
    setup.cmd
or, from PowerShell:
    powershell -NoProfile -ExecutionPolicy Bypass -File .\setup.ps1
#>
[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$project = Join-Path $PSScriptRoot 'src\PublicApi'
$minimumNodeMajor = 24

function Write-Step([string]$Message) {
    Write-Host "==> $Message" -ForegroundColor Cyan
}

# winget changes PATH in the registry only; this session would not see a tool it just installed.
function Update-SessionPath {
    $saved = @('Machine', 'User') | ForEach-Object {
        [Environment]::ExpandEnvironmentVariables([string][Environment]::GetEnvironmentVariable('Path', $_))
    }
    $entries = @($env:Path -split ';') + @($saved -split ';')
    $env:Path = ($entries | Where-Object { $_ } | Select-Object -Unique) -join ';'
}

# Judged by exit code alone: Windows PowerShell 5.1 turns a tool's progress output on stderr
# into a terminating error when this script's output is captured.
function Invoke-Logged([scriptblock]$Command) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Command 2>&1 | ForEach-Object { Write-Host "$_" }
    }
    finally {
        $ErrorActionPreference = $saved
    }
    return $LASTEXITCODE
}

function Invoke-Native([string]$Description, [scriptblock]$Command) {
    Write-Step $Description
    $code = Invoke-Logged $Command
    if ($code -ne 0) {
        throw "$Description failed (exit code $code)."
    }
}

# winget's exit code when the package is installed already (APPINSTALLER_CLI_ERROR_PACKAGE_ALREADY_INSTALLED).
$WingetAlreadyInstalled = -1978335135

function Install-Tool([string]$Command, [string]$WingetId) {
    # A tool installed after this terminal opened is on the saved PATH only.
    if (-not (Get-Command $Command -ErrorAction SilentlyContinue)) {
        Update-SessionPath
    }
    if (Get-Command $Command -ErrorAction SilentlyContinue) {
        Write-Step "$Command is installed"
        return
    }
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw "winget is missing. Install 'App Installer' from the Microsoft Store, then run setup again."
    }
    Write-Step "Installing $WingetId with winget"
    # --no-upgrade: a copy that is installed but not on PATH is left as it is.
    $code = Invoke-Logged {
        winget install --id $WingetId --exact --source winget --no-upgrade --accept-package-agreements --accept-source-agreements --disable-interactivity
    }
    Update-SessionPath
    if (Get-Command $Command -ErrorAction SilentlyContinue) {
        return
    }
    if ($code -eq $WingetAlreadyInstalled) {
        throw "$WingetId is installed, but $Command is not on PATH. Open a new terminal and run setup again."
    }
    if ($code -ne 0) {
        throw "Installing $WingetId with winget failed (exit code $code)."
    }
    throw "$Command was installed but this terminal cannot find it. Open a new terminal and run setup again."
}

function Assert-NodeVersion {
    $version = (& node --version).TrimStart('v')
    if ([int]($version -split '\.')[0] -lt $minimumNodeMajor) {
        throw "Node.js $version is older than $minimumNodeMajor. Run 'winget upgrade --id OpenJS.NodeJS.LTS' (or update Node.js the way you installed it), then run setup again."
    }
    Write-Step "Node.js $version"
}

Install-Tool 'node' 'OpenJS.NodeJS.LTS'
Assert-NodeVersion
Install-Tool 'pnpm' 'pnpm.pnpm'

Push-Location $project
try {
    Invoke-Native 'Installing the packages (pnpm install)' { pnpm install --frozen-lockfile }
    if (-not $SkipTests) {
        Invoke-Native 'Type-checking (pnpm build)' { pnpm build }
        Invoke-Native 'Running the tests (pnpm test)' { pnpm test }
    }
}
finally {
    Pop-Location
}

Write-Host ''
Write-Host 'Setup is complete. To start the API:' -ForegroundColor Green
Write-Host '    cd src\PublicApi'
Write-Host '    pnpm start'
Write-Host 'It listens on http://127.0.0.1:5099.'
