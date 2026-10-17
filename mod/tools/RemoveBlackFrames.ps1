param(
    [string]$JobPath,
    [string]$InputPath,
    [string]$OutputPath,
    [string]$ConfigPath
)
$ErrorActionPreference = 'Stop'
$runtime = Join-Path $PSScriptRoot 'runtime\dotnet.exe'
$worker = Join-Path $PSScriptRoot 'worker\CelesteAutoRecord.Cli.dll'
if ($JobPath) {
    # Processing a job includes assembly, black cleanup, validation and safe publish.
    & (Join-Path $PSScriptRoot 'ProcessVideo.ps1') -JobPath $JobPath
    exit $LASTEXITCODE
}
if (-not $InputPath -or -not $OutputPath) { throw 'Specify -InputPath and a separate -OutputPath, or -JobPath.' }
$arguments = @($worker,'remove-black',[System.IO.Path]::GetFullPath($InputPath),[System.IO.Path]::GetFullPath($OutputPath),
    '--ffmpeg',(Join-Path $PSScriptRoot 'ffmpeg.exe'),'--ffprobe',(Join-Path $PSScriptRoot 'ffprobe.exe'))
if ($ConfigPath) { $arguments += @('--config',[System.IO.Path]::GetFullPath($ConfigPath)) }
& $runtime @arguments
exit $LASTEXITCODE
