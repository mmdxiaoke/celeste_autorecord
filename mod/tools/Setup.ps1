function Get-AutoRecordObsConfigPath {
    foreach ($process in @(Get-Process obs64 -ErrorAction SilentlyContinue)) {
        if ($process.Path) {
            $portable = [IO.Path]::GetFullPath((Join-Path (Split-Path $process.Path -Parent) '..\..\config\obs-studio\plugin_config\obs-websocket\config.json'))
            if (Test-Path -LiteralPath $portable) { return $portable }
        }
    }
    return (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'obs-studio\plugin_config\obs-websocket\config.json')
}
function Read-AutoRecordObsConfig([string]$Path) {
    if (Test-Path -LiteralPath $Path) { return (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json) }
    return $null
}
function Enable-AutoRecordObsServer([string]$Path) {
    if (Get-Process obs64,obs32,obs -ErrorAction SilentlyContinue) { throw '请先完全退出 OBS，再点击启用连接，防止 OBS 覆盖设置。' }
    $saved = Read-AutoRecordObsConfig $Path
    $values = [ordered]@{}
    if ($saved) { foreach ($property in $saved.PSObject.Properties) { $values[$property.Name] = $property.Value } }
    $values.server_enabled = $true
    if (-not $values.server_port) { $values.server_port = 4455 }
    $values.auth_required = $true
    if (-not $values.server_password) {
        $bytes = New-Object byte[] 24
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $random.GetBytes($bytes) } finally { $random.Dispose() }
        $values.server_password = [Convert]::ToBase64String($bytes)
    }
    $values.first_load = $false
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path))) | Out-Null
    if (Test-Path -LiteralPath $Path) { Copy-Item -LiteralPath $Path -Destination ($Path + '.autorecord-backup-' + [Guid]::NewGuid().ToString('N')) }
    [IO.File]::WriteAllText(($Path + '.tmp'), ($values | ConvertTo-Json -Depth 20), (New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath ($Path + '.tmp') -Destination $Path -Force
    return (Read-AutoRecordObsConfig $Path)
}
