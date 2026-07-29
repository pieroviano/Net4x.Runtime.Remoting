<#
    Builds and runs the cross-process remoting sample: a server process and a client process
    talking over a real tcp socket, including server-to-client callbacks.

    Usage:  pwsh -File samples/run-cross-process-sample.ps1 [-Port 9871] [-Configuration Release]
    Exit code 0 means every check passed.
#>
param(
    [int]$Port = 9871,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "building..."
dotnet build (Join-Path $root 'Sample.Server\Sample.Server.csproj') -c $Configuration --nologo -v q | Out-Null
dotnet build (Join-Path $root 'Sample.Client\Sample.Client.csproj') -c $Configuration --nologo -v q | Out-Null

$server = Join-Path $root "Sample.Server\bin\$Configuration\net8.0\Sample.Server.exe"
$client = Join-Path $root "Sample.Client\bin\$Configuration\net8.0\Sample.Client.exe"
foreach ($exe in @($server, $client)) {
    if (-not (Test-Path $exe)) { throw "not found: $exe" }
}

$outFile = Join-Path ([System.IO.Path]::GetTempPath()) 'net4x-remoting-sample-out.txt'
$errFile = Join-Path ([System.IO.Path]::GetTempPath()) 'net4x-remoting-sample-err.txt'
Remove-Item $outFile, $errFile -ErrorAction SilentlyContinue

$proc = Start-Process -FilePath $server -ArgumentList $Port -PassThru `
        -RedirectStandardOutput $outFile -RedirectStandardError $errFile -WindowStyle Hidden

try {
    # The server prints "READY <port>" once it is listening.
    $ready = $false
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 100
        if (Test-Path $outFile) {
            $text = Get-Content $outFile -Raw -ErrorAction SilentlyContinue
            if ($text -and $text -match 'READY') { $ready = $true; break }
        }
        if ($proc.HasExited) { break }
    }

    if (-not $ready) {
        Write-Host "SERVER FAILED TO START"
        Get-Content $outFile, $errFile -ErrorAction SilentlyContinue
        exit 1
    }

    Write-Host "server listening on port $Port (pid $($proc.Id))"
    Write-Host ""

    & $client $Port
    $exit = $LASTEXITCODE

    $serverErrors = Get-Content $errFile -ErrorAction SilentlyContinue
    if ($serverErrors) {
        Write-Host ""
        Write-Host "--- server stderr ---"
        $serverErrors
    }

    exit $exit
}
finally {
    if (-not $proc.HasExited) {
        $proc.Kill()
        $proc.WaitForExit(3000) | Out-Null
    }
}
