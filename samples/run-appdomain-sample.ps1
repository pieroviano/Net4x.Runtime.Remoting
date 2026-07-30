<#
    Builds and runs the AppDomain replacement sample: a parent process that creates child
    application domains, each backed by its own child process, and asserts what it gets back.

    Usage:  pwsh -File samples/run-appdomain-sample.ps1 [-Configuration Release]
    Exit code 0 means every check passed.
#>
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "building..."
dotnet build (Join-Path $root 'Sample.AppDomain\Sample.AppDomain.csproj') -c $Configuration --nologo -v q | Out-Null

# The sample needs the domain host staged where HostLocator looks for it: alongside the sample's own
# output, or under tools/net8.0 there. Building the host separately is what the test project does, and
# for the same reason — it is launched, never referenced.
$hostProject = Join-Path $root '..\Net4x.AppDomain.Host\Net4x.AppDomain.Host.csproj'
dotnet build $hostProject -c $Configuration --nologo -v q | Out-Null

$sampleDir = Join-Path $root "Sample.AppDomain\bin\$Configuration\net8.0"
$hostDir = Join-Path $root "..\Net4x.AppDomain.Host\bin\$Configuration\net8.0"
$stagedHost = Join-Path $sampleDir 'tools\net8.0'

if (-not (Test-Path $hostDir)) { throw "domain host was not built: $hostDir" }
New-Item -ItemType Directory -Force -Path $stagedHost | Out-Null
Copy-Item (Join-Path $hostDir '*') $stagedHost -Recurse -Force

$sample = Join-Path $sampleDir 'Sample.AppDomain.exe'
if (-not (Test-Path $sample)) { throw "not found: $sample" }

Write-Host ""
& $sample
exit $LASTEXITCODE
