param([Parameter(Mandatory=$true)][string]$ConfigPath,[Parameter(Mandatory=$true)][string]$MediaDirectory,[switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
[Windows.Forms.Application]::EnableVisualStyles()
$utf = New-Object System.Text.UTF8Encoding($false)
function Invoke-LibraryAction([string]$action,[string[]]$keys=@(),[bool]$keep=$false) {
    $cli = Join-Path $MediaDirectory 'worker\CelesteAutoRecord.Cli.dll'
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = Join-Path $MediaDirectory 'runtime\dotnet.exe'
    $start.Arguments = '"'+$cli+'" library --config "'+$ConfigPath+'"'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $utf
    $start.StandardErrorEncoding = $utf
    $proc = [Diagnostics.Process]::Start($start)
    try {
        $out = $proc.StandardOutput.ReadToEndAsync()
        $err = $proc.StandardError.ReadToEndAsync()
        $bytes = $utf.GetBytes((ConvertTo-Json -Compress -InputObject @{Action=$action;Keys=$keys;KeepBlack=$keep}))
        $proc.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
        $proc.StandardInput.Close()
        while (!$proc.WaitForExit(80)) { [Windows.Forms.Application]::DoEvents() }
        if ($proc.ExitCode -ne 0) { throw $err.Result.Trim() }
        return ConvertFrom-Json -InputObject $out.Result
    } finally { $proc.Dispose() }
}
$form = New-Object Windows.Forms.Form
$form.Text = '蔚蓝自动通关录像  ·  录像管理中心'
$form.Font = New-Object Drawing.Font('Microsoft YaHei UI',10)
$form.Size = New-Object Drawing.Size(1140,730)
$form.MinimumSize = New-Object Drawing.Size(970,580)
$form.StartPosition = 'CenterScreen'
$form.BackColor = [Drawing.Color]::FromArgb(244,247,251)
function New-LibraryControl($kind,$x,$y,$w,$h,$caption='') {
    $control = New-Object ("Windows.Forms."+$kind)
    $control.SetBounds($x,$y,$w,$h)
    $control.Text = $caption
    $form.Controls.Add($control)
    return $control
}
$title = New-LibraryControl Label 18 15 240 36 '录像管理中心'
$title.Font = New-Object Drawing.Font('Microsoft YaHei UI',16,[Drawing.FontStyle]::Bold)
$title.ForeColor = [Drawing.Color]::FromArgb(32,60,109)
$summary = New-LibraryControl Label 270 23 660 26
$filter = New-LibraryControl ComboBox 20 65 147 32
$filter.DropDownStyle = 'DropDownList'
$filter.Items.AddRange([object[]]@('全部录像','已完成','未完成','待续接','处理失败','待重剪','独立成片','残余录像','回收站','中断','异常'))
$filter.SelectedIndex = 0
$null = New-LibraryControl Label 182 69 78 26 '搜索地图'
$query = New-LibraryControl TextBox 260 65 220 32
$sort = New-LibraryControl ComboBox 495 65 158 32
$sort.DropDownStyle = 'DropDownList'
$sort.Items.AddRange([object[]]@('时间从早到晚','时间从晚到早','按地图分组','按占用空间'))
$sort.SelectedIndex = 0
$refresh = New-LibraryControl Button 668 62 92 34 '刷新'
$up = New-LibraryControl Button 773 62 82 34 '上移'
$down = New-LibraryControl Button 866 62 82 34 '下移'
$list = New-LibraryControl ListView 20 108 1080 362
$list.Anchor = 'Top,Bottom,Left,Right'
$list.View = 'Details'
$list.CheckBoxes = $true
$list.FullRowSelect = $true
$list.HideSelection = $false
$list.GridLines = $false
$list.ShowItemToolTips = $true
foreach ($pair in @(@('地图 / 成片',300),@('开始时间',178),@('有效区间',100),@('死亡',65),@('项目大小',110),@('状态',110),@('备注',380))) {
    $null = $list.Columns.Add($pair[0],$pair[1])
}
$note = New-LibraryControl Label 20 480 1080 46 '勾选多项按列表顺序连接。双击播放。清理和回收按整份原片计算，保留已有成片。'
$note.Anchor = 'Bottom,Left,Right'
$keep = New-LibraryControl CheckBox 20 530 195 29 '重剪时保留黑帧'
$keep.Anchor = 'Bottom,Left'
$script:items = @()
$script:busy = $false
function Show-LibraryRows {
    $list.BeginUpdate()
    try {
        $list.Items.Clear()
        $kind = $filter.Text
        $visible = $script:items | Where-Object {
            $_.Name.IndexOf($query.Text,[StringComparison]::OrdinalIgnoreCase) -ge 0 -and
            (($kind -eq '全部录像' -and $_.State -ne '回收站') -or $_.State -eq $kind -or
            ($kind -eq '残余录像' -and $_.State -in @('无区间','打金失败','已放弃','大厅')))
        }
        $order = @('Time','Time','Name','Bytes')[$sort.SelectedIndex]
        foreach ($record in ($visible | Sort-Object -Property $order,Time -Descending:($sort.SelectedIndex -in @(1,3)))) {
            $row = New-Object Windows.Forms.ListViewItem([string]$record.Name)
            $row.Tag = $record
            $row.ToolTipText = $record.Notes
            $duration = if ($record.Seconds -gt 0) { [TimeSpan]::FromSeconds($record.Seconds).ToString('hh\:mm\:ss') } else { '—' }
            $row.SubItems.AddRange([string[]]@(([DateTimeOffset]::Parse($record.Time).ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss')),$duration,
                ([string]$record.Deaths),('{0:N1} MB' -f ($record.Bytes/1MB)),$record.State,$record.Notes))
            if ($record.State -in @('处理失败','异常','中断')) { $row.ForeColor = [Drawing.Color]::Firebrick }
            if ($list.Items.Count % 2) { $row.BackColor = [Drawing.Color]::AliceBlue }
            $null = $list.Items.Add($row)
        }
    } finally { $list.EndUpdate() }
    Update-LibraryTotal
}
function Update-LibraryTotal {
    $rows = @($list.CheckedItems | ForEach-Object { $_.Tag })
    $size = ($rows | Sort-Object Group -Unique | Measure-Object Bytes -Sum).Sum
    $duration = ($rows | Measure-Object Seconds -Sum).Sum
    $summary.Text = '显示 {0} 项    已选 {1} 项    区间合计 {2}    项目占用 {3:N2} GB' -f $list.Items.Count,$rows.Count,([TimeSpan]::FromSeconds([double]$duration).ToString('hh\:mm\:ss')),($size/1GB)
}
function Move-LibraryRow([int]$delta) {
    if ($list.SelectedItems.Count -ne 1) { return }
    $item = $list.SelectedItems[0]
    $target = $item.Index+$delta
    if ($target -lt 0 -or $target -ge $list.Items.Count) { return }
    $item.Remove()
    $list.Items.Insert($target,$item)
    $item.Selected = $true
    $item.EnsureVisible()
}
function Invoke-LibraryButton([string]$action) {
    if ($script:busy) { return }
    $script:busy = $true
    try {
        $records = @($list.CheckedItems | ForEach-Object { $_.Tag })
        if (!$records.Count) { $records = @($list.SelectedItems | ForEach-Object { $_.Tag }) }
        if ($action -ne 'list' -and !$records.Count) { throw '请勾选录像。' }
        if ($action -eq 'play' -and $list.SelectedItems.Count -eq 1) { $records = @($list.SelectedItems[0].Tag) }
        if ($action -in @('open','play','raw')) {
            $r = $records[0]
            if ($action -eq 'open') { Start-Process -FilePath explorer.exe -ArgumentList ('"'+$r.Folder+'"'); return }
            $file = if ($action -eq 'play' -and $r.Final) { $r.Final } else { $r.Raw }
            if (!$file -or !(Test-Path -LiteralPath $file -PathType Leaf)) { throw '找不到可播放的视频。' }
            Start-Process -FilePath $file
            return
        }
        if ($action -in @('trash','purge','clean','cache','restore','concat','join','rename')) {
            $message = @{rename='按地图名和开始时间更名，并同步项目中的引用';trash='移至回收站（包含整个项目和原片，成片保留）';purge='永久删除选中项目的记录和原片，无法还原';clean='永久清理已通过验证的项目素材，清理后不能重剪';cache='清理可重建的视频编码缓存';restore='还原项目';concat='直接拼接，已有成片优先，重叠的历史可能重复';join='按复活点精确连接，已有的共同历史只保留一次'}[$action]
            $size = ($records | Sort-Object Group -Unique | Measure-Object Bytes -Sum).Sum
            $text = $message + [Environment]::NewLine + ('项目总大小 {0:N2} GB，实际释放量取决于可清理的文件。' -f ($size/1GB)) + [Environment]::NewLine +
                (($records | ForEach-Object { $_.Name+'  '+$_.Time }) -join [Environment]::NewLine)
            if ([Windows.Forms.MessageBox]::Show($form,$text,'确认操作','YesNo','Warning','Button2') -ne 'Yes') { return }
        }
        $form.Enabled = $false
        $form.UseWaitCursor = $true
        $note.Text = '正在读取或处理录像，请等待完成…'
        $result = $null
        if ($action -ne 'list') {
            $result = Invoke-LibraryAction $action @($records | ForEach-Object { $_.Key }) $keep.Checked
            if ($action -eq 'preview') { Start-Process -FilePath $result }
        }
        $script:items = @(Invoke-LibraryAction 'list' | ForEach-Object { $_ } | Where-Object { $_ })
        Show-LibraryRows
        $note.Text = if ($result) { '完成  '+$result } else { '勾选后按列表顺序连接。接点预览使用直接拼接顺序。双击播放，悬停查看错误。项目大小含共用素材。' }
    } catch {
        if ($CheckOnly) { throw }
        $note.Text = '操作未完成'
        [void][Windows.Forms.MessageBox]::Show($form,$_.Exception.Message,'录像管理中心')
    } finally {
        $form.Enabled = $true
        $form.UseWaitCursor = $false
        $script:busy = $false
    }
}
$filter.Add_SelectedIndexChanged({Show-LibraryRows})
$sort.Add_SelectedIndexChanged({Show-LibraryRows})
$query.Add_TextChanged({Show-LibraryRows})
$list.Add_ItemChecked({ Update-LibraryTotal })
$list.Add_DoubleClick({Invoke-LibraryButton 'play'})
$refresh.Add_Click({Invoke-LibraryButton 'list'})
$up.Add_Click({Move-LibraryRow -1})
$down.Add_Click({Move-LibraryRow 1})
$idx=0
foreach ($pair in @(@('播放','play'),@('播放原片','raw'),@('打开目录','open'),@('另存重剪','render'),@('接点预览','preview'),@('精确连接','join'),@('直接拼接','concat'),
    @('清理缓存','cache'),@('清理素材','clean'),@('移至回收站','trash'),@('还原项目','restore'),@('永久删除','purge'),@('成片更名','rename'),@('重试失败','retry'))) {
    $button = New-LibraryControl Button (20+($idx%7)*130) (568+[Math]::Floor($idx/7)*43) 120 36 $pair[0]
    $button.Anchor = 'Bottom,Left'
    $button.Tag = $pair[1]
    $button.Add_Click({Invoke-LibraryButton $this.Tag})
    $idx++
}
$form.Add_FormClosing({param($sender,$eventArgs) if ($script:busy) { $eventArgs.Cancel=$true }})
try {
    if ($CheckOnly) {
        Invoke-LibraryButton 'list'
        if ($list.Items.Count -gt 0) { $list.Items[0].Checked = $true; Update-LibraryTotal }
        $sort.SelectedIndex=2
        $filter.SelectedIndex=1
        $filter.SelectedIndex=0
        Write-Output ("PASS library rows " + $list.Items.Count)
        return
    }
    $form.Add_Shown({Invoke-LibraryButton 'list'})
    [void]$form.ShowDialog()
} finally { $form.Dispose() }
