param(
    [string]$AndroidRoot = (Join-Path $PSScriptRoot '../../Agora')
)

$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$android = (Resolve-Path $AndroidRoot).Path
$fixtures = @(
    (Join-Path $android 'provider/cloud/src/test/resources/provider-cases-v1.json')
    (Join-Path $desktop 'development/provider-cases-v1.json')
)
$hashes = Get-FileHash -Algorithm SHA256 -LiteralPath $fixtures
if ($hashes[0].Hash -ne $hashes[1].Hash) { throw 'Provider fixtures differ.' }
$fixture = Get-Content -LiteralPath $fixtures[0] -Raw -Encoding UTF8 | ConvertFrom-Json
if ($fixture.version -ne 1) { throw 'Unknown provider fixture version.' }
foreach ($repo in $android, $desktop) {
    $head = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE) { throw "Cannot read HEAD in $repo" }
    $changes = @(git -C $repo status --short)
    if ($LASTEXITCODE) { throw "Cannot inspect changes in $repo" }
    [pscustomobject]@{
        Repository = $repo
        Revision = $head
        ChangedEntries = $changes.Count
        SHA256 = $hashes[0].Hash
        Cases = $fixture.cases.Count
    }
}
