[CmdletBinding()]
param([string]$AndroidRoot, [switch]$WindowsUi)
$ErrorActionPreference = 'Stop'
function Invoke-VerifiedDotnet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args -join ' ') failed ($LASTEXITCODE)" }
}

$previousWeb = $env:AGORA_ANDROID_WEBUI
Push-Location (Join-Path $PSScriptRoot '..')
try {
    & ./development/verify-docs.ps1 -PeerRoot $AndroidRoot
    if ($AndroidRoot) {
        $android = (Resolve-Path -LiteralPath $AndroidRoot).Path
        $env:AGORA_ANDROID_WEBUI = (Resolve-Path -LiteralPath (Join-Path $android 'app/src/main/assets/webui')).Path
        & ./development/verify-provider-cases.ps1 -AndroidRoot $android
        $androidTrace = Join-Path $android 'core/model/src/test/resources/stop-traces-v1.txt'
        if ((Get-FileHash $androidTrace).Hash -ne (Get-FileHash ./development/stop-traces-v1.txt).Hash) {
            throw 'Stop transition fixtures differ.'
        }
    }
    Invoke-VerifiedDotnet restore AgoraDesktop.slnx
    Invoke-VerifiedDotnet run --project development/Architecture -c Release
    Invoke-VerifiedDotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-restore
    Invoke-VerifiedDotnet build AgoraDesktop.slnx -c Release --no-restore
    if ($WindowsUi) {
        if ($env:OS -ne 'Windows_NT') { throw 'WindowsUi requires a Windows desktop session.' }
        Invoke-VerifiedDotnet run --project AgoraDesktop.UiTests/AgoraDesktop.UiTests.csproj -c Release --no-build
    }
} finally {
    $env:AGORA_ANDROID_WEBUI = $previousWeb
    Pop-Location
}
