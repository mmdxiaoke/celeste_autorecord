# 蔚蓝自动通关录像 1.3.1

2026-12-16 · Windows x64 · Everest 1.5901.0 或更高版本

## 安装与升级

退出游戏，把旧版 AutoRecord 安装包移出 Mods，放入完整的 `CelesteAutoRecord-1.3.1.zip`。正常安装无需解压。保留旧配置、存档和录像输出目录。升级前如有尚未修复的旧录像，先备份整个输出目录，并暂时保留原片。

## 续录变化

- 保存退出后在同一输出目录、游戏存档槽与地图继续。匹配的同一路线仍会自动续接。若路线变化、进度回退、旧素材缺失或存在多个候选，可继续玩，通关后等待你在模组设置里选择。
- 想保留昨天的录像时，请检查“待续接录像”的日期、时长和编号。素材补齐后点“重试未完成 / 失败的视频处理”，重新打开设置。选“本次单独录制”只生成这次的录像。
- 如果今天没有成功区间，或昨天、今天的任一次有效录像整段被过滤，模组会停止导出并保留素材。检查练习存档、黑屏、采集源和结束时机。长房间退出前可在玩家存活时按 Ctrl+P，等保存成功提示。
- 新版会核对每次录制贡献的帧数。未确认覆盖的原片会继续保留，包括缺少这项记录的旧版项目，可能占用更多磁盘空间。
- 恢复 OBS 原目录发生错误会单独提示。下次启动或点重试时，会检查符合条件但未创建剪辑任务的记录。

## 已有成片缺了一天

先检查 `.autorecord\录像编号\raw` 里的两天原片。不要删除成片、清单和原片。完整解压新版压缩包，在解压目录打开 PowerShell。以下路径要换成自己备份目录里的实际文件。

```powershell
.\recovery\Inspect-AutoRecord.ps1 -OutputDirectory 'D:\录像备份\CelesteAutoRecord'
$today = 'D:\录像备份\CelesteAutoRecord\.autorecord\今天的完整编号\session.json'
$old = 'D:\录像备份\CelesteAutoRecord\.autorecord\昨天的完整编号\session.json'
```

如果成片只有今天，确认今天的清单没有历史区间，且昨天为相同存档槽、地图和难度下暂停的录像，可手动补入旧区间。

```powershell
.\tools\runtime\dotnet.exe .\recovery\CelesteAutoRecord.Cli.dll reexport $today --previous $old
```

如果清单已有两天的区间，且怀疑黑帧过滤误删了正常画面，可保留黑帧另存一份。

```powershell
.\tools\runtime\dotnet.exe .\recovery\CelesteAutoRecord.Cli.dll reexport $today --keep-black
```

重剪要求时间校准有效、原片和区间齐全。生成的文件带 `_reexport_`，原成片不变。请对照接点核验画面。若清单没有记下今天的区间，需要从尚存的原片手工剪出今天的部分。仅升级模组无法找回已删除或未采集的画面。
