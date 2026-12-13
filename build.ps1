<#
.SYNOPSIS
  Builds SPARX GPU Monitor as a self-contained native ARM64 (win-arm64) Release build.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\build.ps1

.NOTES
  Uses dotnet from PATH when it provides a .NET SDK, otherwise the per-user
  SDK at %LOCALAPPDATA%\dotnet-sdk-10 (dotnet-install.sh / .ps1 default).
#>
param(
    [string]$Dotnet,
    [string]$Configuration = 'Release',
    [string]$Output = (Join-Path $PSScriptRoot 'publish')
)

$ErrorActionPreference = 'Stop'

function Test-DotnetSdk([string]$Exe) {
    if (-not $Exe -or -not (Test-Path $Exe)) { return $false }
    try {
        $sdks = & $Exe --list-sdks 2>$null
        return ($LASTEXITCODE -eq 0 -and @($sdks).Count -gt 0)
    } catch { return $false }
}

if (-not $Dotnet) {
    $candidates = @(
        (Get-Command dotnet -ErrorAction SilentlyContinue).Source,
        (Join-Path $env:LOCALAPPDATA 'dotnet-sdk-10\dotnet.exe')
    ) | Where-Object { $_ }
    $Dotnet = $candidates | Where-Object { Test-DotnetSdk $_ } | Select-Object -First 1
    if (-not $Dotnet) {
        Write-Error 'No .NET SDK found. Install the .NET 10 SDK (ARM64) or pass -Dotnet <path>.'
        exit 1
    }
}

Write-Host "Using SDK: $Dotnet"
& $Dotnet --version

& $Dotnet publish $PSScriptRoot -c $Configuration -r win-arm64 --self-contained true -o $Output
if ($LASTEXITCODE -ne 0) {
    Write-Error "publish failed (exit $LASTEXITCODE)"
    exit $LASTEXITCODE
}

Write-Host ''
Write-Host "Published: $Output\SPARX-GPU-Monitor.exe"
