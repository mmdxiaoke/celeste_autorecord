$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = Join-Path $projectRoot '.tools\dotnet'
if (Test-Path -LiteralPath (Join-Path $destination 'dotnet.exe')) { & (Join-Path $destination 'dotnet.exe') --version; exit }
New-Item -ItemType Directory -Force -Path (Join-Path $projectRoot '.tools') | Out-Null
$release = Invoke-RestMethod -Uri 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json'
$asset = $release.releases[0].sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.zip' } | Select-Object -First 1
$archive = Join-Path $projectRoot '.tools\sdk.zip'
Invoke-WebRequest -Uri $asset.url -OutFile $archive
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash -ne $asset.hash) { throw 'Microsoft SDK checksum mismatch.' }
Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
& (Join-Path $destination 'dotnet.exe') --version
