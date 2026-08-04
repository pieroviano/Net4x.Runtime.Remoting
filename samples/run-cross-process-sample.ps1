<#
    Builds and runs the cross-process remoting sample: a server process and a client process
    talking over a real tcp socket, including server-to-client callbacks.

    Usage:  pwsh -File samples/run-cross-process-sample.ps1 [-Port 9871] [-Configuration Release]
                 [-Framework net8.0,net10.0]
    Exit code 0 means every check passed. Every requested framework must pass; each gets its own port
    so a lingering listener from the previous one cannot be mistaken for this one.
#>
param(
    [int]$Port = 9871,
    [string]$Configuration = 'Release',
    [string[]]$Framework = @('net8.0', 'net10.0')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

# Reports through $script:SampleExit rather than a return value: a PowerShell function returns
# everything it writes to the pipeline, so the client's own output would be captured along with it.
$script:SampleExit = 0

function Invoke-Sample {
    param([string]$Tfm, [int]$SamplePort)

    $server = Join-Path $root "Sample.Server\bin\$Configuration\$Tfm\Sample.Server.exe"
    $client = Join-Path $root "Sample.Client\bin\$Configuration\$Tfm\Sample.Client.exe"
    foreach ($exe in @($server, $client)) {
        if (-not (Test-Path $exe)) { throw "not found: $exe" }
    }

    $outFile = Join-Path ([System.IO.Path]::GetTempPath()) "net4x-remoting-sample-out-$Tfm.txt"
    $errFile = Join-Path ([System.IO.Path]::GetTempPath()) "net4x-remoting-sample-err-$Tfm.txt"
    Remove-Item $outFile, $errFile -ErrorAction SilentlyContinue

    $proc = Start-Process -FilePath $server -ArgumentList $SamplePort -PassThru `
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
            Get-Content $outFile, $errFile -ErrorAction SilentlyContinue | Out-Host
            $script:SampleExit = 1
            return
        }

        Write-Host "server listening on port $SamplePort (pid $($proc.Id))"
        Write-Host ""

        & $client $SamplePort | Out-Host
        $script:SampleExit = $LASTEXITCODE

        $serverErrors = Get-Content $errFile -ErrorAction SilentlyContinue
        if ($serverErrors) {
            Write-Host ""
            Write-Host "--- server stderr ---"
            $serverErrors | Out-Host
        }
    }
    finally {
        if (-not $proc.HasExited) {
            $proc.Kill()
            $proc.WaitForExit(3000) | Out-Null
        }
    }
}

Write-Host "building..."
dotnet build (Join-Path $root 'Sample.Server\Sample.Server.csproj') -c $Configuration --nologo -v q | Out-Null
dotnet build (Join-Path $root 'Sample.Client\Sample.Client.csproj') -c $Configuration --nologo -v q | Out-Null

$offset = 0
foreach ($tfm in $Framework) {
    Write-Host ""
    Write-Host "=== $tfm ==="
    Invoke-Sample -Tfm $tfm -SamplePort ($Port + $offset)
    if ($script:SampleExit -ne 0) { exit $script:SampleExit }
    $offset++
}

exit 0
