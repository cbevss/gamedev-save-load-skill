<#
.SYNOPSIS
Installs, updates or removes the gamedev-save-load Claude Code skill.
.DESCRIPTION
Copies files from this checkout only. Nothing is downloaded. Works in Windows PowerShell 5.1 and PowerShell 7.
.PARAMETER Project
Use <Project>\.claude\skills instead of the personal skills directory.
.PARAMETER Status
Show the installed version and any local changes.
.PARAMETER Uninstall
Remove an installation made by this script.
.PARAMETER Force
Replace or remove a modified, newer or unrecognised copy. It is backed up first.
.PARAMETER DryRun
Print what would happen and change nothing.
#>
[CmdletBinding()]
param([string]$Project, [switch]$Status, [switch]$Uninstall, [switch]$Force, [switch]$DryRun)
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$Name = 'gamedev-save-load'
$SourceUrl = 'https://github.com/cbevss/gamedev-save-load-skill'
$Payload = 'SKILL.md', 'LICENSE', 'references', 'examples', 'scripts', 'assets'
$Marker = '.skill-install'
$BuildDirs = '__pycache__', 'node_modules', 'target', 'bin', 'obj'

$src = $PSScriptRoot
if ($Project) {
    if (-not (Test-Path -LiteralPath $Project -PathType Container)) { Write-Host "error: no such directory: $Project"; exit 2 }
    $base = Join-Path (Resolve-Path -LiteralPath $Project).ProviderPath '.claude'
} elseif ($env:CLAUDE_CONFIG_DIR) { $base = $env:CLAUDE_CONFIG_DIR }
else { $base = Join-Path $env:USERPROFILE '.claude' }
$skills = Join-Path $base 'skills'
$dest = Join-Path $skills $Name
$markerPath = Join-Path $dest $Marker

function Get-RelativeFile([string]$Root) {
    $full = (Get-Item -LiteralPath $Root -Force).FullName.TrimEnd('\', '/')
    $paths = @(Get-ChildItem -LiteralPath $full -Recurse -File -Force | Where-Object { $_.Name -ne $Marker } |
        ForEach-Object { $_.FullName.Substring($full.Length + 1).Replace('\', '/') })
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    return , $paths
}
function Get-Hash([string]$Path) {
    # .NET instead of Get-FileHash, which is missing when Windows PowerShell inherits PowerShell 7's module path.
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try { ([System.BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}
function Stop-Refused([string]$Reason) {
    Write-Host "refused: $Reason"
    $changes | ForEach-Object { Write-Host "  $_" }
    Write-Host 'Nothing was changed. Re-run with -Force to back it up and continue.'
    exit 3
}
function Backup-Existing {
    $target = Join-Path $base ("skill-backups/$Name/{0}-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $PID)
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Move-Item -LiteralPath $dest -Destination $target
    Write-Host "backed up the previous copy to $target"
}

$m = [regex]::Match([IO.File]::ReadAllText((Join-Path $src 'SKILL.md')), '(?m)^  version: *"?([0-9]+\.[0-9]+\.[0-9]+)"? *\r?$')
if (-not $m.Success) { Write-Host 'error: no metadata.version in SKILL.md'; exit 1 }
$newVersion = $m.Groups[1].Value

# state: absent | link | foreign | managed
$state = 'absent'; $installedVersion = $null; $recorded = @{}; $changes = @()
if (Test-Path -LiteralPath $dest) {
    if ((Get-Item -LiteralPath $dest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { $state = 'link' }
    else {
        $state = 'foreign'
        if (Test-Path -LiteralPath $markerPath) {
            $lines = [IO.File]::ReadAllLines($markerPath)
            if ($lines -contains "name=$Name") {
                $state = 'managed'
                foreach ($line in $lines) {
                    if ($line -match '^version=(.+)$') { $installedVersion = $Matches[1] }
                    elseif ($line -match '^([0-9a-f]{64})  (.+)$') { $recorded[$Matches[2]] = $Matches[1] }
                }
            }
        }
    }
}
if ($state -eq 'link') { Write-Host "refused: $dest is a link; remove or repoint it yourself."; exit 3 }
if ($state -eq 'managed') {
    $present = Get-RelativeFile $dest
    foreach ($f in $present) {
        if (-not $recorded.ContainsKey($f)) { $changes += "added     $f" }
        elseif ($recorded[$f] -ne (Get-Hash (Join-Path $dest $f))) { $changes += "modified  $f" }
    }
    foreach ($f in $recorded.Keys) { if ($present -notcontains $f) { $changes += "deleted   $f" } }
}

if ($Status) {
    if ($state -eq 'absent') { Write-Host "$Name is not installed at $dest" }
    elseif ($state -eq 'foreign') { Write-Host "$dest exists but was not installed by this script" }
    else {
        Write-Host "$Name $installedVersion installed at $dest"
        if ($changes) { Write-Host 'local changes:'; $changes | ForEach-Object { Write-Host "  $_" } } else { Write-Host 'no local changes' }
    }
    Write-Host "this checkout: $newVersion"
    exit 0
}

if ($Uninstall) {
    if ($state -eq 'absent') { Write-Host "$Name is not installed at $dest"; exit 0 }
    if (-not $Force) {
        if ($state -eq 'foreign') { Stop-Refused "$dest was not installed by this script." }
        if ($changes) { Stop-Refused 'the installed copy has local changes:' }
    }
    if ($DryRun) { Write-Host "would remove $dest"; exit 0 }
    if ($state -eq 'foreign' -or $changes) { Backup-Existing } else { Remove-Item -LiteralPath $dest -Recurse -Force }
    Write-Host "removed $Name from $skills"
    exit 0
}

if (-not $Force) {
    if ($state -eq 'foreign') { Stop-Refused "$dest exists and was not installed by this script." }
    if ($changes) { Stop-Refused 'the installed copy has local changes:' }
    if ($state -eq 'managed' -and [version]$newVersion -lt [version]$installedVersion) { Stop-Refused "installed version $installedVersion is newer than $newVersion." }
}
if ($DryRun) { Write-Host "would install $Name $newVersion to $dest (currently: $state)"; exit 0 }

New-Item -ItemType Directory -Force -Path $skills | Out-Null
$stage = Join-Path $base ('.skill-staging.' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$stagedSkill = Join-Path $stage $Name
New-Item -ItemType Directory -Force -Path $stagedSkill | Out-Null
try {
    foreach ($item in $Payload) {
        $from = Join-Path $src $item
        if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination $stagedSkill -Recurse }
    }
    # Build output is never part of the skill.
    Get-ChildItem -LiteralPath $stagedSkill -Recurse -Directory -Force | Where-Object { $BuildDirs -contains $_.Name } |
        Sort-Object { $_.FullName.Length } -Descending | ForEach-Object { if (Test-Path -LiteralPath $_.FullName) { Remove-Item -LiteralPath $_.FullName -Recurse -Force } }
    $out = @("name=$Name", "version=$newVersion", "source=$SourceUrl")
    foreach ($f in (Get-RelativeFile $stagedSkill)) { $out += '{0}  {1}' -f (Get-Hash (Join-Path $stagedSkill $f)), $f }
    [IO.File]::WriteAllText((Join-Path $stagedSkill $Marker), (($out -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
    $previous = Join-Path $stage 'previous'
    if ($state -eq 'foreign' -or $changes) { Backup-Existing }
    elseif ($state -eq 'managed') { Move-Item -LiteralPath $dest -Destination $previous }
    try { Move-Item -LiteralPath $stagedSkill -Destination $dest }
    catch { if (Test-Path -LiteralPath $previous) { Move-Item -LiteralPath $previous -Destination $dest }; throw }
} finally { if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force } }
Write-Host "installed $Name $newVersion to $dest"
Write-Host "Invoke it with /$Name, or describe a matching task and Claude can load it itself."
