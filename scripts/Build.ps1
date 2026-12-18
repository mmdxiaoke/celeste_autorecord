param(
    [string]$CelestePath,
    [string]$MediaDirectory,
    [switch]$RunTests,
    [switch]$RunGameTests,
    [switch]$WithoutMedia,
    [ValidatePattern('^$|^-beta\.\d+$')][string]$PackageSuffix = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Find-Celeste.ps1')
$CelestePath = Find-CelesteFolder $CelestePath
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnetPath = Join-Path $projectRoot '.tools\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnetPath)) { $dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source }
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.tools\cli'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$configPath = Join-Path $projectRoot 'NuGet.Config'
$metadata = Get-Content -LiteralPath (Join-Path $projectRoot 'mod\everest.yaml') -Raw
$versionMatch = [regex]::Match($metadata, '(?m)^\s+Version:\s*(\d+\.\d+\.\d+)\s*$')
if (-not $versionMatch.Success) { throw 'Missing package version in everest.yaml.' }
$version = $versionMatch.Groups[1].Value
function Run-Dotnet([string[]]$arguments) {
    & $dotnetPath @arguments
    if ($LASTEXITCODE -ne 0) { throw "Build step failed: $($arguments[0])" }
}
Push-Location $projectRoot
try {
    foreach ($name in @('src/CelesteAutoRecord.Mod','src/CelesteAutoRecord.Cli','tests/CelesteAutoRecord.Tests','tests/CelesteAutoRecord.GameTests')) {
        $project = Join-Path $projectRoot "$name/$([System.IO.Path]::GetFileName($name)).csproj"
        Run-Dotnet @('restore',$project,'--configfile',$configPath)
        Run-Dotnet @('build',$project,'--no-restore','-c','Release',"-p:CelestePath=$CelestePath")
    }
    if (-not $WithoutMedia) {
        if (-not $MediaDirectory) { throw 'Specify -MediaDirectory containing ffmpeg.exe, ffprobe.exe, and any required DLLs.' }
        foreach ($file in @('ffmpeg.exe','ffprobe.exe')) { if (-not (Test-Path -LiteralPath (Join-Path $MediaDirectory $file))) { throw "Missing media tool: $file" } }
    }
    if ($RunTests) {
        if (-not $MediaDirectory) { throw 'Tests require -MediaDirectory.' }
        Run-Dotnet @('run','--no-build','--no-restore','--project','tests/CelesteAutoRecord.Tests','-c','Release','--',$MediaDirectory)
        & (Join-Path $projectRoot 'tests\Setup.Tests.ps1')
    }
    # A unique staging directory avoids changing a previously delivered package.
    $stage = Join-Path $projectRoot ('.tools\package-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'tools'),(Join-Path $stage 'recovery'),(Join-Path $stage 'tools\worker'),(Join-Path $stage 'tools\runtime') | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot 'src\CelesteAutoRecord.Mod\bin\Release\net8.0\CelesteAutoRecord.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $projectRoot 'mod\everest.yaml') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $projectRoot 'mod\Dialog') -Destination $stage -Recurse
    Copy-Item -LiteralPath (Join-Path $projectRoot 'mod\tools\Inspect-AutoRecord.ps1') -Destination (Join-Path $stage 'recovery')
    foreach ($file in @('README.md','LICENSE','THIRD_PARTY.md','docs\TESTING.md')) { Copy-Item -LiteralPath (Join-Path $projectRoot $file) -Destination $stage }
    foreach ($scriptName in @('Configure.ps1','Library.ps1','Setup.ps1','ProcessVideo.ps1','RemoveBlackFrames.ps1')) {
        $script = Get-Content -LiteralPath (Join-Path $projectRoot ('mod\tools\' + $scriptName)) -Raw -Encoding UTF8
        [System.IO.File]::WriteAllText((Join-Path $stage ('tools\' + $scriptName)),$script,(New-Object System.Text.UTF8Encoding($true)))
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src\CelesteAutoRecord.Cli\bin\Release\net8.0') -File) {
        if ($file.Extension -in @('.exe','.dll','.json')) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $stage 'recovery')
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $stage 'tools\worker')
        }
    }
    # Bundle a private Windows runtime so users need no system .NET installation.
    $runtimeRoot = Split-Path -Parent $dotnetPath
    $runtimeVersion = Get-ChildItem -LiteralPath (Join-Path $runtimeRoot 'shared\Microsoft.NETCore.App') -Directory |
        Where-Object { $_.Name -match '^8\.0\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (-not $runtimeVersion) { throw 'The package requires a Windows x64 .NET 8 runtime beside dotnet.exe.' }
    $privateRuntime = Join-Path $stage 'tools\runtime'
    Copy-Item -LiteralPath $dotnetPath -Destination $privateRuntime
    New-Item -ItemType Directory -Force -Path (Join-Path $privateRuntime 'host\fxr'),(Join-Path $privateRuntime 'shared\Microsoft.NETCore.App') | Out-Null
    Copy-Item -LiteralPath (Join-Path $runtimeRoot ('host\fxr\' + $runtimeVersion.Name)) -Destination (Join-Path $privateRuntime 'host\fxr') -Recurse
    Copy-Item -LiteralPath $runtimeVersion.FullName -Destination (Join-Path $privateRuntime 'shared\Microsoft.NETCore.App') -Recurse
    foreach ($license in @('LICENSE.txt','ThirdPartyNotices.txt')) {
        if (Test-Path -LiteralPath (Join-Path $runtimeRoot $license)) { Copy-Item -LiteralPath (Join-Path $runtimeRoot $license) -Destination $privateRuntime }
    }
    if (-not $WithoutMedia) {
        foreach ($file in Get-ChildItem -LiteralPath $MediaDirectory -File) {
            if ($file.Extension -eq '.dll' -or $file.Name -in @('ffmpeg.exe','ffprobe.exe')) { Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $stage 'tools') }
        }
        $licensePath = Join-Path $MediaDirectory 'FFmpeg-LICENSE.txt'
        if (-not (Test-Path -LiteralPath $licensePath)) { $licensePath = Join-Path (Split-Path $MediaDirectory -Parent) 'LICENSE.txt' }
        if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) { throw 'Full package requires FFmpeg-LICENSE.txt in the media folder or LICENSE.txt in its parent.' }
        Copy-Item -LiteralPath $licensePath -Destination (Join-Path $stage 'tools\FFmpeg-LICENSE.txt')
        $mediaVersion = & (Join-Path $MediaDirectory 'ffmpeg.exe') -version
        [System.IO.File]::WriteAllLines((Join-Path $stage 'tools\FFmpeg-build.txt'),$mediaVersion)
    }
    $dist = Join-Path $projectRoot 'dist'
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    $suffix = if ($WithoutMedia) { '-no-media' } else { '' }
    $package = Join-Path $dist "CelesteAutoRecord-$version$PackageSuffix$suffix.zip"
    # Create canonical ZIP paths instead of PowerShell 5's backslash entries.
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    $pendingPackage = $package + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $archive = [System.IO.Compression.ZipFile]::Open($pendingPackage, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $stage -File -Recurse) {
            $entryName = $file.FullName.Substring($stage.Length + 1).Replace('\','/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$file.FullName,$entryName,[System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $archive.Dispose() }
    if ($RunTests -or $RunGameTests) {
        Run-Dotnet @('run','--no-build','--no-restore','--project','tests/CelesteAutoRecord.GameTests','-c','Release','--',$CelestePath,$projectRoot,$pendingPackage)
    }
    Move-Item -LiteralPath $pendingPackage -Destination $package -Force
    Write-Output "Package: $package"
    Get-FileHash -LiteralPath $package -Algorithm SHA256
} finally { Pop-Location }
