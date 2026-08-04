<#
    Builds and runs the AppDomain replacement sample: a parent process that creates child
    application domains, each backed by its own child process, and asserts what it gets back.

    Usage:  pwsh -File samples/run-appdomain-sample.ps1 [-Configuration Release] [-Framework net8.0,net10.0]
    Exit code 0 means every check passed. Every requested framework must pass.
#>
param(
    [string]$Configuration = 'Release',
    [string[]]$Framework = @('net8.0', 'net10.0')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "building..."
dotnet build (Join-Path $root 'Sample.AppDomain\Sample.AppDomain.csproj') -c $Configuration --nologo -v q | Out-Null

# The sample needs the domain host staged where HostLocator looks for it: alongside the sample's own
# output, or under tools/<tfm> there. Building the host separately is what the test project does, and
# for the same reason — it is launched, never referenced. The host must be the build for the same
# framework as the sample: a child on an older runtime cannot load the parent's assemblies at all.
$hostProject = Join-Path $root '..\Net4x.AppDomain.Host\Net4x.AppDomain.Host.csproj'
dotnet build $hostProject -c $Configuration --nologo -v q | Out-Null

foreach ($tfm in $Framework) {
    $sampleDir = Join-Path $root "Sample.AppDomain\bin\$Configuration\$tfm"
    $hostDir = Join-Path $root "..\Net4x.AppDomain.Host\bin\$Configuration\$tfm"
    $stagedHost = Join-Path $sampleDir "tools\$tfm"

    if (-not (Test-Path $hostDir)) { throw "domain host was not built for ${tfm}: $hostDir" }
    New-Item -ItemType Directory -Force -Path $stagedHost | Out-Null
    Copy-Item (Join-Path $hostDir '*') $stagedHost -Recurse -Force

    $sample = Join-Path $sampleDir 'Sample.AppDomain.exe'
    if (-not (Test-Path $sample)) { throw "not found: $sample" }

    Write-Host ""
    Write-Host "=== $tfm ==="
    & $sample
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

exit 0
