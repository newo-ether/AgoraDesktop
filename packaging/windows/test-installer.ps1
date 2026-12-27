# Exercise the production NSIS pages, /S checks, upgrade registration and removal
# using a tiny payload and an isolated shortcut, folder and registry key.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$MakeNsis)
$ErrorActionPreference = 'Stop'
$id = 'Agora-Test-' + [guid]::NewGuid().ToString('N')
$root = Join-Path ([IO.Path]::GetTempPath()) $id
$reg = "Software\newo-ether\$id"
$key = "HKCU:\$reg"
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$id.lnk"
$payload = Join-Path $root 'ship\AgoraDesktop'
$default = Join-Path $root 'Default'
$chosen = Join-Path $root ('Custom ' + [char]0x6D4B + [char]0x8BD5 + ' App')
$setup = Join-Path $root 'AgoraDesktop-v1.0.0-win-x64-Setup.exe'
$null = New-Item -ItemType Directory -Path $payload
function Invoke-SetupCase([string]$file, [string]$arguments, [bool]$success) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $file
    $info.WorkingDirectory = $root
    $info.Arguments = $arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($info)
    if (!$process.WaitForExit(30000)) { throw 'Silent fixture did not exit.' }
    if (($process.ExitCode -eq 0) -ne $success) { throw "Unexpected status $($process.ExitCode) $arguments" }
}
function Assert-SetupRegistration([string]$directory) {
    if ((Get-ItemPropertyValue $key 'InstallLocation') -ne $directory -or
        !(Test-Path -LiteralPath (Join-Path $directory 'AgoraDesktop.exe')) -or
        !(Test-Path -LiteralPath $shortcut)) { throw 'Lost install location or shortcut.' }
}
try {
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'setup.nsi'))
    $source = $source.Replace('$LOCALAPPDATA\Programs\Agora Desktop', $default)
    $source = $source.Replace('$SMPROGRAMS\Agora Desktop.lnk', '$SMPROGRAMS\' + $id + '.lnk')
    $source = $source.Replace('Software\Microsoft\Windows\CurrentVersion\Uninstall\newo-ether.AgoraDesktop', $reg)
    if ($source.Contains('newo-ether.AgoraDesktop') -or !$source.Contains('!define REGKEY "'+$reg+'"') -or
        !$source.Contains('!define TARGET "'+$default+'"') -or !$source.Contains('$SMPROGRAMS\'+$id+'.lnk')) { throw 'Unisolated fixture' }
    $nsi = Join-Path $root 'setup.nsi'
    [IO.File]::WriteAllText($nsi, $source, [Text.UTF8Encoding]::new($true))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\..\AgoraDesktop\Assets\agora.ico') -Destination $root
    Set-Content -LiteralPath "$root\remove-files.nsh" -Value 'Delete "$INSTDIR\AgoraDesktop.exe"' -Encoding Ascii
    Set-Content -LiteralPath "$payload\AgoraDesktop.exe" -Value 'fixture' -Encoding Ascii
    & $MakeNsis /V2 /DVERSION=1.0.0 $nsi
    if ($LASTEXITCODE) { throw 'NSIS failed.' }
    $occupied = Join-Path $root 'Occupied'
    $null = New-Item -ItemType Directory -Path $occupied
    Set-Content -LiteralPath "$occupied\keep.txt" -Value 'preserve'
    Invoke-SetupCase $setup "/S /D=$occupied" $false
    if (Test-Path $key) { throw 'Rejected path registered.' }
    Invoke-SetupCase $setup "/S /D=$chosen" $true
    Assert-SetupRegistration $chosen
    Invoke-SetupCase $setup '/S' $true
    Assert-SetupRegistration $chosen
    Invoke-SetupCase $setup "/S /D=$default" $false
    Set-Content -LiteralPath "$chosen\keep.txt" -Value 'preserve'
    Invoke-SetupCase "$chosen\Uninstall.exe" "/S _?=$chosen" $true
    if ((Test-Path $key) -or (Test-Path $shortcut) -or (Test-Path -LiteralPath "$chosen\AgoraDesktop.exe") -or
        (Get-Content "$chosen\keep.txt") -ne 'preserve' -or (Get-Content "$occupied\keep.txt") -ne 'preserve') { throw 'Unsafe removal.' }
    Invoke-SetupCase $setup '/S' $true
    Assert-SetupRegistration $default
    Invoke-SetupCase "$default\Uninstall.exe" "/S _?=$default" $true
    if ((Test-Path $key) -or (Test-Path $shortcut)) { throw 'Default uninstall failed.' }
    Write-Output 'PASS: occupied rejection, custom Unicode/spaces, upgrade, move guard, user files, default, uninstall.'
}
finally {
    if (Test-Path $key) { Remove-Item -LiteralPath $key -Force }
    if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut -Force }
    $expected = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) $id))
    if ((Resolve-Path -LiteralPath $root).Path -eq $expected -and $id -match '^Agora-Test-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
