function Find-CelesteFolder([string]$Requested) {
    if ($Requested) { return [IO.Path]::GetFullPath($Requested) }
    if ($env:CELESTE_PATH -and (Test-Path -LiteralPath (Join-Path $env:CELESTE_PATH 'Celeste.dll'))) { return [IO.Path]::GetFullPath($env:CELESTE_PATH) }
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    $libraries = @()
    if ($steam) {
        $libraries += $steam
        $folders = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $folders) {
            foreach ($match in [regex]::Matches((Get-Content -LiteralPath $folders -Raw), '"path"\s+"([^"]+)"')) { $libraries += $match.Groups[1].Value.Replace('\\','\') }
        }
    }
    foreach ($library in $libraries) {
        $candidate = Join-Path $library 'steamapps\common\Celeste'
        if (Test-Path -LiteralPath (Join-Path $candidate 'Celeste.dll')) { return [IO.Path]::GetFullPath($candidate) }
    }
    throw 'Cannot find Everest automatically. Specify -CelestePath pointing to the folder containing Celeste.dll.'
}
