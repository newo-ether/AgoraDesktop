[CmdletBinding()]
param([Parameter(Mandatory)][string]$AndroidRoot, [ValidateRange(1, 20)][int]$Samples = 3,
    [ValidateRange(1, 128)][int]$Roots = 12)

$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$android = (Resolve-Path -LiteralPath $AndroidRoot).Path
$artifacts = Join-Path $desktop ("Agora.Runtime.Tests/obj/lab-build-" + [guid]::NewGuid().ToString('N'))
$directory = Join-Path $desktop ("Agora.Runtime.Tests/obj/reopen-" + [guid]::NewGuid().ToString('N'))
$previous = $env:AGORA_REOPEN_LAB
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
    Set-Content -LiteralPath (Join-Path $directory 'roots') -Value $Roots -Encoding ascii
    $env:AGORA_REOPEN_LAB = $directory
    foreach ($step in (@('seed', 'settle') + (1..$Samples) + 'changed')) {
        Set-Content -LiteralPath (Join-Path $directory 'step') -Value $step -Encoding ascii
        $listener = Start-Process -FilePath dotnet -WindowStyle Hidden -PassThru -WorkingDirectory $desktop `
            -ArgumentList @('vstest', ('"' + $assembly + '"'), '--TestCaseFilter:FullyQualifiedName~ReopenBenchTests') `
            -RedirectStandardOutput (Join-Path $directory "desktop-$step.log") `
            -RedirectStandardError (Join-Path $directory "error-$step.log")
        .\gradlew.bat --offline :app:testFdroidDebugUnitTest --tests '*ReopenBenchTest' --rerun
        if ($LASTEXITCODE) { throw 'Android interop test failed.' }
        if (!$listener.WaitForExit(180000) -or $listener.ExitCode -ne 0) {
            throw 'Desktop interop test failed.'
        }
        $phone = Get-Content -LiteralPath (Join-Path $directory "result-$step") -ErrorAction Stop
        $pc = Get-Content -LiteralPath (Join-Path $directory "desktop-$step") -ErrorAction Stop
        Write-Output "REOPEN $step $phone $pc"
        if ($step -is [int] -and ($phone -notmatch 'phoneProjections=0 applies=0 ' -or $pc -notmatch 'status=Synced$')) {
            throw 'Unchanged roots were not fully verified on the compact path.'
        }
        $listener.Dispose()
    }
} finally {
    $env:AGORA_REOPEN_LAB = $previous
    Pop-Location
    if ($null -ne $listener) {
        $listener.Dispose()
        Write-Output "Synthetic test evidence in $directory"
    }
}
