param([Parameter(Mandatory=$true)][string]$ConfigPath, [Parameter(Mandatory=$true)][string]$MediaDirectory, [ValidateSet('None','Construct','Save')][string]$TestMode='None', [string]$ObsConfigPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Setup.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$videos = [Environment]::GetFolderPath('MyVideos')
if (-not $videos) { $videos = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Videos' }
$settings = [ordered]@{
    ObsHost = '127.0.0.1'; ObsPort = 4455; ObsPassword = ''
    OutputDirectory = (Join-Path $videos 'CelesteAutoRecord')
    FfmpegPath = (Join-Path $MediaDirectory 'ffmpeg.exe'); FfprobePath = (Join-Path $MediaDirectory 'ffprobe.exe')
    TimingMode = 'Automatic'; TimingProfileVersion = 2; CaptureOffsetMs = 0; SyncObsClock = $true; RespawnDelayMs = 0; RespawnTimingProfileVersion = 2; IgnoreQuickRoomReturns = $true; DeathGuardMs = 0; PostRollSeconds = 1; CompletionBufferMs = 5000
    Crf = 18; CleanRawAfterExport = $false; RemoveBlackFrames = $true; SuspendAsDeath = $true; CalibrateAudio = $true
    BlackDetectionProfileVersion = 2; BlackPixelThreshold = 0.05; BlackPictureThreshold = 0.975
    TelescopeCameraTolerancePixels = 2; RemoveTelescopeSegments = $false
}
if (Test-Path -LiteralPath $ConfigPath) {
    $saved = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($key in @($settings.Keys)) { if ($null -ne $saved.PSObject.Properties[$key]) { $settings[$key] = $saved.$key } }
    if ($null -eq $saved.PSObject.Properties['TimingProfileVersion']) {
        $settings.TimingMode = 'Automatic'
        if ($settings.RespawnDelayMs -in @(60,120)) { $settings.RespawnDelayMs = 0 }
        if ($settings.DeathGuardMs -eq 50) { $settings.DeathGuardMs = 0 }
    }
    if ($null -eq $saved.PSObject.Properties['BlackDetectionProfileVersion'] -and $settings.BlackPixelThreshold -eq 0.02 -and $settings.BlackPictureThreshold -eq 0.995) {
        $settings.BlackPixelThreshold = 0.05; $settings.BlackPictureThreshold = 0.975
    }
}
foreach ($key in @('FfmpegPath','FfprobePath')) {
    if (-not (Test-Path -LiteralPath $settings[$key])) {
        $name = if ($key -eq 'FfmpegPath') { 'ffmpeg.exe' } else { 'ffprobe.exe' }
        if (Test-Path -LiteralPath (Join-Path $MediaDirectory $name)) { $settings[$key] = Join-Path $MediaDirectory $name }
    }
}
$obsPath = if ($ObsConfigPath) { $ObsConfigPath } else { Get-AutoRecordObsConfigPath }
try { $obsSettings = Read-AutoRecordObsConfig $obsPath } catch { $obsSettings = $null }
if ($obsSettings -and $obsSettings.server_enabled) {
    $settings.ObsPort = $obsSettings.server_port
    $settings.ObsPassword = if ($obsSettings.auth_required) { $obsSettings.server_password } else { '' }
}
$form = New-Object Windows.Forms.Form
$form.Text = '蔚蓝 · 自动通关录像设置'
$form.ClientSize = New-Object Drawing.Size(730,555)
$form.AutoScaleMode = 'Dpi'; $form.StartPosition = 'CenterScreen'
$form.Font = New-Object Drawing.Font('Microsoft YaHei UI',10)
$form.FormBorderStyle = 'FixedDialog'; $form.MaximizeBox = $false
$form.TopMost = $true
$tabs = New-Object Windows.Forms.TabControl
$tabs.Location = New-Object Drawing.Point(15,15); $tabs.Size = New-Object Drawing.Size(700,440)
$basic = New-Object Windows.Forms.TabPage; $basic.Text = '首次设置'
$advanced = New-Object Windows.Forms.TabPage; $advanced.Text = '高级设置'; $advanced.AutoScroll = $true
$tabs.TabPages.AddRange(@($basic,$advanced)); $form.Controls.Add($tabs)
$controls = @{}
function Add-Field($parent,[string]$key,[string]$label,[int]$y,[bool]$password=$false) {
    $caption = New-Object Windows.Forms.Label
    $caption.Text=$label; $caption.Location=New-Object Drawing.Point(15,$y); $caption.Size=New-Object Drawing.Size(190,30)
    $field = New-Object Windows.Forms.TextBox
    $field.Text=[Convert]::ToString($settings[$key],[Globalization.CultureInfo]::InvariantCulture); $field.Location=New-Object Drawing.Point(210,$y); $field.Size=New-Object Drawing.Size(365,30)
    $field.UseSystemPasswordChar=$password; $controls[$key]=$field
    $parent.Controls.AddRange(@($caption,$field))
}
Add-Field $basic 'OutputDirectory' '通关视频保存到' 25
$choose = New-Object Windows.Forms.Button
$choose.Text='选择…'; $choose.Location=New-Object Drawing.Point(585,25); $choose.Size=New-Object Drawing.Size(90,30)
$choose.Add_Click({
    $picker=New-Object Windows.Forms.FolderBrowserDialog; $picker.SelectedPath=$controls.OutputDirectory.Text
    if ($picker.ShowDialog($form) -eq 'OK') { $controls.OutputDirectory.Text=$picker.SelectedPath }; $picker.Dispose()
})
$basic.Controls.Add($choose)
$obsState = New-Object Windows.Forms.Label
$obsState.Text=if ($obsSettings -and $obsSettings.server_enabled) { '已自动读取 OBS 连接设置，无需填写密码。' } else { '未启用 OBS 连接。退出 OBS 后，点击下面的按钮。' }
$obsState.Location=New-Object Drawing.Point(15,80); $obsState.Size=New-Object Drawing.Size(650,55)
$basic.Controls.Add($obsState)
$enable = New-Object Windows.Forms.Button
$enable.Text='启用 OBS 连接并自动填入'; $enable.Location=New-Object Drawing.Point(15,140); $enable.Size=New-Object Drawing.Size(300,35)
$enable.Add_Click({
    try {
        $detected=Enable-AutoRecordObsServer $obsPath
        $controls.ObsPort.Text=[string]$detected.server_port; $controls.ObsPassword.Text=[string]$detected.server_password
        $obsState.Text='OBS 连接已启用。保存后重新打开 OBS，再在游戏内按 Ctrl+O。'
    } catch { [Windows.Forms.MessageBox]::Show($_.Exception.Message,'OBS 设置','OK','Information') | Out-Null }
})
$basic.Controls.Add($enable)
$help=New-Object Windows.Forms.Label
$help.Text='1. 在 OBS 中准备蔚蓝画面和游戏声音，确认预览正常。' + [Environment]::NewLine + '2. 保存设置，按 Ctrl+O 开启待录制，再进入普通地图。' + [Environment]::NewLine + '3. 通关后后台剪辑；也可两次按 Ctrl+F 结束录像。' + [Environment]::NewLine + '默认跳过菜单与协作大厅，可在模组设置中开启录制。' + [Environment]::NewLine + '推荐使用 MKV；退出游戏后后台仍继续处理。'
$help.Location=New-Object Drawing.Point(15,200); $help.Size=New-Object Drawing.Size(650,130)
$basic.Controls.Add($help)
$clean=New-Object Windows.Forms.CheckBox
$clean.Text='成片验证成功后清理可安全删除的原始录像'; $clean.Checked=[bool]$settings.CleanRawAfterExport
$clean.Location=New-Object Drawing.Point(15,335); $clean.Size=New-Object Drawing.Size(650,30)
$basic.Controls.Add($clean)
$black=New-Object Windows.Forms.CheckBox
$black.Text='自动删除近黑转场（容忍聊天/提示叠层，可在高级设置调整）'; $black.Checked=[bool]$settings.RemoveBlackFrames
$black.Location=New-Object Drawing.Point(15,370); $black.Size=New-Object Drawing.Size(650,30)
$basic.Controls.Add($black)
Add-Field $advanced 'ObsPort' 'OBS 端口' 15
Add-Field $advanced 'ObsPassword' 'OBS 密码' 55 $true
Add-Field $advanced 'FfmpegPath' 'FFmpeg（已自动配置）' 95
Add-Field $advanced 'FfprobePath' 'FFprobe（已自动配置）' 135
Add-Field $advanced 'CaptureOffsetMs' '手动补偿（仅手动模式）' 175
Add-Field $advanced 'RespawnDelayMs' '复活后缓冲（毫秒）' 215
Add-Field $advanced 'DeathGuardMs' '死亡前保护（毫秒）' 255
Add-Field $advanced 'PostRollSeconds' '收集/手动判定延长（秒）' 295
Add-Field $advanced 'BlackPixelThreshold' '近黑亮度阈值（0–0.2）' 335
Add-Field $advanced 'BlackPictureThreshold' '近黑画面比例（0.9–1）' 375
Add-Field $advanced 'TelescopeCameraTolerancePixels' '望远镜回位容差（像素）' 415
Add-Field $advanced 'CompletionBufferMs' '关卡结束缓冲（毫秒）' 455
$clock = New-Object Windows.Forms.CheckBox
$clock.Text='多次取样并持续校对 OBS 录制时钟'; $clock.Checked=[bool]$settings.SyncObsClock
$clock.Location=New-Object Drawing.Point(15,495); $clock.Size=New-Object Drawing.Size(650,30); $advanced.Controls.Add($clock)
$telescope = New-Object Windows.Forms.CheckBox
$telescope.Text='自动剪掉望远镜观看和镜头返回画面'; $telescope.Checked=[bool]$settings.RemoveTelescopeSegments
$telescope.Location=New-Object Drawing.Point(15,535); $telescope.Size=New-Object Drawing.Size(650,30); $advanced.Controls.Add($telescope)
$suspend = New-Object Windows.Forms.CheckBox
$suspend.Text='F6 与保存退出视为死亡（关闭则保留退出前的存活尾段）'; $suspend.Checked=[bool]$settings.SuspendAsDeath
$suspend.Location=New-Object Drawing.Point(15,575); $suspend.Size=New-Object Drawing.Size(650,30); $advanced.Controls.Add($suspend)
$automatic = New-Object Windows.Forms.CheckBox
$automatic.Text='自动画面校准（推荐，每份原片开头约2秒，成片不含标记）'; $automatic.Checked=$settings.TimingMode -eq 'Automatic'
$automatic.Location=New-Object Drawing.Point(15,615); $automatic.Size=New-Object Drawing.Size(650,30); $advanced.Controls.Add($automatic)
$controls.CaptureOffsetMs.Enabled = -not $automatic.Checked
$audioSync = New-Object Windows.Forms.CheckBox
$audioSync.Text='自动校准游戏声音（片头播放四声短音，只调整检测到短音的音轨）'
$audioSync.Checked=[bool]$settings.CalibrateAudio; $audioSync.Enabled=$automatic.Checked
$audioSync.Location=New-Object Drawing.Point(15,655); $audioSync.Size=New-Object Drawing.Size(650,30); $advanced.Controls.Add($audioSync)
$automatic.Add_CheckedChanged({ $controls.CaptureOffsetMs.Enabled = -not $automatic.Checked; $audioSync.Enabled=$automatic.Checked })
$tip=New-Object Windows.Forms.Label
$tip.Text='自动模式按本次OBS画面测量时间，忽略旧手动补偿；校准失败保留原片并报错。请完整捕获游戏画面及HUD。' + [Environment]::NewLine + '关闭自动校准才使用手动补偿，正数向后移动剪辑时间；每台设备单独调整。' + [Environment]::NewLine + '复活/死亡固定缓冲默认0，仍检查存活、可见、转场及连续两帧；复活起点回填首次可见时刻。' + [Environment]::NewLine + '亮度越大、画面比例越小，黑屏判定越宽松；过宽会误删暗景。望远镜回位容差默认2像素。'
$tip.Text += [Environment]::NewLine + '关卡结束缓冲默认 5000 毫秒，范围 0–5000；有结算图时从图片完整显示后开始计时。'
$tip.Text += [Environment]::NewLine + 'F6 / 保存退出默认按死亡规则截断；续录时按当前复活点确定接点，未确认成功的尝试不保留。'
$tip.Location=New-Object Drawing.Point(15,695); $tip.Size=New-Object Drawing.Size(650,210); $advanced.Controls.Add($tip)
$save=New-Object Windows.Forms.Button
$save.Text='保存设置'; $save.Location=New-Object Drawing.Point(545,485); $save.Size=New-Object Drawing.Size(170,40)
function Save-AutoRecordSettings {
        foreach ($key in $controls.Keys) { $settings[$key]=$controls[$key].Text }
        foreach ($key in @('ObsPort','CaptureOffsetMs','RespawnDelayMs','DeathGuardMs','CompletionBufferMs')) { $settings[$key]=[int]$settings[$key] }
        if ($settings.CompletionBufferMs -lt 0 -or $settings.CompletionBufferMs -gt 5000) { throw '关卡结束缓冲应为 0–5000 毫秒。' }
        $settings.PostRollSeconds=[double]::Parse($settings.PostRollSeconds,[Globalization.CultureInfo]::InvariantCulture)
        foreach ($key in @('BlackPixelThreshold','BlackPictureThreshold','TelescopeCameraTolerancePixels')) { $settings[$key]=[double]::Parse($settings[$key],[Globalization.CultureInfo]::InvariantCulture) }
        if ([double]::IsNaN($settings.TelescopeCameraTolerancePixels) -or [double]::IsInfinity($settings.TelescopeCameraTolerancePixels) -or $settings.TelescopeCameraTolerancePixels -lt 0 -or $settings.TelescopeCameraTolerancePixels -gt 32) { throw '望远镜回位容差应为 0–32 个游戏像素。' }
        if ([double]::IsNaN($settings.BlackPixelThreshold) -or [double]::IsInfinity($settings.BlackPixelThreshold) -or [double]::IsNaN($settings.BlackPictureThreshold) -or [double]::IsInfinity($settings.BlackPictureThreshold) -or $settings.BlackPixelThreshold -lt 0 -or $settings.BlackPixelThreshold -gt 0.2 -or $settings.BlackPictureThreshold -lt 0.9 -or $settings.BlackPictureThreshold -gt 1) { throw '黑屏参数超出范围。亮度应为 0–0.2，画面比例应为 0.9–1。' }
        if ($settings.ObsPort -lt 1 -or $settings.ObsPort -gt 65535) { throw '端口应为 1–65535。' }
        if ([Math]::Abs($settings.CaptureOffsetMs) -gt 2000 -or $settings.RespawnDelayMs -lt 0 -or $settings.RespawnDelayMs -gt 1000 -or $settings.DeathGuardMs -lt 0 -or $settings.DeathGuardMs -gt 500 -or $settings.PostRollSeconds -lt 0 -or $settings.PostRollSeconds -gt 3) { throw '时间参数超出范围。' }
        if (-not [IO.Path]::IsPathRooted($settings.OutputDirectory)) { throw '请选择完整的输出路径。' }
        foreach ($key in @('FfmpegPath','FfprobePath')) { if (-not (Test-Path -LiteralPath $settings[$key] -PathType Leaf)) { throw "找不到录像工具：$key。完整 Windows 安装包自带工具。" } }
        $settings.CleanRawAfterExport=$clean.Checked
        $settings.RemoveBlackFrames=$black.Checked
        $settings.SyncObsClock=$clock.Checked
        $settings.TimingMode=if ($automatic.Checked) { 'Automatic' } else { 'Manual' }
        $settings.CalibrateAudio=$audioSync.Checked
        $settings.RemoveTelescopeSegments=$telescope.Checked
        $settings.SuspendAsDeath=$suspend.Checked
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($ConfigPath))) | Out-Null
        [IO.File]::WriteAllText(($ConfigPath+'.tmp'),($settings | ConvertTo-Json),(New-Object Text.UTF8Encoding($false)))
        Move-Item -LiteralPath ($ConfigPath+'.tmp') -Destination $ConfigPath -Force
}
$save.Add_Click({
    try { Save-AutoRecordSettings; $form.Close() }
    catch { [Windows.Forms.MessageBox]::Show($_.Exception.Message,'无法保存','OK','Error') | Out-Null }
})
$form.Controls.Add($save); $form.AcceptButton=$save
try {
    if ($TestMode -eq 'Save') { Save-AutoRecordSettings; Write-Output 'PASS configuration saved' }
    elseif ($TestMode -eq 'Construct') { Write-Output 'PASS configuration form constructed' }
    else { [void]$form.ShowDialog() }
} finally { $form.Dispose() }
