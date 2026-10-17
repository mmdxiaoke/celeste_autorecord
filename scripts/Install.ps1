param([string]$CelestePath, [ValidatePattern('^$|^-beta\.\d+$')][string]$PackageSuffix = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Find-Celeste.ps1')
$CelestePath = Find-CelesteFolder $CelestePath
$gameRoot = [System.IO.Path]::GetFullPath($CelestePath)
if (-not (Test-Path -LiteralPath (Join-Path $gameRoot 'Celeste.dll'))) { throw 'Choose an Everest game folder containing Celeste.dll.' }
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$metadata = Get-Content -LiteralPath (Join-Path $projectRoot 'mod\everest.yaml') -Raw
$versionMatch = [regex]::Match($metadata, '(?m)^\s+Version:\s*(\d+\.\d+\.\d+)\s*$')
if (-not $versionMatch.Success) { throw 'Missing package version in everest.yaml.' }
$packageName = 'CelesteAutoRecord-' + $versionMatch.Groups[1].Value + $PackageSuffix + '.zip'
$package = Join-Path $projectRoot ('dist\' + $packageName)
if (-not (Test-Path -LiteralPath $package)) { throw 'Build the package first.' }
$mods = Join-Path $gameRoot 'Mods'
New-Item -ItemType Directory -Force -Path $mods | Out-Null
# Retain a recoverable copy before replacing an installed release. Only this
# project's versioned packages are moved, so Everest cannot load two releases.
$previous = @(Get-ChildItem -LiteralPath $mods -File | Where-Object { $_.Name -match '^CelesteAutoRecord-\d+\.\d+\.\d+(-beta\.\d+)?\.zip$' })
$backup = Join-Path $projectRoot ('artifacts\install-backups\' + [Guid]::NewGuid().ToString('N'))
if ($previous.Count -gt 0) { New-Item -ItemType Directory -Path $backup -Force | Out-Null }
$installed = Join-Path $mods $packageName
$pending = $installed + '.tmp'
Copy-Item -LiteralPath $package -Destination $pending -Force
try {
    foreach ($file in $previous) { Move-Item -LiteralPath $file.FullName -Destination (Join-Path $backup $file.Name) }
    Move-Item -LiteralPath $pending -Destination $installed -Force
} catch {
    foreach ($file in $previous) {
        $saved = Join-Path $backup $file.Name
        if (Test-Path -LiteralPath $saved) { Move-Item -LiteralPath $saved -Destination $file.FullName -Force }
    }
    throw
}
Write-Output "Installed package: $installed"
Write-Output 'Installed. Restart Celeste, then open Mod Options → AutoRecord → Configure.'
