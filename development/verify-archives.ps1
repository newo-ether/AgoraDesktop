[CmdletBinding()]
param([Parameter(Mandatory)][string]$AndroidRoot)

$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$android = (Resolve-Path -LiteralPath $AndroidRoot).Path
$previous = $env:AGORA_ARCHIVE_LAB_DIR
$lab = Join-Path $desktop ("Agora.Runtime.Tests/obj/archives-" + [guid]::NewGuid().ToString('N'))
$env:AGORA_ARCHIVE_LAB_DIR = (New-Item -ItemType Directory -Path $lab).FullName

function Confirm-ArchiveFiles([string[]]$Names) {
    foreach ($name in $Names) {
        if ((Get-Item -LiteralPath (Join-Path $lab "$name.agora")).Length -eq 0) { throw "Empty $name" }
    }
}

Push-Location -LiteralPath $desktop
try {
    foreach ($phase in 1, 2) {
        dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~ArchiveInteropTests'
        if ($LASTEXITCODE) { throw "Desktop phase $phase failed" }
        if ($phase -eq 1) { Confirm-ArchiveFiles @('desktop', 'legacy') }
        else { Confirm-ArchiveFiles @('desktop-return') }
        Push-Location -LiteralPath $android
        try {
            $wrapper = if ($env:OS -eq 'Windows_NT') { '.\gradlew.bat' } else { './gradlew' }
            & $wrapper --offline :app:testFdroidDebugUnitTest --tests '*ArchiveInteropTest' --rerun
            if ($LASTEXITCODE) { throw "Android phase $phase failed" }
            $results = Get-Content -Raw -LiteralPath 'app/build/test-results/testFdroidDebugUnitTest/TEST-com.newoether.agora.data.ArchiveInteropTest.xml'
            $suite = ([xml]$results).testsuite
            if ([int]$suite.tests -ne 1 -or [int]$suite.skipped -ne 0) { throw 'Missing Android archive assertions' }
        } finally { Pop-Location }
        Confirm-ArchiveFiles @('android', 'android-return', 'android-legacy')
    }
    Write-Output "Passed both directions and legacy upgrade in $lab"
} finally {
    Pop-Location
    $env:AGORA_ARCHIVE_LAB_DIR = $previous
}
