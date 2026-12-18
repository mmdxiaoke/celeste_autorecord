[CmdletBinding()]
param(
    [Parameter(Position=0)]
    [string]$OutputDirectory = (Join-Path ([Environment]::GetFolderPath('MyVideos')) 'CelesteAutoRecord'),
    [string]$Sid = ''
)
# Local, read-only diagnostic. Never load OBS settings or run a job.
$ErrorActionPreference = 'Stop'
$root = Get-Item -LiteralPath $OutputDirectory -Force
if ($root.Name -ne '.autorecord') {
    $root = Get-Item -LiteralPath (Join-Path $root.FullName '.autorecord') -Force
}
function Read-RecordingJson([string]$FileName) {
    Get-Content -Raw -Encoding UTF8 -LiteralPath $FileName | ConvertFrom-Json
}
function Get-ShortId([string]$Id) {
    if ($Id -match '^[0-9a-f]{32}$') { return $Id.Substring(0,8) }
    return '-'
}
function Get-ClipSeconds($Clips) {
    $sum = 0.0
    foreach ($clip in $Clips) { $sum += [Math]::Max(0.0, ([double]$clip.RequestedEnd - [double]$clip.Start)) }
    [Math]::Round($sum,3)
}
$records = foreach ($folder in Get-ChildItem -LiteralPath $root.FullName -Force -Directory) {
    if ($folder.Name -notmatch '^[0-9a-f]{32}$' -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
    $path = Join-Path $folder.FullName 'session.json'
    $backup = $false
    try {
        try { $run = Read-RecordingJson $path }
        catch { $backup = $true; $run = Read-RecordingJson ($path + '.bak') }
        if ($null -eq $run -or $run.Id -ne $folder.Name) { throw 'Manifest mismatch' }
        $raw = Join-Path $folder.FullName 'raw'
        $files = @()
        if (Test-Path -LiteralPath $raw -PathType Container) {
            $files = @(Get-ChildItem -File -LiteralPath $raw -Recurse -Force |
                Where-Object { $_.Extension -in '.mkv','.mp4','.flv','.mov','.ts','.avi' -and $_.Length -gt 0 })
        }
        $practice = @($run.ExcludedIntervals | Where-Object { $_.Reason -eq 'speedrun-state' })
        $telescope = @($run.ExcludedIntervals | Where-Object { $_.Reason -eq 'telescope' })
        $maps = @($run.Maps | Where-Object { $null -ne $_ })
        if ($maps.Count -eq 0) { $maps = @([pscustomobject]@{Sid='(未登记地图)'}) }
        foreach ($map in $maps) {
            if ($Sid -and $map.Sid -ne $Sid) { continue }
            $local = @($map.Attempts | Where-Object { $_.Clip -and $_.Clip.SourceRunId -eq $run.Id -and $_.Clip.RequestedEnd -gt $_.Clip.Start } | ForEach-Object { $_.Clip })
            $status = $null
            $task = '无任务'
            if ($map.Id -match '^[0-9a-f]{32}$') {
                $job = Join-Path $folder.FullName "jobs\$($map.Id)"
                if (Test-Path -LiteralPath (Join-Path $job 'job.json')) { $task = '有任务，无状态' }
                $stateFile = Join-Path $job 'status.json'
                if (Test-Path -LiteralPath $stateFile) {
                    try { $status = Read-RecordingJson $stateFile; $task = $status.State }
                    catch { $task = '状态不可读' }
                }
            }
            $note = @()
            if ($backup) { $note += '读取了备份，内容可能较旧' }
            if ($run.Schema -ne 2) { $note += '旧版清单，需单独检查' }
            if (!$files.Count) { $note += '未找到非空原片' }
            if ($map.PendingContinuationEntry) { $note += '待选择续录路线' }
            if ($map.IncompleteEnding) { $note += '练习中或复活前结束' }
            if ($map.SeparateRecording) { $note += '已选择单独录制' }
            if ($map.Completed -and $run.Schema -eq 2 -and !$local.Count) {
                if ($map.PrefixClips.Count) { $note += '只有历史区间，本次无有效区间' }
                else { $note += '本次无有效区间' }
            }
            if ($map.Completed -and $local.Count -and $status.RemovedBlackSeconds -gt 0) { $note += '发生过黑帧裁剪，需对照原片' }
            if ($map.Completed -and $local.Count -and !$map.PendingContinuationEntry -and $task -eq '无任务') { $note += '已结束但未发现后台任务' }
            [pscustomobject][ordered]@{
                时间 = ([DateTimeOffset]$run.Created).ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss')
                地图 = $map.Sid
                录像 = Get-ShortId $run.Id
                地图编号 = Get-ShortId $map.Id
                上次录像 = Get-ShortId $map.PreviousRunId
                原片文件数 = $files.Count
                原片已关闭 = $run.RecordingStopped
                本次区间数 = $local.Count
                本次判定秒数 = Get-ClipSeconds $local
                各次保留帧数 = (@($map.SourceAudit.Visits | Where-Object { $_ } | ForEach-Object { "$(Get-ShortId $_.RunId)=$($_.KeptFrames)" }) -join ', ')
                历史判定秒数 = Get-ClipSeconds $map.PrefixClips
                练习排除段数 = $practice.Count
                望远镜排除段数 = $telescope.Count
                手动结束 = $map.UserFinished
                不完整标记 = $map.Partial
                任务 = $task
                全片黑帧裁剪秒数 = $status.RemovedBlackSeconds
                成片秒数 = $status.FinalSeconds
                提示 = $note -join '，'
            }
        }
    } catch { Write-Warning "无法完整读取录像 $($folder.Name)，请保留清单和原片。" }
}
if (!$records) { Write-Warning '未找到匹配的录像，请核对输出目录和地图。' }
$records | Sort-Object 时间 | Format-List
