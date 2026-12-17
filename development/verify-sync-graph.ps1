[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$AndroidRoot
)

$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$android = (Resolve-Path -LiteralPath $AndroidRoot).Path
$desktopFixture = Join-Path $PSScriptRoot 'sync-graph-v1.json'
$androidFixture = Join-Path $android 'core/model/src/test/resources/sync-graph-v1.json'
$hash = (Get-FileHash -LiteralPath $desktopFixture -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $androidFixture -Algorithm SHA256).Hash -ne $hash) {
    throw 'Graph fixture bytes differ. Reconcile the two protocol revisions before testing.'
}

function Get-ReplicaRevision([string]$Root) {
    $revision = git -C $Root rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read checkout revision.' }
    $changes = git -C $Root status --porcelain
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read checkout status.' }
    if ($changes) { return "$revision (working changes)" }
    return $revision
}

$desktopHead = Get-ReplicaRevision $desktop
$androidHead = Get-ReplicaRevision $android
Push-Location -LiteralPath $desktop
try {
    $run = [guid]::NewGuid().ToString('N')
    $results = Join-Path $desktop "Agora.Runtime.Tests/obj/sync-check/$run"
    dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-restore `
        --filter FullyQualifiedName~HistoryReplicaTests --results-directory $results --logger 'trx;LogFileName=graph.trx'
    if ($LASTEXITCODE -ne 0) { throw 'Desktop graph suite failed.' }
    $trx = [xml](Get-Content -LiteralPath (Join-Path $results 'graph.trx') -Raw)
    $counts = $trx.TestRun.ResultSummary.Counters
    if ([int]$counts.passed -lt 4 -or $counts.passed -ne $counts.total) {
        throw 'Desktop graph tests were missing or skipped.'
    }
} finally {
    Pop-Location
}
Push-Location -LiteralPath $android
try {
    $wrapper = if ($env:OS -eq 'Windows_NT') { '.\gradlew.bat' } else { './gradlew' }
    & $wrapper --offline :core:model:testDebugUnitTest --tests '*HistoryReplicaTest'
    if ($LASTEXITCODE -ne 0) { throw 'Android graph suite failed.' }
    $xml = 'core/model/build/test-results/testDebugUnitTest/TEST-com.newoether.agora.model.sync.HistoryReplicaTest.xml'
    $suite = ([xml](Get-Content -LiteralPath $xml -Raw)).testsuite
    if ([int]$suite.tests -lt 4 -or [int]$suite.skipped + [int]$suite.failures + [int]$suite.errors -ne 0) {
        throw 'Android graph tests were missing or skipped.'
    }
} finally {
    Pop-Location
}
if ((Get-ReplicaRevision $desktop) -ne $desktopHead -or (Get-ReplicaRevision $android) -ne $androidHead -or
    (Get-FileHash -LiteralPath $desktopFixture).Hash -ne $hash -or
    (Get-FileHash -LiteralPath $androidFixture).Hash -ne $hash) {
    throw 'Inputs changed during verification. Repeat with stable checkouts.'
}
[pscustomobject]@{
    Profile = 'sync-graph-v1'
    DesktopRevision = $desktopHead
    AndroidRevision = $androidHead
    FixtureSha256 = $hash
}
