# Fixed entry for one local user-confirmed operation. No command or script input.
# Desktop inserts only validated IDs, digests, a nonce and a data-only UTF-8 ZIP path.
$ErrorActionPreference = 'Stop'
# The launching shell can supply PS 7 paths to Windows PowerShell. Resolve
# built-ins and service modules only from the inbox Windows module directory.
$env:PSModulePath = "$PSHOME\Modules"
$ProgressPreference = 'SilentlyContinue'
$action = '__ACTION__'
$sid = '__USER__'
$expected = '__REVISION__'
$selected = @('__CLIENTS__'.Split(',') | Where-Object { $_ })
$before = @('__BEFORE__'.Split(',') | Where-Object { $_ })
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$program = Join-Path $programFiles 'Filo'
$privateRoot = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Filo'
$state = Join-Path $privateRoot 'service'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.User.Value -cne $sid) { exit 11 }
$admin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($action -notin @('Discover','Validate') -and !$admin) { exit 11 }

function Assert-LocalFile([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected link'
    }
}

function Assert-CurrentInstallation {
    $service = Get-Service -Name Filo -ErrorAction SilentlyContinue
    if (!$expected) {
        if ($service -or (Test-Path -LiteralPath (Join-Path $program 'manifest.json'))) { exit 12 }
    } else {
        if (!$service) { exit 12 }
        $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Filo'
        $settings = Get-ItemProperty -LiteralPath $key
        $params = Get-ItemProperty -LiteralPath ($key + '\Parameters')
        if ($settings.ObjectName -ne 'LocalSystem' -or
            $settings.ImagePath.Trim('"') -ne (Join-Path $program 'bin\nssm.exe') -or
            $params.Application.Trim('"') -ne (Join-Path $program 'bin\filo.exe') -or
            $params.AppDirectory.Trim('"') -ne $program) { exit 12 }
        $manifestPath = Join-Path $program 'manifest.json'
        foreach ($p in @($program,$manifestPath,(Join-Path $program 'bin'),$params.Application.Trim('"'),$settings.ImagePath.Trim('"'))) {
            Assert-LocalFile $p
        }
        $installed = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($installed.revision -cne $expected) { exit 12 }
    }
    $config = Join-Path $state 'config.json'
    if (Test-Path -LiteralPath $config) {
        foreach ($p in @($privateRoot,$state,$config)) { Assert-LocalFile $p }
        $record = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($record.desktopSid -cne $sid -or $record.layoutVersion -ne 1) { exit 11 }
        $sources = @(if ($record.sources) { $record.sources } else { 'codex-desktop' })
        $sources = @($sources | ForEach-Object {
            if ($_ -eq 'deepseek-desktop') { 'deepseek-harness' }
            elseif ($_ -eq 'opencode-admin') { 'opencode' }
            else { $_ }
        } | Sort-Object -Unique)
        if (($sources -join ',') -cne (($before | Sort-Object) -join ',')) { exit 12 }
        return $record
    }
    if ($expected -or $before.Count) { exit 12 }
}

function Send-Pairing($Config) {
    $file = Join-Path $state 'token'
    Assert-LocalFile $file
    $value = [IO.File]::ReadAllText($file).Trim()
    if ($value -notmatch '^[0-9a-fA-F]{64}$') { exit 15 }
    $mode = [string]$Config.transport
    $route = ''
    $identityPath = Join-Path $state 'tailcat.json'
    if ($mode -in @('tailcat','both') -and (Test-Path -LiteralPath $identityPath)) {
        Assert-LocalFile $identityPath
        $route = ([IO.File]::ReadAllText($identityPath) | ConvertFrom-Json).Address
        if ($route -cnotmatch '^tc[A-Za-z0-9_-]{88,238}$') { exit 15 }
    }
    # Transfer only on the one-time current-user pipe, with no impersonation.
    $peer = [IO.Pipes.NamedPipeClientStream]::new('.', 'Agora-Filo-__PIPE__',
        [IO.Pipes.PipeDirection]::Out, [IO.Pipes.PipeOptions]::None,
        [Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        $peer.Connect(5000)
        $bytes = [Text.Encoding]::ASCII.GetBytes(([string]$Config.bind + '|' + [int]$Config.port + '|' + $value + '|' + $route + '|' + $mode))
        $peer.Write($bytes,0,$bytes.Length)
        $peer.Flush()
    } finally { $peer.Dispose() }
}

function Invoke-FiloManager {
    if ($action -notin @('Discover','Validate')) {
        $config = Assert-CurrentInstallation
        if ($action -eq 'Pair') { Send-Pairing $config; return }
        if ($action -in @('Start','Stop','Restart')) {
            $service = Get-Service -Name Filo
            if ($action -ne 'Start') {
                if ($service.Status -ne 'Running') { exit 12 }
                Stop-Service -InputObject $service -NoWait
                $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
            }
            if ($action -ne 'Stop') {
                $service.Refresh()
                if ($service.Status -ne 'Stopped') { exit 12 }
                Start-Service -InputObject $service
                $service.WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
            }
            return
        }
    }
    if ($action -notin @('Discover','Validate','Install','Configure','Upgrade','Uninstall')) { exit 12 }
    $zipPath = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__FILE__'))
    $stageRoot = if ($admin) { $programFiles } else { [IO.Path]::GetTempPath() }
    $stage = Join-Path $stageRoot ('Agora-Filo-' + [guid]::NewGuid().ToString('N'))
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $inputFile = [IO.File]::OpenRead($zipPath)
    try {
        # Hash and extract the very same handle. Never execute files in the caller's staging area.
        if ($inputFile.Length -gt 128MB) { exit 13 }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $digest = [BitConverter]::ToString($sha.ComputeHash($inputFile)).Replace('-','') }
        finally { $sha.Dispose() }
        if ($digest -cne '__HASH__') { exit 13 }
        $inputFile.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($inputFile,[IO.Compression.ZipArchiveMode]::Read)
        try {
            if (Test-Path -LiteralPath $stage) { exit 13 }
            $null = New-Item -ItemType Directory -Path $stage
            [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive,$stage)
        } finally { $archive.Dispose() }
    } finally { $inputFile.Dispose() }

    $entry = Join-Path $stage 'filo-windows-__TARGET__\Install-Filo.ps1'
    if ($action -eq 'Discover') {
        $rows = @(& $entry -ListClients 3>$null 4>$null 6>$null)
        foreach ($row in $rows) {
            if ($row.Supported -and $row.Id.EndsWith((':' + $sid))) {
                [Console]::WriteLine($row.Id.Split(':')[0])
            }
        }
        return
    }
    $options = @{}
    if ($action -eq 'Uninstall') {
        $options.Uninstall = $true
        $options.KeepSettings = $true
    } elseif ($action -eq 'Upgrade') {
        $options.ReuseClients = $true
    } else {
        if (!$selected.Count) { exit 12 }
        $options.Clients = @($selected | ForEach-Object { $_ + ':' + $sid })
        # Older bundles still present a second Windows transport. Keep it
        # scoped to the selected account and the single OpenCode CLI choice.
        if ($selected -contains 'opencode') {
            $legacy = 'opencode-admin:' + $sid
            $rows = @(& $entry -ListClients 3>$null 4>$null 6>$null)
            if ($rows | Where-Object { $_.Supported -and $_.Id -ceq $legacy }) { $options.Clients += $legacy }
        }
        if ($action -eq 'Validate') { $options.ValidateOnly = $true }
    }
    # Filo normally prints the token on success. It must never reach a log, exception or stdout.
    & $entry @options *> $null
}

$stage = $null
try {
    . Invoke-FiloManager
    $code = 0
} catch {
    $code = 14
} finally {
    if ($stage) {
        $parent = [IO.Path]::GetFullPath($stageRoot).TrimEnd('\')
        $full = [IO.Path]::GetFullPath($stage)
        if ([IO.Path]::GetDirectoryName($full) -eq $parent -and
            [IO.Path]::GetFileName($full) -cmatch '^Agora-Filo-[0-9a-f]{32}$' -and
            (Test-Path -LiteralPath $full)) {
            Assert-LocalFile $full
            Remove-Item -LiteralPath $full -Force -Recurse -ErrorAction SilentlyContinue
        }
    }
}
exit $code
