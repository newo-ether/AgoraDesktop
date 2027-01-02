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
    [string]$FiloBundle,
    [string]$FiloBundleSha256,
    [switch]$SkipTests,
    [switch]$PauseOnSuccess
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required to package Agora Desktop.' }

function Test-ExplorerLaunch {
    # An existing interactive shell may itself have been opened from Explorer.
    # Only pause automatically when Explorer launched this script directly.
    if ([Environment]::CommandLine -notmatch 'build\.ps1\b') { return $false }
    try {
        $shell = Get-CimInstance Win32_Process -Filter "ProcessId=$PID"
        return (Get-Process -Id $shell.ParentProcessId).ProcessName -eq 'explorer'
    } catch { return $false }
}

$interactive = $Host.Name -eq 'ConsoleHost' -and ![Console]::IsInputRedirected -and
    ![Console]::IsOutputRedirected -and !$env:CI -and [Environment]::CommandLine -notmatch '(?i)\s-noni\w*\b'
$pause = $interactive -and ($PauseOnSuccess -or
    (!$PSBoundParameters.ContainsKey('PauseOnSuccess') -and (Test-ExplorerLaunch)))
$progressArg = if ($interactive) { '-bsp1' } else { '-bsp0' }
$elapsed = [Diagnostics.Stopwatch]::StartNew()

function Write-BuildStage([string]$Name) {
    Write-Host ("[{0:mm\:ss}] {1}" -f $elapsed.Elapsed, $Name)
}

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
        # 7-Zip 26.03 exposes WriteUninstaller output. NanaZip also creates a
        # script listing. Reserve only these root entries and NSIS plugin files.
        if ($relative.StartsWith('$PLUGINSDIR\', [StringComparison]::OrdinalIgnoreCase) -or
            $relative -in 'Uninstall.exe', '[NSIS].nsi') {
            if ($Installer) { continue }
            throw "Payload conflicts with an NSIS entry ($relative)"
        }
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
$projectXml = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/$project")
$versions = $projectXml.SelectNodes('/Project/PropertyGroup[not(@Condition)]/Version[not(@Condition)]')
if ($versions.Count -ne 1) { throw 'Expected one unconditional desktop version.' }
$version = $versions[0].InnerText.Trim()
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
    Write-BuildStage "Building $base"
    Invoke-BuildTool $dotnet @('run','--project','development/Architecture','-c','Release')
    Invoke-BuildTool $dotnet @('restore','AgoraDesktop.slnx')
    Invoke-BuildTool $dotnet @('build','AgoraDesktop.slnx','-c','Release','--no-restore')
    if (!$SkipTests) {
        Write-BuildStage 'Running runtime tests...'
        Invoke-BuildTool $dotnet @('test','Agora.Runtime.Tests/Agora.Runtime.Tests.csproj','-c','Release','--no-build')
    }

    $filoArgs = @()
    if ($FiloBundle -or $FiloBundleSha256) {
        if (!$FiloBundle -or $FiloBundleSha256 -notmatch '^[0-9a-fA-F]{64}$') {
            throw 'Supply both -FiloBundle and -FiloBundleSha256.'
        }
        $verified = Join-Path $work 'FiloWindows.zip'
        Copy-Item -LiteralPath $FiloBundle -Destination $verified
        if ((Get-FileHash -LiteralPath $verified -Algorithm SHA256).Hash -ne $FiloBundleSha256) {
            throw 'Filo bundle checksum mismatch.'
        }
        Write-BuildStage 'Packing and verifying the offline Filo installer...'
        $packed = "$verified.br"
        $packer = "$work\packer\FiloPack.dll"
        Invoke-BuildTool $dotnet @('build','packaging/windows/FiloPack.csproj','-c','Release',
            '--artifacts-path',"$work\packer-build",'-o',"$work\packer")
        Invoke-BuildTool $dotnet @($packer,'pack',$verified,$FiloBundleSha256,$packed)
        if (Test-Path -LiteralPath $packed -PathType Leaf) {
            $filoArgs += "-p:FiloPackedBundle=$packed"
        } else {
            $filoArgs += "-p:FiloBundle=$verified"
        }
    }
    $app = "$work\ship\AgoraDesktop"
    $published = "$work\published"
    Write-BuildStage 'Publishing the self-contained application...'
    Invoke-BuildTool $dotnet (@('publish',$project,'-c','Release','-r','win-x64','--self-contained','true',
        '--artifacts-path',"$work\build",'-o',$published,'-p:AgoraPackagePlatform=Windows','-p:DebugType=None','-p:DebugSymbols=false') + $filoArgs)
    if ($FiloBundle) {
        Invoke-BuildTool $dotnet @($packer,'check',$verified,$FiloBundleSha256,"$published\Agora.Execution.dll")
    }
    Write-BuildStage 'Staging files, licenses and SHA-256 checksums...'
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
    Write-BuildStage 'Compressing Setup.exe with NSIS (LZMA). This can take a minute or more...'
    # NSIS still needs room for the separator and the longest embedded member.
    $maxDestination = 258 - (($manifest.Keys | ForEach-Object { $_.Length } | Measure-Object -Maximum).Maximum)
    if ($maxDestination -lt 1) { throw 'Payload paths exceed the NSIS path limit.' }
    Invoke-BuildTool $nsis @('/V3',"/DVERSION=$version","/DMAX_DESTINATION=$maxDestination","$work\setup.nsi")
    Push-Location -LiteralPath "$work\ship"
    try {
        foreach ($type in 'zip','7z') {
            Write-BuildStage "Compressing $base.$type..."
            Invoke-BuildTool $zip @('a',"-t$type",'-mx=9',$progressArg,"$work\$base.$type",'AgoraDesktop')
        }
    } finally { Pop-Location }

    $packages = @("$base-Setup.exe","$base.zip","$base.7z")
    $sums = foreach ($name in $packages) {
        Write-BuildStage "Extracting and verifying $name..."
        $isSetup = $name.EndsWith('.exe')
        $check = "$work\verify-$name"
        Invoke-BuildTool $zip @('x','-bso0','-bsp0',"-o$check","$work\$name") | Out-Host
        if (!$isSetup) {
            if (@(Get-ChildItem -LiteralPath $check -Force).Count -ne 1) { throw "Unexpected archive root in $name" }
            $check = "$check\AgoraDesktop"
        }
        $actual = Get-PackageManifest $check -Installer:$isSetup
        if ($actual.Count -ne $manifest.Count) {
            $missing = @($manifest.Keys | Where-Object { !$actual.ContainsKey($_) } | Sort-Object)
            $extra = @($actual.Keys | Where-Object { !$manifest.ContainsKey($_) } | Sort-Object)
            throw "File count mismatch in $name (expected $($manifest.Count), got $($actual.Count)). Missing [$($missing -join ', ')]. Unexpected [$($extra -join ', ')]."
        }
        foreach ($path in $manifest.Keys) {
            if ($actual[$path] -ne $manifest[$path]) { throw "File mismatch in $name ($path)" }
        }
        Write-Host "Verified $($actual.Count) files in $name"
        (Get-FileHash -LiteralPath "$work\$name").Hash.ToLowerInvariant() + "  $name"
    }
    $null = New-Item -ItemType Directory -Path $result
    foreach ($name in $packages) { Move-Item -LiteralPath "$work\$name" -Destination $result }
    $sums | Set-Content -LiteralPath "$result\SHA256SUMS.txt" -Encoding ascii
} finally {
    Pop-Location
    $folder = Get-Item -LiteralPath $work -Force
    if ($folder.Parent.FullName -eq $artifacts -and $folder.Name -eq "pack-$run" -and !$folder.LinkType) {
        Remove-Item -LiteralPath $folder.FullName -Force -Recurse
    }
}

Write-BuildStage 'All three packages verified successfully.'
Write-Host "Packages: $result"
if ($pause) { [void](Read-Host 'Press Enter to close') }
