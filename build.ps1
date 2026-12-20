#Requires -Version 5.1
<#
.SYNOPSIS
Build and verify the unsigned Windows x64 installer and portable archives.
.EXAMPLE
powershell.exe -File ./build.ps1
.EXAMPLE
./build.ps1 -MakeNsis 'C:\Tools\NSIS\makensis.exe' -SkipTests
#>
[CmdletBinding()]
param(
    [string]$MakeNsis,
    [string]$SevenZip,
    [switch]$SkipTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required to package Agora Desktop.' }

function Invoke-BuildTool([string]$Tool, [string[]]$Arguments) {
    & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool failed (exit $LASTEXITCODE)." }
}

function Find-BuildTool($Override, $Name, $SubPath) {
    if ($Override) {
        $file = Get-Item -LiteralPath $Override
        if ($file.PSIsContainer) { throw "Expected a path to $Name." }
        return $file.FullName
    }
    $tool = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($tool) { return $tool.Source }
    foreach ($root in [Environment]::GetFolderPath('ProgramFiles'), [Environment]::GetFolderPath('ProgramFilesX86')) {
        if ($root -and (Test-Path -LiteralPath "$root\$SubPath" -PathType Leaf)) { return "$root\$SubPath" }
    }
}

function Get-PayloadPath([string]$Root, [string]$Path) {
    # Windows PowerShell 5.1 uses .NET Framework, which has no Path.GetRelativePath.
    $prefix = $Root.TrimEnd('\') + '\'
    if (!$Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Unexpected path $Path" }
    return $Path.Substring($prefix.Length)
}

function Add-ReleaseNotices($App, $AssetsFile) {
    $notices = "$App\Notices"
    $null = New-Item -ItemType Directory -Path $notices
    Copy-Item -LiteralPath "$PSScriptRoot\LICENSE" -Destination "$notices\LICENSE.txt"
    Copy-Item -LiteralPath "$PSScriptRoot\Agora.Execution\Generation\Tokens\O200k.LICENSE.txt" -Destination $notices
    $notice = Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot\NOTICE.md"
    $notice.Replace('AgoraDesktop/Assets/', '../Assets/').Replace('Agora.Execution/Generation/Tokens/', '') |
        Set-Content -Encoding UTF8 -LiteralPath "$notices\Agora.md" -NoNewline
    $web = "$PSScriptRoot\Agora.Execution\WebUi\Assets"
    foreach ($file in Get-ChildItem -LiteralPath $web -Recurse -File -Filter '*LICENSE') {
        $target = "$notices\WebUI\" + (Get-PayloadPath $web $file.FullName)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }

    $assets = Get-Content -Raw -Encoding UTF8 -LiteralPath $AssetsFile | ConvertFrom-Json
    $deps = Get-Content -Raw -Encoding UTF8 -LiteralPath "$App\AgoraDesktop.deps.json" | ConvertFrom-Json
    $lines = @("Agora Desktop v$version", 'https://github.com/newo-ether/AgoraDesktop', '', 'See Agora.md for fonts and asset credits.', '')
    foreach ($library in $deps.libraries.PSObject.Properties.Name | Sort-Object) {
        if ($deps.libraries.$library.type -eq 'project') { continue }
        # WebView2.Core is a manual assembly reference from the WebView2 NuGet package.
        $id = $library -replace '^runtimepack\.', '' -replace '^Microsoft\.Web\.WebView2\.Core/', 'Microsoft.Web.WebView2/'
        $folder = $null
        foreach ($root in $assets.packageFolders.PSObject.Properties.Name) {
            $candidate = Join-Path $root $id.ToLowerInvariant()
            if (Test-Path -LiteralPath $candidate -PathType Container) { $folder = $candidate; break }
        }
        if (!$folder) { throw "Missing package metadata for $id" }
        $spec = Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' -File | Select-Object -First 1
        $xml = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $spec.FullName)
        $meta = $xml.package.metadata
        $license = $meta.SelectSingleNode("*[local-name()='license']")
        $credit = $meta.SelectSingleNode("*[local-name()='copyright']")
        if (!$credit) { $credit = $meta.SelectSingleNode("*[local-name()='authors']") }
        if (!$license -or !$credit) { throw "Review missing license or author metadata for $id" }
        $lines += @("$id  $($license.InnerText)", $credit.InnerText, "https://www.nuget.org/packages/$id", '')
        foreach ($file in Get-ChildItem -LiteralPath $folder -File) {
            if ($file.Name -match '^(license|third-party-notices|copyright|copying|notice)') {
                Copy-Item -LiteralPath $file.FullName -Destination "$notices\$($id.Replace('/','-'))-$($file.Name)"
            }
        }
        if ($id -match '^Microsoft\.NETCore\.App\.Runtime\.') {
            $mit = Get-Content -Raw -Encoding UTF8 -LiteralPath "$folder\LICENSE.TXT"
            $lines += @('Terms for MIT-licensed packages', $mit.Substring($mit.IndexOf('Permission is hereby granted')), '')
        }
        if ($id -match '^(Markdig|QRCoder)/') {
            Copy-Item -LiteralPath "$PSScriptRoot\packaging\windows\notices\$($Matches[1]).txt" -Destination $notices
        }
    }
    $lines | Set-Content -Encoding UTF8 -LiteralPath "$notices\Dependencies.txt"
}

function Get-PackageManifest($Root, [switch]$Installer) {
    $files = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
        $relative = Get-PayloadPath $Root $file.FullName
        if ($Installer -and $relative.StartsWith('$PLUGINSDIR\')) { continue }
        $files.Add($relative, (Get-FileHash -LiteralPath $file.FullName).Hash)
    }
    return $files
}

function Test-PackageFiles($App) {
    foreach ($name in 'AgoraDesktop.exe','AgoraDesktop.dll','coreclr.dll','libSkiaSharp.dll',
        'runtimes\win-x64\native\WebView2Loader.dll','Notices\WebUI\LICENSE','Notices\Dependencies.txt') {
        if (!(Test-Path -LiteralPath "$App\$name" -PathType Leaf)) { throw "Missing payload file $name" }
    }
    $paths = @($PSScriptRoot, $HOME, $work) | ForEach-Object { $_.Replace('/', '\') + '\' }
    foreach ($file in Get-ChildItem -LiteralPath $App -Recurse -File -Force) {
        if ($file.Extension -in '.pdb','.pfx','.key','.sqlite','.db','.agora') { throw "Unexpected file $($file.Name)" }
        # Inspect ASCII and UTF-16 strings for build-machine paths.
        $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($file.FullName)).Replace([string][char]0,'').Replace('/','\')
        foreach ($path in $paths) {
            if ($text.IndexOf($path, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "Local path found in $($file.Name)" }
        }
    }
}

$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$zip = Find-BuildTool $SevenZip '7z.exe' '7-Zip\7z.exe'
if (!$zip) { throw '7-Zip is required. Supply -SevenZip with the path to 7z.exe.' }
$nsis = Find-BuildTool $MakeNsis 'makensis.exe' 'NSIS\makensis.exe'
$project = 'AgoraDesktop/AgoraDesktop.csproj'
$version = ([xml](Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/$project")).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a numeric Major.Minor.Patch project version.' }
$base = "AgoraDesktop-v$version-win-x64"
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$run = [guid]::NewGuid().ToString('N')
$work = Join-Path $artifacts "pack-$run"
$result = Join-Path $artifacts "$base-$(Get-Date -Format yyyyMMdd-HHmmss)-$($run.Substring(0,6))"
$null = New-Item -Path $work -ItemType Directory
Push-Location -LiteralPath $PSScriptRoot
try {
    if (!$nsis) {
        # Optional portable NSIS, unpacked only after verifying the pinned archive.
        $portable = "$artifacts\tools\nsis-3.13.zip"
        if (!(Test-Path -LiteralPath $portable)) { throw 'NSIS is required. Supply -MakeNsis with the path to makensis.exe.' }
        if ((Get-FileHash -LiteralPath $portable).Hash -ne 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8') {
            throw 'Unexpected NSIS 3.13 archive checksum.'
        }
        Expand-Archive -LiteralPath $portable -DestinationPath "$work\tools"
        $nsis = "$work\tools\nsis-3.13\makensis.exe"
    }
    Write-Host "Building $base"
    Invoke-BuildTool $dotnet @('restore','AgoraDesktop.slnx')
    Invoke-BuildTool $dotnet @('build','AgoraDesktop.slnx','-c','Release','--no-restore')
    if (!$SkipTests) {
        Invoke-BuildTool $dotnet @('test','Agora.Runtime.Tests/Agora.Runtime.Tests.csproj','-c','Release','--no-build')
    }

    $app = "$work\ship\AgoraDesktop"
    $published = "$work\published"
    Invoke-BuildTool $dotnet @('publish',$project,'-c','Release','-r','win-x64','--self-contained','true',
        '--artifacts-path',"$work\build",'-o',$published,'-p:DebugType=None','-p:DebugSymbols=false')
    # Native packages can ship their own .pdb files even with DebugType=None.
    foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -File -Force) {
        if ($file.Extension -eq '.pdb') { continue }
        $target = Join-Path $app (Get-PayloadPath $published $file.FullName)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
    Add-ReleaseNotices $app "$work\build\obj\AgoraDesktop\project.assets.json"
    Test-PackageFiles $app
    $manifest = Get-PackageManifest $app

    Copy-Item -LiteralPath 'packaging/windows/setup.nsi','AgoraDesktop/Assets/agora.ico' -Destination $work
    $remove = foreach ($file in $manifest.Keys | Sort-Object) {
        'Delete "$INSTDIR\' + $file.Replace('$','$$') + '"'
    }
    $remove += foreach ($dir in Get-ChildItem -LiteralPath $app -Directory -Recurse | Sort-Object FullName -Descending) {
        'RMDir "$INSTDIR\' + (Get-PayloadPath $app $dir.FullName).Replace('$','$$') + '"'
    }
    [IO.File]::WriteAllLines("$work\remove-files.nsh", [string[]]$remove, [Text.Encoding]::UTF8)
    Invoke-BuildTool $nsis @('/V2',"/DVERSION=$version","$work\setup.nsi")
    Push-Location -LiteralPath "$work\ship"
    try {
        foreach ($type in 'zip','7z') {
            Invoke-BuildTool $zip @('a',"-t$type",'-mx=9','-bsp0',"$work\$base.$type",'AgoraDesktop')
        }
    } finally { Pop-Location }

    $packages = @("$base-Setup.exe","$base.zip","$base.7z")
    $sums = foreach ($name in $packages) {
        $isSetup = $name.EndsWith('.exe')
        $check = "$work\verify-$name"
        Invoke-BuildTool $zip @('x','-bso0','-bsp0',"-o$check","$work\$name") | Out-Host
        if (!$isSetup) {
            if (@(Get-ChildItem -LiteralPath $check -Force).Count -ne 1) { throw "Unexpected archive root in $name" }
            $check = "$check\AgoraDesktop"
        }
        $actual = Get-PackageManifest $check -Installer:$isSetup
        if ($actual.Count -ne $manifest.Count) { throw "File count mismatch in $name" }
        foreach ($path in $manifest.Keys) {
            if ($actual[$path] -ne $manifest[$path]) { throw "File mismatch in $name ($path)" }
        }
        Write-Host "Verified $($actual.Count) files in $name"
        (Get-FileHash -LiteralPath "$work\$name").Hash.ToLowerInvariant() + "  $name"
    }
    $null = New-Item -ItemType Directory -Path $result
    foreach ($name in $packages) { Move-Item -LiteralPath "$work\$name" -Destination $result }
    $sums | Set-Content -LiteralPath "$result\SHA256SUMS.txt" -Encoding ascii
    Write-Host "Packages: $result"
} finally {
    Pop-Location
    $folder = Get-Item -LiteralPath $work -Force
    if ($folder.Parent.FullName -eq $artifacts -and $folder.Name -eq "pack-$run" -and !$folder.LinkType) {
        Remove-Item -LiteralPath $folder.FullName -Force -Recurse
    }
}
