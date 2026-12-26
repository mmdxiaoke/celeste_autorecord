using System.Text.Json;

namespace CelesteAutoRecord.Core;

public record LibraryRequest(string Action, string[] Keys, bool KeepBlack = false);
public record LibraryItem(string Key, string Name, DateTimeOffset Time, double Seconds, long Bytes,
    string State, string Raw, string Final, string Folder, string Notes, int Deaths, string Group);

public static class RecordingLibrary
{
    private static readonly EnumerationOptions SafeTree = new() { RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    private static string Key(RunManifest r, MapRecording? m) => r.Id + ":" + m?.Id;
    private static bool EmptyInterruption(RunManifest run)
    {
        // OBS may have created a file before the recorder journaled its name.
        if (run.Maps.Count != 0 || run.RawFiles.Count != 0 || run.RawMedia.Count != 0) return false;
        var raw = Path.Combine(run.Directory, "raw");
        MediaExporter.EnsureOwned(run.Directory, Path.Combine(raw, ".probe"));
        try { return !Directory.EnumerateFiles(raw, "*", SafeTree).Any(); }
        catch (DirectoryNotFoundException) when (!Directory.Exists(raw)) { return true; }
    }
    private static string Job(RunManifest r, MapRecording m)
    {
        if (!Guid.TryParseExact(m.Id, "N", out _)) throw new InvalidDataException("无效的地图编号");
        var path = Path.Combine(r.Directory, "jobs", m.Id, "job.json");
        MediaExporter.EnsureOwned(r.Directory, path);
        return path;
    }
    private static string Final(RunManifest run, MapRecording map)
    {
        if (map.FinalPath is not { } path || !File.Exists(path)) return "";
        MediaExporter.EnsureOwned(Path.Combine(run.OutputDirectory, "Completed"), path);
        if (Path.GetExtension(path).ToLowerInvariant() != ".mkv") throw new InvalidDataException("未知成片格式");
        return path;
    }
    public static List<LibraryItem> Scan(string output)
    {
        var rows = new List<LibraryItem>();
        var root = Path.Combine(output, ".autorecord");
        foreach (var parent in new[] { root, Path.Combine(root, "trash") }) {
            if (!Directory.Exists(parent)) continue;
            MediaExporter.EnsureOwned(output, Path.Combine(parent, ".probe"));
            foreach (var dir in Directory.EnumerateDirectories(parent)) {
                var id = Path.GetFileName(dir);
                if (!Guid.TryParseExact(id, "N", out _)) continue;
                try {
                    var path = Path.Combine(dir, "session.json");
                    MediaExporter.EnsureOwned(output, path);
                    var run = JsonFiles.ReadManifest(path);
                    if (id != run.Id) throw new InvalidDataException("录像编号不一致");
                    run.OutputDirectory = output; run.Directory = dir;
                    var size = Directory.EnumerateFiles(dir, "*", SafeTree).Sum(p => new FileInfo(p).Length);
                    var raw = IntervalSources.RawPaths(run).FirstOrDefault(File.Exists) ?? "";
                    var interrupted = parent == root && !run.RecordingStopped
                        ? RecoveryJournal.Active(run) ? "录制中" : EmptyInterruption(run) ? "无区间" : "中断"
                        : null;
                    foreach (var map in run.Maps.DefaultIfEmpty()) {
                        var status = map == null ? null : BackgroundProcessing.ReadStatus(Job(run, map));
                        var final = map == null ? "" : Final(run, map);
                        var state = parent != root ? "回收站" : interrupted != null ? interrupted :
                            map == null ? "无区间" : map.IsLobby ? "大厅" : map.Interruption == "golden" ? "打金失败" :
                            map.Abandoned ? "已放弃" : map.PendingContinuationEntry != null ? "待续接" :
                            status?.State == "failed" ? "处理失败" : final.Length > 0 ? "已完成" :
                            map.Completed ? status == null || status.State == "completed" ? "待重剪" : "处理中" : "未完成";
                        var notes = status?.Error ?? "";
                        if (raw.Length == 0) notes += " 原片缺失或已清理";
                        if (run.Maps.Count > 1) notes += $" 同一原片有 {run.Maps.Count} 条记录，空间按整份计算";
                        if (map?.PrefixClips.Count > 0) notes += " 已含历史片段";
                        rows.Add(new((parent == root ? "" : "trash/") + Key(run, map), map?.Name ?? "菜单或空录像",
                            map?.StartedAt ?? run.Created, map?.SuccessfulClips.Sum(c => c.RequestedEnd - c.Start) ?? 0,
                            size, state, raw, final, dir, notes, (map?.FailedAttempts ?? 0) + (map?.GoldenRestarts ?? 0) +
                            (map?.Attempts.Count(a => !a.Alive && a.Clip?.DeathLimit != null) ?? 0), id));
                    }
                } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) {
                    rows.Add(new("error/" + id, "清单不可用", Directory.GetCreationTime(dir), 0, 0, "异常", "", "", dir, e.Message, 0, id));
                }
            }
        }
        var completed = Path.Combine(output, "Completed");
        MediaExporter.EnsureOwned(output, Path.Combine(completed, ".probe"));
        if (Directory.Exists(completed)) foreach (var file in Directory.EnumerateFiles(completed, "*.mkv")) {
            if (rows.Any(r => string.Equals(r.Final, file, StringComparison.OrdinalIgnoreCase)) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
            var info = new FileInfo(file);
            var key = "file/" + ExportCheckpoints.Key(info.Name);
            rows.Add(new(key, Path.GetFileNameWithoutExtension(file), info.CreationTime, 0, info.Length, "独立成片", "", file, completed, "", 0, key));
        }
        return rows.OrderByDescending(r => r.Time).ToList();
    }

    public static async Task<object> ExecuteAsync(RecorderConfig cfg, LibraryRequest request)
    {
        var output = Path.GetFullPath(cfg.OutputDirectory);
        if (request.Action == "list") return Scan(output);
        if (request.Keys.Length == 0 || request.Keys.Distinct().Count() != request.Keys.Length)
            throw new InvalidDataException("请选择不同的录像");
        var root = Path.Combine(output, ".autorecord");
        var trash = Path.Combine(root, "trash");
        MediaExporter.EnsureOwned(output, Path.Combine(trash, ".probe"));
        Directory.CreateDirectory(root);
        var ids = request.Keys.Select(k => k.Split(':')[0]).ToHashSet();
        if (request.Action is "clean" or "cache") {
            var active = Scan(output).Where(row => ids.Contains(row.Group)).ToList();
            if (active.Any(row => !request.Keys.Contains(row.Key)) || active.Count != request.Keys.Length)
                throw new InvalidDataException("清理前请选中同一原片下的所有记录");
            if (ids.Any(id => !Guid.TryParseExact(id, "N", out _))) throw new InvalidDataException("请选择录像项目");
            var result = await MaterialCleanup.ClearAsync(cfg, ids, request.Action == "cache");
            return $"释放 {result.Bytes / 1048576.0:F1} MB，保护 {result.RetainedRuns} 个项目";
        }
        var guard = Path.Combine(root, "processing.lock");
        MediaExporter.EnsureOwned(output, guard);
        using var gate = new FileStream(guard, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var rows = Scan(output);
        var chosen = request.Keys.Select(k => rows.Single(r => r.Key == k)).ToList();
        if (chosen.Any(r => r.State is "录制中" or "处理中" or "中断" or "异常")) throw new InvalidDataException("请先结束录制、处理或恢复中断项目");
        if (request.Action == "retry") {
            var item = chosen.Single();
            if (item.State != "处理失败") throw new InvalidDataException("请选择一个处理失败的任务");
            var run = IntervalSources.LoadRun(output, item.Group);
            var map = run.Maps.Single(m => Key(run, m) == item.Key);
            if (!run.RecordingStopped || !map.Completed || map.PendingContinuationEntry != null || map.FinalPath != null)
                throw new InvalidDataException("该项目需先完成续接或使用另存重剪");
            var job = BackgroundProcessing.Prepare(run, map, cfg, keepSources: true);
            gate.Dispose();
            if (await BackgroundProcessing.RunAsync(job) != 0)
                throw new InvalidDataException(BackgroundProcessing.ReadStatus(job)?.Error ?? "重试失败");
            return BackgroundProcessing.ReadStatus(job)?.FinalPath ?? "已提交";
        }
        if (request.Action == "rename") {
            if (rows.Any(r => r.State is "异常" or "录制中" or "处理中" or "回收站"))
                throw new InvalidDataException("请先处理活动任务、异常项目和回收站，避免更名后引用失效");
            var runs = ExportCoverage.Load(output).Runs;
            int count = 0;
            foreach (var item in chosen) {
                var run = runs.Single(r => r.Id == item.Group);
                var map = run.Maps.Single(m => Key(run, m) == item.Key);
                var old = Final(run, map);
                if (old == "" || !map.Completed || map.ExportedTo?.RunId != null && map.ExportedTo.RunId != run.Id)
                    throw new InvalidDataException("仅可为项目自身的已完成视频更名");
                var dest = MediaExporter.CompletedPath(run, map);
                var job = Job(run, map);
                var status = BackgroundProcessing.ReadStatus(job);
                if (old == dest || dest.StartsWith(Path.ChangeExtension(old, null) + " (", StringComparison.OrdinalIgnoreCase)) continue;
                MediaExporter.EnsureOwned(output, dest);
                var changes = runs.SelectMany(r => r.Maps.Select(m => (r, m))).Where(p =>
                    p.m.ExportedTo is { } proof && proof.RunId == run.Id && proof.MapId == map.Id && ExportCoverage.Same(proof.FinalPath, old)).ToList();
                void UpdatePaths(string path) {
                    map.FinalPath = path;
                    foreach (var pair in changes) pair.m.ExportedTo = pair.m.ExportedTo! with { FinalPath = path };
                    foreach (var changed in changes.Select(p => p.r).Append(run).Distinct())
                        JsonFiles.SaveDurable(Path.Combine(changed.Directory, "session.json"), changed);
                    if (status != null) { status.FinalPath = path; JsonFiles.Save(BackgroundProcessing.StatusPath(job), status); }
                }
                File.Move(old, dest);
                try { UpdatePaths(dest); }
                catch { File.Move(dest, old); UpdatePaths(old); throw; }
                count++;
            }
            return $"已更名 {count} 个成片";
        }
        if (request.Action is "trash" or "restore" or "purge") {
            Directory.CreateDirectory(trash);
            if (rows.Any(r => r.State is "异常" or "录制中" or "处理中")) throw new InvalidDataException("存在活动项目或损坏清单，暂时无法确认引用关系");
            var groups = chosen.Select(r => r.Group).Distinct().ToList();
            foreach (var id in groups) {
                if (!Guid.TryParseExact(id, "N", out _) || chosen.Count(r => r.Group == id) != rows.Count(r => r.Group == id))
                    throw new InvalidDataException("共享原片需同时选中同组所有记录。独立成片请在输出目录管理");
                if (chosen.Where(r => r.Group == id).Any(r => (r.State == "回收站") != (request.Action != "trash")))
                    throw new InvalidDataException("请检查回收站状态");
                if (request.Action == "restore") continue;
                foreach (var other in ExportCoverage.Load(output).Runs.Where(r => r.Id != id)) foreach (var m in other.Maps)
                    if (m.PreviousRunId == id || m.ExportedTo?.RunId == id || m.PendingContinuationEntry != null ||
                        m.SuccessfulClips.Concat(m.ManualClips).Any(c => c.SourceRunId == id || c.Sources.Any(s => s.RunId == id)))
                        throw new InvalidDataException($"仍有关联或待续接的录像：{m.Name} {other.Created:yyyy-MM-dd HH:mm}");
            }
            foreach (var id in groups) {
                var source = Path.Combine(root, id);
                var bin = Path.Combine(trash, id);
                MediaExporter.EnsureOwned(root, Path.Combine(bin, "session.json"));
                MediaExporter.EnsureOwned(root, Path.Combine(source, "session.json"));
                if (request.Action == "restore") Directory.Move(bin, source);
                else if (request.Action == "trash") {
                    Directory.Move(source, bin);
                    JsonFiles.Save(Path.Combine(bin, "library-trash.json"), new { id, date = DateTimeOffset.Now });
                }
                else {
                    if (Directory.EnumerateFileSystemEntries(bin, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                        .Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))) throw new InvalidDataException("已拒绝清理含链接的目录");
                    if (!File.Exists(Path.Combine(bin, "library-trash.json")))
                        throw new InvalidDataException("缺少移入回收站的记录，拒绝永久删除");
                    Directory.Delete(bin, true);
                }
            }
            return "已处理 " + groups.Count + " 个项目。已有成片保持不变。";
        }
        if (chosen.Any(r => r.State == "回收站")) throw new InvalidDataException("请先还原录像");
        cfg.RemoveBlackFrames = !request.KeepBlack && cfg.RemoveBlackFrames;
        cfg.CleanRawAfterExport = false;
        var media = new MediaExporter(cfg, persistMetadata: false);
        var folder = Path.Combine(output, "Completed");
        Directory.CreateDirectory(folder);
        var scratch = Path.Combine(root, "preview", Guid.NewGuid().ToString("N"));
        MediaExporter.EnsureOwned(root, Path.Combine(scratch, ".probe"));
        if (request.Action is "concat" or "preview") {
            if (chosen.Count < 2) throw new InvalidDataException("请至少选择两段录像");
            var paths = new List<string>();
            foreach (var item in chosen) {
                if (item.Final.Length != 0) paths.Add(item.Final);
                else {
                    var part = Path.Combine(scratch, paths.Count + ".mkv");
                    paths.Add(await RenderSelection(output, [item], media, part));
                }
            }
            var preview = request.Action == "preview";
            var destination = preview ? Path.Combine(scratch, "接点预览.mkv") :
                MediaExporter.AvailablePath(folder, MediaExporter.SafeName(chosen[0].Name) + $" - {chosen[0].Time:yyyy-MM-dd HH-mm-ss} [拼接]");
            await media.JoinVideosAsync(paths, destination, scratch, preview);
            ExportCheckpoints.CleanMedia(scratch);
            foreach (var path in paths.Where(p => Path.GetDirectoryName(p) == scratch)) File.Delete(path);
            return destination;
        }
        if (request.Action is not ("join" or "render") || (request.Action == "render" ? chosen.Count != 1 : chosen.Count < 2))
            throw new InvalidDataException("重剪选择一项，精确连接至少选择两项");
        return await RenderSelection(output, chosen, media, null);
    }

    private static PlayerPosition? EntryTarget(string spawn)
    {
        int index = spawn.LastIndexOf(':');
        if (index < 0) return null;
        return PositionJoinResolver.RespawnTarget(new MapInfo("", "", "", spawn, Room: spawn[..index],
            RespawnPointId: spawn[(index+1)..]), null);
    }
    private static async Task<string> RenderSelection(string output, List<LibraryItem> selected, MediaExporter media, string? destination)
    {
        var sources = selected.Select(item => {
            var run = IntervalSources.LoadRun(output, item.Group);
            var map = run.Maps.Single(m => Key(run, m) == item.Key);
            if (run.Schema != 2 || !run.RecordingStopped || run.PictureCalibration is { State: not "applied" } ||
                map.Abandoned || map.IsLobby || !map.HasLocalFootage(run.Id)) throw new InvalidDataException("缺少有效区间、已放弃或校准未完成");
            return (run, map);
        }).ToList();
        var (last, target) = sources[^1];
        var clips = new List<SavedClip>();
        for (int i = 0; i < sources.Count; i++) {
            var (run, map) = sources[i];
            if (i > 0) {
                var prev = sources[i - 1];
                if (map.Sid != prev.map.Sid || map.SaveSlot != prev.map.SaveSlot || map.SaveSlot < 0 ||
                    selected[i].Time < selected[i-1].Time || prev.run.Id == run.Id)
                    throw new InvalidDataException("精确连接要求按时间选择同存档、同地图、同难度的不同原片");
                if (!map.PrefixClips.Any(c => c.SourceRunId == prev.run.Id)) {
                    var entry = map.Attempts.First().Spawn;
                    if (entry != prev.map.ResumeSpawn || map.PrefixClips.Count != 0)
                        throw new InvalidDataException("复活点不一致或历史分支不同，请检查接点后选择直接拼接");
                    foreach (var clip in clips.Where(c => c.PositionJoin?.Pending == true))
                        PositionJoinResolver.Resolve(clip, map.PendingContinuationEntry?.RespawnPosition ?? EntryTarget(entry));
                } else {
                    if (clips.Any(c => !map.PrefixClips.Any(p => c.Id == p.Id && c.SourceRunId == p.SourceRunId)))
                        throw new InvalidDataException("历史路线有回退，请检查接点后选择直接拼接");
                    clips.Clear();
                }
            }
            if (i + 1 < sources.Count)
                clips.AddRange(map.SuccessfulClips.Where(c => i == 0 || c != map.Intro));
        }
        target.Completed = true; target.PendingContinuationEntry = null;
        if (sources.Count > 1 && clips.Count > 0) target.PrefixClips = clips;
        target.StartedAt = sources[0].map.StartedAt ?? sources[0].run.Created;
        foreach (var group in target.SuccessfulClips.GroupBy(c => c.SourceRunId)) {
            var origin = IntervalSources.LoadRun(output, group.Key ?? throw new InvalidDataException("旧片段缺少原片编号"));
            await IntervalSources.BindAsync(origin, media, default, group);
        }
        destination ??= MediaExporter.CompletedPath(last, target, sources.Count > 1 ? " [连接]" : " [重新剪辑]");
        MediaExporter.EnsureOwned(output, destination);
        return await media.CompleteAsync(last, target, default, destination);
    }
}
