param([Parameter(Mandatory=$true)][string]$JobPath)
$ErrorActionPreference = 'Stop'
$OutputEncoding = [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$jobFile = [System.IO.Path]::GetFullPath($JobPath)
$taskFolder = Split-Path -Parent $jobFile
$statusFile = Join-Path $taskFolder 'status.json'
try {
    $runtime = Join-Path $PSScriptRoot 'runtime\dotnet.exe'
    $worker = Join-Path $PSScriptRoot 'worker\CelesteAutoRecord.Cli.dll'
    $consoleLog = Join-Path $taskFolder ('worker-console-' + $PID + '.log')
    & $runtime $worker process-job $jobFile 2>&1 | Tee-Object -FilePath $consoleLog | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) { throw "Video processor exited ($LASTEXITCODE). See $consoleLog." }
    exit 0
} catch {
    $status = if (Test-Path -LiteralPath $statusFile) { Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json } else { $null }
    if ($null -eq $status -or $status.State -ne 'failed') {
        $failure = @{State='failed'; ProcessId=0; Updated=[DateTimeOffset]::UtcNow.ToString('O'); Error=$_.Exception.Message}
        $temporary = $statusFile + '.launcher.tmp'
        [System.IO.File]::WriteAllText($temporary,($failure | ConvertTo-Json))
        Move-Item -LiteralPath $temporary -Destination $statusFile -Force
    }
    exit 1
}
