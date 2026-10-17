$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$evidence=Join-Path $projectRoot ('artifacts\setup-tests\'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $evidence -Force | Out-Null
foreach ($file in @('mod\tools\Configure.ps1','mod\tools\Setup.ps1','mod\tools\ProcessVideo.ps1','mod\tools\RemoveBlackFrames.ps1','scripts\Build.ps1','scripts\Install.ps1','scripts\Find-Celeste.ps1')) {
    $tokens=$null; $errors=$null
    [Management.Automation.Language.Parser]::ParseFile((Join-Path $projectRoot $file),[ref]$tokens,[ref]$errors) | Out-Null
    if ($errors.Count) { throw ($errors | Out-String) }
}
. (Join-Path $projectRoot 'mod\tools\Setup.ps1')
# Simulate OBS process lookup; never touch the real OBS configuration.
function Get-Process { param($Name,$ErrorAction) return @() }
$fixture=Join-Path $evidence 'obs.json'
[IO.File]::WriteAllText($fixture,'{"server_enabled":false,"server_port":4466,"auth_required":false,"custom_field":{"kept":true}}')
$enabled=Enable-AutoRecordObsServer $fixture
if (-not $enabled.server_enabled -or -not $enabled.auth_required -or $enabled.server_password.Length -lt 20 -or $enabled.server_port -ne 4466 -or -not $enabled.custom_field.kept) { throw 'OBS fixture configuration was not preserved/enabled securely.' }
if (@(Get-ChildItem -LiteralPath $evidence -Filter '*.autorecord-backup-*').Count -ne 1) { throw 'OBS config backup missing.' }
$password=$enabled.server_password
$enabledAgain=Enable-AutoRecordObsServer $fixture
if ($password -ne $enabledAgain.server_password) { throw 'Existing OBS password unexpectedly replaced.' }
function Get-Process { param($Name,$ErrorAction) return @([pscustomobject]@{ Name='obs64' }) }
$before=[IO.File]::ReadAllText($fixture); $blocked=$false
try { Enable-AutoRecordObsServer $fixture | Out-Null } catch { $blocked=$true }
if (-not $blocked -or [IO.File]::ReadAllText($fixture) -ne $before) { throw 'Running OBS configuration was modified.' }
[IO.File]::WriteAllText((Join-Path $evidence 'report.json'),'{"ScriptsParsed":true,"FixtureEnablePassed":true,"ExistingPasswordPreserved":true,"RunningObsBlocked":true,"RealObsModified":false}')
Write-Output "PASS setup script parsing, fixture configuration/backup and running-OBS guard. Evidence: $evidence"
