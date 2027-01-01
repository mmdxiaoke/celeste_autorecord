using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public sealed record MediaInfo(double FirstPts, double VideoDuration, int Width, int Height, int AudioTracks, double FrameDuration = 1.0 / 60, double? DecodeDuration = null, long VideoPackets = 0, bool AllAudioMono = false);
public sealed class MediaExporter(RecorderConfig config, bool persistMetadata = true)
{
    private readonly Dictionary<string, CachedMediaInfo> cache = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, (MediaFileStamp File, bool BlackChecked)> validated = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private string? filterFileOption;
    private async Task<string> FilterFileOptionAsync(CancellationToken token)
    {
        if (filterFileOption != null) return filterFileOption;
        var help = await ProcessAsync(config.FfmpegPath, ["-hide_banner", "-h", "full"], token);
        return filterFileOption = help.Contains("-filter_complex_script", StringComparison.Ordinal) ? "-filter_complex_script" : "-/filter_complex";
    }
    private static string Number(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
    internal static string VideoDecoderThreads(int inputs = 1, int? processorCount = null)
    {
        if (inputs <= 0) throw new ArgumentOutOfRangeException(nameof(inputs));
        var cores = Math.Max(1, processorCount ?? Environment.ProcessorCount);
        var budget = Math.Min(8, Math.Max(1, cores / 2));
        return Math.Max(1, budget / inputs).ToString(CultureInfo.InvariantCulture);
    }
    public async Task CheckToolsAsync(CancellationToken token)
    {
        await ProcessAsync(config.FfmpegPath, ["-version"], token);
        await ProcessAsync(config.FfprobePath, ["-version"], token);
        var encoders = await ProcessAsync(config.FfmpegPath, ["-hide_banner", "-encoders"], token);
        if (!encoders.Contains(" libx264 ", StringComparison.Ordinal) || !encoders.Contains(" aac ", StringComparison.Ordinal))
            throw new InvalidOperationException("FFmpeg must include the libx264 and AAC encoders. Select the bundled FFmpeg in configuration.");
    }
    public async Task<MediaInfo> ProbeAsync(string path, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        var stamp = MediaFileStamp.Read(path);
        if (cache.TryGetValue(path, out var cached) && cached.File == stamp) return cached.Info;
        var json = await ProcessAsync(config.FfprobePath, ["-v", "error", "-show_streams", "-select_streams", "v:0", "-show_packets", "-show_entries", "packet=pts_time,dts_time,duration_time:stream=width,height,r_frame_rate", "-of", "json", path], token);
        using var doc = JsonDocument.Parse(json);
        var streams = doc.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() == 0) throw new InvalidDataException("No video stream: " + path);
        var stream = streams[0];
        var rate = stream.GetProperty("r_frame_rate").GetString()!.Split('/');
        var fps = double.Parse(rate[0], CultureInfo.InvariantCulture) / Math.Max(1, double.Parse(rate[1], CultureInfo.InvariantCulture));
        if (!double.IsFinite(fps) || fps <= 0) throw new InvalidDataException("Invalid video frame rate.");
        var first = double.PositiveInfinity;
        var end = double.NegativeInfinity;
        var decodeEnd = double.NegativeInfinity;
        foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray()) {
            if (!packet.TryGetProperty("pts_time", out var ptsText)) continue;
            var pts = double.Parse(ptsText.GetString()!, CultureInfo.InvariantCulture);
            var duration = packet.TryGetProperty("duration_time", out var dt) ? double.Parse(dt.GetString()!, CultureInfo.InvariantCulture) : 1 / fps;
            first = Math.Min(first, pts);
            end = Math.Max(end, pts + (duration > 0 ? duration : 1 / fps));
            if (packet.TryGetProperty("dts_time", out var dtsText) && double.TryParse(dtsText.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dts))
                decodeEnd = Math.Max(decodeEnd, dts + (duration > 0 ? duration : 1 / fps));
        }
        if (!double.IsFinite(first) || end <= first) throw new InvalidDataException("Empty video: " + path);
        var audioJson = await ProcessAsync(config.FfprobePath, ["-v", "error", "-select_streams", "a", "-show_entries", "stream=index,channels", "-of", "json", path], token);
        using var audio = JsonDocument.Parse(audioJson);
        var info = new MediaInfo(first, end - first, stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32(), audio.RootElement.GetProperty("streams").GetArrayLength(), 1 / fps,
            double.IsFinite(decodeEnd) && decodeEnd > first ? decodeEnd - first : null, doc.RootElement.GetProperty("packets").GetArrayLength(),
            audio.RootElement.GetProperty("streams").EnumerateArray().All(a => a.TryGetProperty("channels", out var channels) && channels.GetInt32() == 1));
        if (stamp != MediaFileStamp.Read(path)) throw new IOException("Recording changed while being inspected.");
        cache[path] = new(stamp, info);
        return info;
    }
    public async Task<MediaInfo> ProbeClosedAsync(RunManifest run, string path, CancellationToken token)
    {
        if (!run.RecordingStopped) throw new InvalidOperationException("Cannot cache a live recording.");
        var root = Path.Combine(run.Directory, "raw");
        EnsureOwned(root, path);
        path = Path.GetFullPath(path);
        var key = Path.GetRelativePath(root, path);
        if (run.RawMedia.TryGetValue(key, out var saved) && saved.File.Matches(path)) cache[path] = saved;
        var info = await ProbeAsync(path, token);
        var entry = cache[path];
        if (saved != entry) {
            run.RawMedia[key] = entry;
            if (persistMetadata) JsonFiles.Save(Path.Combine(run.Directory, "session.json"), run);
        }
        return info;
    }
    private void TransferCache(string source, string destination)
    {
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination);
        var stamp = MediaFileStamp.Read(destination);
        if (cache.TryGetValue(source, out var info)) cache[destination] = new(stamp, info.Info);
        if (validated.TryGetValue(source, out var check)) validated[destination] = (stamp, check.BlackChecked);
    }
    public async Task<string> ExportAsync(RunManifest run, ClipRequest request, IReadOnlyList<string> rawFiles, CancellationToken token)
    {
        var pieces = new List<(string Path, MediaInfo Info, double Start, double End)>();
        var inputs = new List<(string, MediaInfo)>();
        var audio = new AudioTimeline();
        double cursor = 0;
        foreach (var path in rawFiles) {
            EnsureOwned(Path.Combine(run.Directory, "raw"), path);
            var info = await ProbeAsync(path, token);
            inputs.Add((path, info));
            var start = Math.Max(request.Start, cursor);
            var end = Math.Min(request.End, cursor + info.VideoDuration);
            if (end > start + 0.001) pieces.Add((path, info, info.FirstPts + start - cursor, info.FirstPts + end - cursor));
            cursor += info.VideoDuration;
            if (cursor >= request.End - 0.002 && run.PictureCalibration?.AudioTrackLags.Count is not > 0) break;
        }
        if (cursor < request.End - 0.075 || pieces.Count == 0) throw new InvalidDataException($"Source coverage missing: need {request.End:F3}s, have {cursor:F3}s. Raw recordings retained.");
        var folder = request.Clip.Manual ? Path.Combine(run.OutputDirectory, "Manual") : Path.Combine(run.Directory, "clips");
        Directory.CreateDirectory(folder);
        var name = $"{SafeName(request.Map.Name)}_{request.Map.Id[..8]}_{request.Clip.Id[..8]}_r{request.Revision}.mkv";
        var output = Path.Combine(folder, name);
        audio.Add(run, inputs);
        await RenderPiecesAsync(run, pieces, output, token, audio: audio);
        return output;
    }
    public async Task<string> CompleteAsync(RunManifest run, MapRecording map, CancellationToken token, string? outputPath = null, ProgressScope? progress = null)
        => (await CompleteWithResultAsync(run, map, token, outputPath, progress)).Path;
    public async Task<CompletedExport> CompleteWithResultAsync(RunManifest run, MapRecording map, CancellationToken token, string? outputPath = null, ProgressScope? progress = null)
    {
        var pieces = new List<(string Path, MediaInfo Info, double Start, double End)>();
        var origins = new Dictionary<string, RunManifest> { [run.Id] = run };
        var audio = new AudioTimeline();
        var gameplay = new Dictionary<string, List<(string Path, double Start, double End)>>();
        var bound = new HashSet<string>();
        var fileOffsets = new Dictionary<string, Dictionary<string, double>>();
        if (!map.Completed) throw new InvalidOperationException("Only completed maps are rendered.");
        if (map.PendingContinuationEntry != null) throw new InvalidDataException("Choose the earlier recording first.");
        if (run.Schema == 2 && !map.HasLocalFootage(run.Id))
            throw new InvalidDataException("This visit has no confirmed video. Earlier footage and all raw recordings retained.");
        if (map.PreviousRunId != null && map.PrefixClips.Count == 0)
            throw new InvalidDataException("Continuation history missing. Raw recordings retained.");
        var plan = new SourcePlan();
        foreach (var clip in map.SuccessfulClips) {
            plan.Expect(clip.SourceRunId ?? clip.Id);
            if (clip.RequestedEnd <= clip.Start + 0.001) continue;
            if (clip.SourceRunId == null) {
                if (clip.Path == null || clip.SavedRevision != clip.Revision) throw new InvalidDataException("Missing legacy snapshot. Recover the 0.1.x session first.");
                EnsureOwned(Path.Combine(run.OutputDirectory, ".autorecord"), clip.Path);
                var info = await ProbeAsync(clip.Path, token);
                plan.Add(clip.Id, clip.Path, info.VideoDuration);
                pieces.Add((clip.Path, info, info.FirstPts, info.FirstPts + info.VideoDuration));
                continue;
            }
            if (clip.Sources.Count == 0) {
                if (!origins.TryGetValue(clip.SourceRunId, out var origin))
                    origins[clip.SourceRunId] = origin = IntervalSources.LoadRun(run.OutputDirectory, clip.SourceRunId);
                if (bound.Add(clip.SourceRunId)) await IntervalSources.BindAsync(origin, this, token);
                clip.Sources = origin.Maps.SelectMany(m => m.SuccessfulClips).Single(c => c.Id == clip.Id).Sources;
            }
            double coverage = 0;
            foreach (var source in clip.Sources) {
                if (source.RunId != clip.SourceRunId || Path.IsPathFullyQualified(source.FileName) ||
                    !double.IsFinite(source.Start) || !double.IsFinite(source.End) || source.Start < 0 || source.End <= source.Start)
                    throw new InvalidDataException("Invalid source interval.");
                var directory = source.RunId == run.Id ? run.Directory : IntervalSources.RunDirectory(run.OutputDirectory, source.RunId);
                var path = Path.Combine(directory, "raw", source.FileName);
                EnsureOwned(Path.Combine(directory, "raw"), path);
                if (!origins.TryGetValue(source.RunId, out var origin)) origins[source.RunId] = origin = IntervalSources.LoadRun(run.OutputDirectory, source.RunId);
                var info = await ProbeClosedAsync(origin, path, token);
                if (source.End > info.VideoDuration + 0.075) throw new InvalidDataException("Source interval extends beyond the raw file.");
                var end = Math.Min(source.End, info.VideoDuration);
                plan.Add(source.RunId, path, end - source.Start);
                if (!clip.IsIntro) {
                    if (!gameplay.TryGetValue(source.RunId, out var spans)) gameplay[source.RunId] = spans = [];
                    var limit = source.RunId == run.Id ? map.GameplayEnd ?? clip.RequestedEnd : clip.RequestedEnd;
                    var playable = Math.Min(end - source.Start, limit - clip.Start - coverage);
                    if (playable > 0) spans.Add((path, info.FirstPts + source.Start, info.FirstPts + source.Start + playable));
                }
                if (config.RemoveTelescopeSegments || origin.ExcludedIntervals.Any(r => r.Reason != "telescope") ||
                    origin.PictureCalibration?.AudioTrackLags.Count > 0) {
                    if (!fileOffsets.TryGetValue(origin.Id, out var offsets)) {
                        fileOffsets[origin.Id] = offsets = new Dictionary<string, double>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        double cursor = 0;
                        var inputs = new List<(string, MediaInfo)>();
                        foreach (var raw in IntervalSources.RawPaths(origin)) {
                            offsets[Path.GetFullPath(raw)] = cursor;
                            var rawInfo = await ProbeClosedAsync(origin, raw, token);
                            inputs.Add((raw, rawInfo));
                            cursor += rawInfo.VideoDuration;
                        }
                        audio.Add(origin, inputs);
                    }
                    var offset = offsets[Path.GetFullPath(path)];
                    if (origin.ExcludedIntervals.Any(r => !double.IsFinite(r.Start) || !double.IsFinite(r.End) || r.End < r.Start))
                        throw new InvalidDataException("Invalid excluded video interval.");
                    var exclusions = origin.ExcludedIntervals.Where(r => r.Reason != "telescope" || config.RemoveTelescopeSegments)
                        .Select(r => new VideoRange(info.FirstPts + r.Start - offset, info.FirstPts + r.End - offset));
                    pieces.AddRange(BlackFrameCleaner.Subtract(new(info.FirstPts + source.Start, info.FirstPts + end), exclusions)
                        .Select(r => (path, info, r.Start, r.End)));
                } else pieces.Add((path, info, info.FirstPts + source.Start, info.FirstPts + end));
                coverage += end - source.Start;
            }
            if (Math.Abs(coverage - (clip.RequestedEnd - clip.Start)) > 0.075 + (clip.IncludeEndFrame ? pieces.Select(p => p.Info.FrameDuration).DefaultIfEmpty(0).Max() : 0))
                throw new InvalidDataException("Source interval coverage is incomplete. Raw recordings retained.");
        }
        var beforeBlack = plan.Durations(pieces);
        var folder = Path.Combine(run.OutputDirectory, "Completed");
        Directory.CreateDirectory(folder);
        var output = outputPath ?? CompletedPath(run, map);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var original = pieces.Sum(p => p.End - p.Start);
        var removedIntervals = 0;
        var scratch = Path.Combine(run.Directory, "merge", persistMetadata ? map.Id : "reexport-" + Guid.NewGuid().ToString("N"));
        EnsureOwned(run.Directory, Path.Combine(scratch, "source-coverage.json"));
        var checkpoints = new ExportCheckpoints(scratch);
        if (config.RemoveBlackFrames) {
            var cleaner = new BlackFrameCleaner(config, true);
            var cutsByPath = new Dictionary<string, List<VideoRange>>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var scans = pieces.GroupBy(p => p.Path, cutsByPath.Comparer).SelectMany(group =>
                BlackFrameCleaner.Union(group.Select(p => new VideoRange(p.Start, p.End))).SelectMany(range => ScanWindows(range, group.First().Info.FrameDuration))
                    .Select(range => (Path: group.Key, Info: group.First().Info, Range: range))).ToList();
            var total = scans.Sum(s => s.Range.End - s.Range.Start);
            double cursor = 0;
            foreach (var scan in scans) {
                var share = (scan.Range.End - scan.Range.Start) / total * 0.2;
                var scope = progress?.Slice(cursor, share);
                var key = ExportCheckpoints.Key(new { Stage = "black-scan-v4-overlapping-windows", Source = ExportCheckpoints.Source(scan.Path), scan.Info, scan.Range,
                    config.BlackPixelThreshold, config.BlackPictureThreshold, EncodingGuard = config.Crf > 0, Tool = ExportCheckpoints.Tool(config.FfmpegPath) });
                var saved = checkpoints.Read<BlackScanCheckpoint>(key);
                List<VideoRange> cuts;
                if (saved != null && saved.Cuts != null && saved.Cuts.All(c => double.IsFinite(c.Start) && double.IsFinite(c.End) &&
                    c.Start >= scan.Range.Start - 0.001 && c.End <= scan.Range.End + 0.001 && c.End > c.Start)) {
                    cuts = saved.Cuts; scope?.Complete("scanning_black");
                } else {
                    cuts = await cleaner.DetectRangeAsync(scan.Path, scan.Info, scan.Range, token, scope);
                    checkpoints.Save(key, new BlackScanCheckpoint(cuts));
                }
                cursor += share;
                if (!cutsByPath.TryGetValue(scan.Path, out var list)) cutsByPath[scan.Path] = list = [];
                list.AddRange(cuts);
            }
            var kept = new List<(string Path, MediaInfo Info, double Start, double End)>();
            foreach (var piece in pieces) {
                var cuts = BlackFrameCleaner.Union(cutsByPath[piece.Path]);
                removedIntervals += cuts.Count(c => c.End > piece.Start && c.Start < piece.End);
                kept.AddRange(BlackFrameCleaner.Subtract(new(piece.Start, piece.End), cuts).Select(r => (piece.Path, piece.Info, r.Start, r.End)));
            }
            pieces = kept;
        }
        var visits = await plan.MeasureAsync(pieces, beforeBlack, config.FfprobePath, token);
        var auditPath = Path.Combine(scratch, "source-coverage.json");
        JsonFiles.Save(auditPath, visits);
        if (visits.FirstOrDefault(v => v.KeptSeconds <= 0 || visits.Count > 1 && v.KeptFrames == 0) is { } missing)
            throw new InvalidDataException($"No frames left from recording {missing.RunId} after exclusions or black-frame removal. All raw recordings retained.");
        // Menu and end-card frames cannot prove a playable visit survived the filters.
        foreach (var (owner, spans) in gameplay) {
            if (!pieces.Any(piece => spans.Any(span => span.Path == piece.Path &&
                Math.Min(piece.End, span.End) - Math.Max(piece.Start, span.Start) >= piece.Info.FrameDuration * .45)))
                throw new InvalidDataException($"No gameplay frames retained for {owner}. Original recording kept.");
        }
        await RenderManyAsync(run, pieces, output, scratch, token,
            config.RemoveBlackFrames ? progress?.Slice(0.2, 0.8) : progress, config.RemoveBlackFrames,
            visits.Count > 1 ? visits.Sum(v => v.KeptFrames) : null, audio);
        var rendered = await ProbeAsync(output, token);
        var final = rendered.VideoDuration;
        if (visits.Count == 1) visits[0] = visits[0] with { KeptFrames = rendered.VideoPackets };
        map.SourceAudit = new(SourceAudit.Signature(map), MediaFileStamp.Read(output), visits);
        JsonFiles.Save(auditPath, visits);
        if (!persistMetadata) ExportCheckpoints.CleanMedia(scratch);
        return new(output, new(original, final, Math.Max(0, original - final), removedIntervals));
    }
    private static IEnumerable<VideoRange> ScanWindows(VideoRange range, double frameDuration)
    {
        // Bound lost work after interruption even for a single long successful life.
        // Overlap two frames so a black run crossing an unaligned window edge
        // remains continuous. Otherwise an EOF cut and the next decoded frame
        // can leave a tiny frame-less interval (and an unwanted audio sliver).
        var overlap = Math.Max(0.001, frameDuration * 2);
        for (var start = range.Start; start < range.End - 0.000001; start += 30)
            yield return new(Math.Max(range.Start, start - overlap), Math.Min(start + 30 + overlap, range.End));
    }
    public static string CompletedPath(RunManifest run, MapRecording map, string label = "")
    {
        var name = System.Text.RegularExpressions.Regex.Replace(map.Name, @"\s+(Normal|BSide|CSide)$",
            match => match.Groups[1].Value switch { "BSide" => " B面", "CSide" => " C面", _ => "" });
        var time = map.StartedAt ?? run.Created;
        var suffix = (map.UserFinished ? " [手动结束]" : "") + (map.Partial ? " [未完整]" : "") + label;
        return AvailablePath(Path.Combine(run.OutputDirectory, "Completed"), $"{SafeName(name)} - {time:yyyy-MM-dd HH-mm-ss}{suffix}");
    }
    public static string AvailablePath(string folder, string name)
    {
        for (int i = 1; ; i++) {
            var candidate = Path.Combine(folder, name + (i == 1 ? "" : $" ({i})") + ".mkv");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
    internal async Task JoinVideosAsync(List<string> paths, string destination, string scratch, bool preview)
    {
        var pieces = new List<(string Path, MediaInfo Info, double Start, double End)>();
        for (int i = 0; i < paths.Count; i++) {
            var info = await ProbeAsync(paths[i], default);
            var start = info.FirstPts;
            var end = start + info.VideoDuration;
            if (!preview) pieces.Add((paths[i], info, start, end));
            else if (info.VideoDuration <= 4) pieces.Add((paths[i], info, start, end));
            else {
                if (i > 0) pieces.Add((paths[i], info, start, start + 2));
                if (i + 1 < paths.Count) pieces.Add((paths[i], info, end - 2, end));
            }
        }
        Directory.CreateDirectory(scratch);
        await RenderManyAsync(new RunManifest { Directory = scratch, OutputDirectory = Path.GetDirectoryName(Path.GetDirectoryName(destination))! },
            pieces, destination, scratch, default);
    }
    public async Task RenderRangesAsync(string input, IReadOnlyList<VideoRange> ranges, string output, string scratch, CancellationToken token, ProgressScope? progress = null, bool rejectBlackFrames = false)
    {
        var info = await ProbeAsync(input, token);
        var pieces = ranges.Select(r => (Path: input, Info: info, Start: r.Start, End: r.End)).ToList();
        if (pieces.Count == 0 || pieces.Any(p => !double.IsFinite(p.Start) || !double.IsFinite(p.End) ||
            p.Start < info.FirstPts - 0.001 || p.End > info.FirstPts + info.VideoDuration + 0.001 || p.End <= p.Start))
            throw new InvalidDataException("Invalid non-black intervals.");
        Directory.CreateDirectory(scratch);
        await RenderManyAsync(new RunManifest { Directory = scratch }, pieces, output, scratch, token, progress, rejectBlackFrames);
    }
    private async Task RenderManyAsync(RunManifest run, List<(string Path, MediaInfo Info, double Start, double End)> pieces, string output, string scratch, CancellationToken token, ProgressScope? progress = null, bool rejectBlackFrames = false, long? requiredFrames = null, AudioTimeline? audio = null)
    {
        var baseline = pieces[0].Info;
        if (pieces.Any(p => p.Info.Width != baseline.Width || p.Info.Height != baseline.Height || p.Info.AudioTracks != baseline.AudioTracks))
            throw new InvalidDataException("OBS video/audio settings changed during recording.");
        var expected = pieces.Sum(p => p.End - p.Start);
        var tolerance = 0.15 + pieces.Count / 60.0;
        var checkpoints = new ExportCheckpoints(scratch);
        object Identity(IEnumerable<(string Path, MediaInfo Info, double Start, double End)> group) => new {
            Pipeline = "render-v4-audio-sync", Tool = ExportCheckpoints.Tool(config.FfmpegPath), config.Crf,
            Pieces = group.Select(p => new { Source = ExportCheckpoints.Source(p.Path), p.Info, p.Start, p.End,
                Audio = audio?.Identity(p.Path, p.Start, p.End, p.Info.AudioTracks) }).ToArray()
        };
        var finalKey = ExportCheckpoints.Key(new { Stage = "final-v4-atomic-publish", Plan = Identity(pieces), Output = Path.GetFullPath(output),
            rejectBlackFrames, config.BlackPixelThreshold, config.BlackPictureThreshold });
        var finalReceipt = checkpoints.Read<EncodedCheckpoint>(finalKey);
        if (finalReceipt?.Matches(output) == true && Math.Abs(finalReceipt.Info.VideoDuration - expected) <= tolerance &&
            finalReceipt.Info.VideoPackets > 0 && (requiredFrames == null || finalReceipt.Info.VideoPackets == requiredFrames)) {
            cache[Path.GetFullPath(output)] = new(finalReceipt.File, finalReceipt.Info);
            if (finalReceipt.Verified) { validated[Path.GetFullPath(output)] = (finalReceipt.File, rejectBlackFrames); progress?.Complete("verifying"); return; }
        }
        var candidate = checkpoints.MediaPath("final_" + finalKey);
        EnsureOwned(scratch, candidate);
        var joinedKey = "joined_" + finalKey;
        var joined = checkpoints.Read<EncodedCheckpoint>(joinedKey);
        if (joined?.Matches(candidate) == true) cache[Path.GetFullPath(candidate)] = new(joined.File, joined.Info);
        else {
            var batches = new List<string>();
            double cursor = 0;
            foreach (var group in pieces.Chunk(32)) {
                token.ThrowIfCancellationRequested();
                var pcm = pieces.Count > 32;
                var key = ExportCheckpoints.Key(new { Stage = "encoded-v3", Plan = Identity(group), pcm });
                var path = checkpoints.MediaPath(key);
                EnsureOwned(scratch, path);
                var share = group.Sum(p => p.End - p.Start) / expected * (pcm ? 0.75 : 0.85);
                var scope = progress?.Slice(cursor, share);
                var receipt = checkpoints.Read<EncodedCheckpoint>(key);
                if (receipt?.Matches(path) == true) {
                    cache[Path.GetFullPath(path)] = new(receipt.File, receipt.Info); scope?.Complete("encoding");
                } else {
                    if (File.Exists(path)) File.Delete(path);
                    await RenderPiecesAsync(run, group.ToList(), path, token, scope, verifyOutput: false, pcmAudio: pcm, audio: audio);
                    var info = await ProbeAsync(path, token);
                    checkpoints.Save(key, new EncodedCheckpoint(MediaFileStamp.Read(path), info));
                }
                cursor += share;
                batches.Add(path);
            }
            if (batches.Count == 1) { File.Copy(batches[0], candidate, true); TransferCache(batches[0], candidate); }
            else await JoinEncodedBatchesAsync(batches, candidate, scratch, token, progress?.Slice(0.75, 0.1));
            joined = new EncodedCheckpoint(MediaFileStamp.Read(candidate), await ProbeAsync(candidate, token));
            checkpoints.Save(joinedKey, joined);
        }
        if (joined?.Verified == true && Math.Abs(joined.Info.VideoDuration - expected) <= tolerance) {
            validated[Path.GetFullPath(candidate)] = (joined.File, rejectBlackFrames); progress?.Complete("verifying");
        } else {
            await ValidateAsync(candidate, expected, token, tolerance, progress?.Slice(0.85, 0.15), rejectBlackFrames);
            checkpoints.Save(joinedKey, new EncodedCheckpoint(MediaFileStamp.Read(candidate), await ProbeAsync(candidate, token), true));
        }
        // A failed retry must not overwrite an earlier completed output. Even
        // direct recovery callers publish only after the candidate was verified.
        if (requiredFrames != null && (await ProbeAsync(candidate, token)).VideoPackets != requiredFrames)
            throw new InvalidDataException("Rendered frame count does not match the continued recordings. Raw recordings retained.");
        await VerifiedMediaPublish.MoveAsync(candidate, output, token, overwrite: !ExportCoverage.Same(Path.GetDirectoryName(output)!, Path.Combine(run.OutputDirectory, "Completed")));
        TransferCache(candidate, output);
        checkpoints.Save(finalKey, new EncodedCheckpoint(MediaFileStamp.Read(output), await ProbeAsync(output, token), true));
    }
    // The bundled AAC encoder can stall at 192 kb/s on mono tracks with short
    // transients separated by silence. Keep the stereo bitrate unchanged.
    private static string AudioBitrate(MediaInfo info) => info.AllAudioMono ? "128k" : "192k";

    private async Task JoinEncodedBatchesAsync(IReadOnlyList<string> sources, string output, string scratch, CancellationToken token, ProgressScope? progress)
    {
        // Video frames have already been encoded once. PCM intermediates avoid
        // AAC priming gaps; only audio is encoded during this stream-copy join.
        var list = Path.Combine(scratch, "concat_" + Guid.NewGuid().ToString("N") + ".txt");
        var lines = new List<string> { "ffconcat version 1.0" };
        double expected = 0;
        foreach (var path in sources) {
            var info = await ProbeAsync(path, token);
            expected += info.VideoDuration;
            lines.Add("file '" + Path.GetFullPath(path).Replace("\\", "/", StringComparison.Ordinal).Replace("'", "'\\''", StringComparison.Ordinal) + "'");
            lines.Add("duration " + Number(info.VideoDuration));
        }
        File.WriteAllLines(list, lines);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".part.mkv";
        try {
            // Matroska rounds PCM timestamps to milliseconds, while concat's
            // video duration can end before the last audio packet. Correct those
            // boundary gaps/overlaps, then feed AAC a strict sample-count clock.
            await FfmpegAsync(config.FfmpegPath, ["-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-n", "-f", "concat", "-safe", "0", "-i", list,
                "-map", "0", "-c:v", "copy", "-af", "aresample=48000:async=1:min_hard_comp=0.001:first_pts=0,asetpts=N/SR/TB",
                "-c:a", "aac", "-b:a", AudioBitrate(await ProbeAsync(sources[0], token)), "-ar", "48000", "-threads", "2", temporary], token, expected, progress, "joining");
            File.Move(temporary, output, true);
        } finally { if (File.Exists(temporary)) File.Delete(temporary); File.Delete(list); }
    }
    private async Task RenderPiecesAsync(RunManifest run, List<(string Path, MediaInfo Info, double Start, double End)> pieces, string output, CancellationToken token, ProgressScope? progress = null, bool verifyOutput = true, bool pcmAudio = false, AudioTimeline? audio = null)
    {
        var baseline = pieces[0].Info;
        if (pieces.Any(p => p.Info.Width != baseline.Width || p.Info.Height != baseline.Height || p.Info.AudioTracks != baseline.AudioTracks)) throw new InvalidDataException("OBS video/audio settings changed during recording.");
        var expected = pieces.Sum(p => p.End - p.Start);
        if (File.Exists(output)) { await ValidateAsync(output, expected, token, 0.15 + pieces.Count / 60.0, progress); return; }
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".part.mkv";
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-n", "-copyts" };
        foreach (var piece in pieces) args.AddRange(["-seek_timestamp", "1", "-ss", Number(Math.Max(0, piece.Start - 1)), "-threads:v", VideoDecoderThreads(pieces.Count), "-threads:a", "1", "-i", piece.Path]);
        var filters = new List<string>();
        var concatInputs = "";
        var concatTracks = Math.Max(1, baseline.AudioTracks);
        audio ??= new AudioTimeline();
        int nextInput = pieces.Count;
        for (int i = 0; i < pieces.Count; i++) {
            var piece = pieces[i];
            filters.Add($"[{i}:v:0]trim=start={Number(piece.Start)}:end={Number(piece.End)},setpts=PTS-STARTPTS[v{i}]");
            concatInputs += $"[v{i}]";
            for (int a = 0; a < baseline.AudioTracks; a++) {
                var slices = audio.Resolve(piece.Path, piece.Start, piece.End, a);
                var labels = "";
                for (int j = 0; j < slices.Length; j++) {
                    var slice = slices[j];
                    int input = i;
                    if (!ExportCoverage.Same(slice.Path, piece.Path)) {
                        input = nextInput++;
                        args.AddRange(["-seek_timestamp", "1", "-ss", Number(Math.Max(0, slice.Start - 1)), "-threads", "1", "-i", slice.Path]);
                    }
                    var label = slices.Length == 1 ? $"[a{i}_{a}]" : $"[a{i}_{a}_{j}]";
                    var duration = Number(slice.End - slice.Start);
                    filters.Add($"[{input}:a:{a}]atrim=start={Number(slice.Start)}:end={Number(slice.End)},asetpts=PTS-STARTPTS,aresample=48000,apad=whole_dur={duration},atrim=duration={duration}{label}");
                    labels += label;
                }
                if (slices.Length > 1) filters.Add($"{labels}concat=n={slices.Length}:v=0:a=1[a{i}_{a}]");
                concatInputs += $"[a{i}_{a}]";
            }
            if (baseline.AudioTracks == 0) {
                // concat cannot infer the duration of a single video frame.
                // A discarded silent clock track supplies the exact interval.
                filters.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={Number(piece.End - piece.Start)}[clock{i}]");
                concatInputs += $"[clock{i}]";
            }
        }
        var outputs = "[outv]" + string.Concat(Enumerable.Range(0, concatTracks).Select(a => $"[outa{a}]"));
        filters.Add($"{concatInputs}concat=n={pieces.Count}:v=1:a={concatTracks}{outputs}");
        if (baseline.AudioTracks == 0) filters.Add("[outa0]anullsink");
        var graph = Path.Combine(run.Directory, "graph_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(graph, string.Join(';', filters));
        args.AddRange(["-filter_complex_threads", "1", await FilterFileOptionAsync(token), graph, "-map", "[outv]"]);
        for (int a = 0; a < baseline.AudioTracks; a++) args.AddRange(["-map", $"[outa{a}]"]);
        args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", config.Crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-fps_mode", "passthrough", "-enc_time_base:v", "1:1000000", "-threads", "2", "-c:a", pcmAudio ? "pcm_s16le" : "aac", "-b:a", AudioBitrate(baseline), "-ar", "48000", temporary]);
        await FfmpegAsync(config.FfmpegPath, args, token, expected, verifyOutput ? progress?.Slice(0, 0.9) : progress, "encoding");
        if (verifyOutput) await ValidateAsync(temporary, expected, token, 0.15 + pieces.Count / 60.0, progress?.Slice(0.9, 0.1));
        File.Move(temporary, output, false);
        TransferCache(temporary, output);
        File.Delete(graph);
    }
    public async Task<string> MergeAsync(RunManifest run, MapRecording map, CancellationToken token)
    {
        var clips = map.SuccessfulClips.ToList();
        if (!map.Completed || clips.Count == 0 || clips.Any(c => c.SavedRevision != c.Revision || c.Path == null || !File.Exists(c.Path))) throw new InvalidDataException("Map has missing successful clips. Recovery files retained.");
        var folder = Path.Combine(run.OutputDirectory, "Completed");
        Directory.CreateDirectory(folder);
        var output = CompletedPath(run, map);
        if (File.Exists(output)) { await ValidateAsync(output, clips.Sum(c => c.SavedEnd - c.Start), token, 0.25 + clips.Count * 0.05); return output; }
        await JoinFilesAsync(clips.Select(c => c.Path!).ToArray(), output, Path.Combine(run.Directory, "merge", map.Id), token);
        await ValidateAsync(output, clips.Sum(c => c.SavedEnd - c.Start), token, 0.25 + clips.Count * 0.05);
        return output;
    }
    private async Task JoinFilesAsync(IReadOnlyList<string> originalSources, string output, string scratch, CancellationToken token, ProgressScope? progress = null)
    {
        Directory.CreateDirectory(scratch);
        IReadOnlyList<string> sources = originalSources;
        if (sources.Count > 32) {
            var batches = new List<string>();
            double cursor = 0;
            var durations = new List<double>();
            foreach (var source in sources) durations.Add((await ProbeAsync(source, token)).VideoDuration);
            var total = durations.Sum();
            int index = 0;
            foreach (var group in sources.Chunk(32)) {
                var batch = Path.Combine(scratch, "batch_" + Guid.NewGuid().ToString("N") + ".mkv");
                var share = durations.Skip(index).Take(group.Length).Sum() / total * 0.45;
                await JoinFilesAsync(group, batch, scratch, token, progress?.Slice(cursor, share));
                cursor += share; index += group.Length;
                batches.Add(batch);
            }
            sources = batches;
            await JoinFilesAsync(sources, output, scratch, token, progress?.Slice(0.45, 0.55));
            return;
        }
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".part.mkv";
        // AAC encoder padding makes file-level concat insert small gaps. Trim
        // each track to the actual video interval and join decoded streams.
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-n", "-copyts" };
        var filters = new List<string>();
        var inputs = "";
        int tracks = -1;
        double expected = 0;
        for (int i = 0; i < sources.Count; i++) {
            var info = await ProbeAsync(sources[i], token);
            expected += info.VideoDuration;
            if (tracks < 0) tracks = info.AudioTracks;
            if (tracks != info.AudioTracks) throw new InvalidDataException("Saved clips have incompatible audio tracks.");
            args.AddRange(["-threads:v", VideoDecoderThreads(sources.Count), "-threads:a", "1", "-i", sources[i]]);
            filters.Add($"[{i}:v:0]setpts=PTS-STARTPTS[v{i}]");
            inputs += $"[v{i}]";
            for (int a = 0; a < tracks; a++) {
                filters.Add($"[{i}:a:{a}]atrim=start={Number(info.FirstPts)}:end={Number(info.FirstPts + info.VideoDuration)},asetpts=PTS-STARTPTS[a{i}_{a}]");
                inputs += $"[a{i}_{a}]";
            }
            if (tracks == 0) {
                filters.Add($"anullsrc=r=48000:cl=stereo,atrim=duration={Number(info.VideoDuration)}[clock{i}]");
                inputs += $"[clock{i}]";
            }
        }
        var concatTracks = Math.Max(1, tracks);
        var outputs = "[v]" + string.Concat(Enumerable.Range(0, concatTracks).Select(a => $"[a{a}]"));
        filters.Add($"{inputs}concat=n={sources.Count}:v=1:a={concatTracks}{outputs}");
        if (tracks == 0) filters.Add("[a0]anullsink");
        var graph = Path.Combine(scratch, "graph_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(graph, string.Join(';', filters));
        args.AddRange(["-filter_complex_threads", "1", await FilterFileOptionAsync(token), graph, "-map", "[v]"]);
        for (int a = 0; a < tracks; a++) args.AddRange(["-map", $"[a{a}]"]);
        args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", config.Crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-fps_mode", "passthrough", "-enc_time_base:v", "1:1000000", "-threads", "2", "-c:a", "aac", "-b:a", AudioBitrate(await ProbeAsync(sources[0], token)), "-ar", "48000", temporary]);
        await FfmpegAsync(config.FfmpegPath, args, token, expected, progress?.Slice(0, 0.9), "encoding");
        await ValidateAsync(temporary, expected, token, 0.1, progress?.Slice(0.9, 0.1));
        File.Move(temporary, output, false);
        File.Delete(graph);
    }
    public async Task ValidateAsync(string path, double expected, CancellationToken token, double tolerance = 0.15, ProgressScope? progress = null, bool rejectBlackFrames = false)
    {
        path = Path.GetFullPath(path);
        var info = await ProbeAsync(path, token);
        if (Math.Abs(info.VideoDuration - expected) > tolerance) throw new InvalidDataException($"Export duration mismatch ({info.VideoDuration:F3}s / {expected:F3}s).");
        var stamp = MediaFileStamp.Read(path);
        if (validated.TryGetValue(path, out var checkedFile) && checkedFile.File == stamp && (!rejectBlackFrames || checkedFile.BlackChecked)) {
            progress?.Complete("verifying"); return;
        }
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-threads:v", VideoDecoderThreads(), "-threads:a", "1", "-i", path, "-map", "0" };
        if (rejectBlackFrames) args.AddRange(["-vf", BlackFrameCleaner.Filter(config)]);
        args.AddRange(["-fps_mode", "passthrough", "-enc_time_base:v", "1:1000000", "-f", "null", "-"]);
        var metadata = await FfmpegAsync(config.FfmpegPath, args, token,
            info.VideoDuration, progress, "verifying");
        if (rejectBlackFrames && BlackFrameCleaner.Parse(metadata, info.FirstPts + info.VideoDuration).Count > 0)
            throw new InvalidDataException("Black-frame verification failed. Raw recordings retained.");
        if (stamp != MediaFileStamp.Read(path)) throw new IOException("Video changed during final verification.");
        validated[path] = (stamp, rejectBlackFrames);
    }
    public static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*\r\n").ToHashSet();
        var result = new string(value.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(result)) result = "map";
        return string.Concat(result.EnumerateRunes().Take(70)).TrimEnd('.', ' ');
    }
    public static void EnsureOwned(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new InvalidDataException("File is outside the managed recording directory.");
        var current = new FileInfo(Path.GetFullPath(path)).Directory;
        while (current != null && current.FullName.Length >= fullRoot.TrimEnd(Path.DirectorySeparatorChar).Length) {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Managed directory must not contain links or junctions.");
            current = current.Parent;
        }
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Managed file must not be a link.");
    }
    public static async Task<string> FfmpegAsync(string executable, IEnumerable<string> args, CancellationToken token,
        double duration, ProgressScope? progress, string stage, double timestampOrigin = 0)
    {
        progress?.Update(0, stage);
        var arguments = progress == null ? args : new[] { "-nostats", "-stats_period", "0.5", "-progress", "pipe:2" }.Concat(args);
        var output = await ProcessAsync(executable, arguments, token, progress == null ? null : seconds =>
            progress.Update((seconds - timestampOrigin) / Math.Max(0.001, duration), stage));
        progress?.Complete(stage);
        return output;
    }
    public static async Task<string> ProcessAsync(string executable, IEnumerable<string> args, CancellationToken token, Action<double>? reportSeconds = null)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start " + executable);
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        Exception? progressFailure = null;
        async Task<string> ReadErrorsAsync()
        {
            var errors = new System.Text.StringBuilder();
            double? seconds = null;
            while (await process.StandardError.ReadLineAsync(token) is { } line) {
                var separator = line.IndexOf('=');
                var key = separator > 0 ? line[..separator] : "";
                if (reportSeconds != null && key == "out_time_us") {
                    if (double.TryParse(line[(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)) seconds = value / 1_000_000;
                } else if (reportSeconds != null && key == "progress") {
                    if (seconds is { } value && progressFailure == null) {
                        try { reportSeconds(value); }
                        catch (Exception ex) { progressFailure = ex; } // Keep draining pipes, even if a status write fails.
                    }
                } else if (reportSeconds == null || !(key is "frame" or "fps" or "bitrate" or "total_size" or "out_time_ms" or "out_time" or "dup_frames" or "drop_frames" or "speed" || key.StartsWith("stream_", StringComparison.Ordinal))) {
                    if (errors.Length < 1500) errors.AppendLine(line);
                }
            }
            return errors.ToString();
        }
        var stderr = reportSeconds == null ? process.StandardError.ReadToEndAsync(token) : ReadErrorsAsync();
        try { await Task.WhenAll(process.WaitForExitAsync(token), stderr, stdout); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(executable)} failed ({process.ExitCode}): {error[..Math.Min(error.Length, 1500)]}");
        if (progressFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(progressFailure).Throw();
        return output;
    }
}
