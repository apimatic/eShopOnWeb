<#
.SYNOPSIS
Sets up this repository on Windows 11, then runs the tests to show that it works.

.DESCRIPTION
Installs uv with winget when it is missing. uv then installs the Python version that
src/PublicApi/.python-version names and the packages that src/PublicApi/uv.lock pins.
Running it again is safe.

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
function Invoke-Native([string]$Description, [scriptblock]$Command) {
    Write-Step $Description
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Command 2>&1 | ForEach-Object { Write-Host "$_" }
    }
    finally {
        $ErrorActionPreference = $saved
    }
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed (exit code $LASTEXITCODE)."
    }
}

function Install-Tool([string]$Command, [string]$WingetId) {
    if (Get-Command $Command -ErrorAction SilentlyContinue) {
        Write-Step "$Command is installed"
        return
    }
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw "winget is missing. Install 'App Installer' from the Microsoft Store, then run setup again."
    }
    Invoke-Native "Installing $WingetId with winget" {
        winget install --id $WingetId --exact --source winget --accept-package-agreements --accept-source-agreements --disable-interactivity
    }
    Update-SessionPath
    if (-not (Get-Command $Command -ErrorAction SilentlyContinue)) {
        throw "$Command was installed but this terminal cannot find it. Open a new terminal and run setup again."
    }
}

Install-Tool 'uv' 'astral-sh.uv'

Push-Location $project
try {
    Invoke-Native 'Installing Python and the packages (uv sync)' { uv sync }
    if (-not $SkipTests) {
        Invoke-Native 'Running the tests (uv run pytest)' { uv run pytest -q }
    }
}
finally {
    Pop-Location
}

Write-Host ''
Write-Host 'Setup is complete. To start the API:' -ForegroundColor Green
Write-Host '    cd src\PublicApi'
Write-Host '    uv run python -m public_api'
Write-Host 'It listens on http://127.0.0.1:5099; its documentation is at http://127.0.0.1:5099/docs.'
