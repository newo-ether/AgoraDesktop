[CmdletBinding()]
param([Parameter(Mandatory)][string]$AndroidRoot)

$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$android = (Resolve-Path -LiteralPath $AndroidRoot).Path
$artifacts = Join-Path $desktop ("Agora.Runtime.Tests/obj/lab-build-" + [guid]::NewGuid().ToString('N'))
$directory = Join-Path $desktop ("Agora.Runtime.Tests/obj/interop-" + [guid]::NewGuid().ToString('N'))
$previous = $env:AGORA_SYNC_LAB_DIR
$listener = $null

# Compile before opening the two-minute pairing window. This test uses only loopback and synthetic profiles.
Push-Location -LiteralPath $desktop
try {
    dotnet build Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --artifacts-path $artifacts
    if ($LASTEXITCODE) { throw 'Desktop test assembly failed to build.' }
    $assembly = Join-Path $artifacts 'bin/Agora.Runtime.Tests/release/Agora.Runtime.Tests.dll'
    Set-Location -LiteralPath $android
    .\gradlew.bat --offline :app:compileFdroidDebugUnitTestKotlin
    if ($LASTEXITCODE) { throw 'Android test assembly failed to build.' }

    [void](New-Item -ItemType Directory -Path $directory)
    $env:AGORA_SYNC_LAB_DIR = $directory
    $listener = Start-Process -FilePath dotnet -WindowStyle Hidden -PassThru -WorkingDirectory $desktop `
        -ArgumentList @('vstest', ('"' + $assembly + '"'), '--TestCaseFilter:FullyQualifiedName~PeerInteropTests') `
        -RedirectStandardOutput (Join-Path $directory 'desktop.log') `
        -RedirectStandardError (Join-Path $directory 'desktop-error.log')
    .\gradlew.bat --offline :app:testFdroidDebugUnitTest --tests '*PeerInteropTest' --rerun
    if ($LASTEXITCODE) { throw 'Android interop test failed.' }
    if (!$listener.WaitForExit(180000) -or $listener.ExitCode -ne 0) {
        throw 'Desktop interop test failed.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $directory 'done'))) { throw 'Peer exchange did not finish.' }
    $xml = 'app/build/test-results/testFdroidDebugUnitTest/TEST-com.newoether.agora.sync.PeerInteropTest.xml'
    $suite = ([xml](Get-Content -LiteralPath $xml -Raw)).testsuite
    if ([int]$suite.tests -ne 2 -or [int]$suite.skipped -ne 0) { throw 'Android interop test skipped.' }
    Write-Output 'PASS bilateral L1, 1 MiB resume, blob repair, catalog parity, deterministic relink, rename/edit merge, enrollment, refusal, busy retry, forks, replay, media, resumption, tools, paging, metadata, reopen, Trash, offline recovery, restore and purge'
} finally {
    $env:AGORA_SYNC_LAB_DIR = $previous
    Pop-Location
    if ($null -ne $listener) {
        $listener.Dispose()
        Write-Output "Synthetic test evidence in $directory"
    }
}
