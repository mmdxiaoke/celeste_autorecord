using System.Diagnostics;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public static class RecordClock
{
    public static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}

public sealed record MapInfo(string Key, string Sid, string Name, string Spawn, bool Partial = false,
    string? RouteId = null, int SaveSlot = -2, bool Resuming = false, bool RecordingStartedMidMap = false, bool IsLobby = false,
    string? DebugResumeFrom = null, string? RespawnPointId = null, string? Room = null, PlayerPosition? RespawnPosition = null, bool NewAttempt = false);
public enum CaptureLocation { OutsideMap, GameplayMap, LobbyMap }
public enum GameEventKind { MapStart, Checkpoint, Death, Respawn, Complete, MapExit, Collectible, Advance, Suspend, FinishRecording, DebugSuspend, RoomChange, ManualCheckpoint, PositionSample, TelescopeStart, TelescopeEnd, CompletionPending, JudgmentsPause, JudgmentsResume, Abandon }
public sealed record PlayerPosition(double X, double Y, string? Room);
public sealed record PositionSample(double Time, PlayerPosition Position);
public sealed record GameEvent(GameEventKind Kind, MapInfo Map, double Timestamp, string? CollectibleId = null, PlayerPosition? Position = null,
    double? LastAliveTime = null, double? PanelStart = null, double? GapStart = null, double? GapEnd = null,
    bool GoldenRestart = false);
public sealed record Notice(string Key, double Seconds = 0, string Detail = "", bool Error = false);
public sealed record RecorderStatus(bool Armed, bool Recording, string State, int PendingJobs = 0, ProcessingView? Processing = null);

public sealed class RecorderConfig
{
    public string ObsHost { get; set; } = "127.0.0.1";
    public int ObsPort { get; set; } = 4455;
    public string ObsPassword { get; set; } = "";
    public string OutputDirectory { get; set; } = DefaultOutputDirectory;
    public static string DefaultOutputDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) is { Length: > 0 } videos ? videos : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos"), "CelesteAutoRecord");
    public string FfmpegPath { get; set; } = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    public string FfprobePath { get; set; } = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
    // Automatic measures markers in this recording. The legacy offset is used
    // only after explicitly selecting Manual; never add it to a measurement.
    public string TimingMode { get; set; } = "Automatic";
    public bool CalibrateAudio { get; set; } = true;
    public int TimingProfileVersion { get; set; } = 2;
    public int CaptureOffsetMs { get; set; } = 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveCaptureOffsetMs => TimingMode == "Manual" ? CaptureOffsetMs : 0;
    public bool SyncObsClock { get; set; } = true;
    public int Crf { get; set; } = 18;
    public double PostRollSeconds { get; set; } = 1;
    public bool UseRespawnPositionJoin { get; set; } = true;
    public int RespawnDelayMs { get; set; }
    public int RespawnTimingProfileVersion { get; set; } = 2;
    public bool IgnoreQuickRoomReturns { get; set; } = true;
    public int DeathGuardMs { get; set; }
    public int CompletionBufferMs { get; set; } = 5000;
    public double TelescopeCameraTolerancePixels { get; set; } = 2;
    public bool RemoveTelescopeSegments { get; set; }
    public bool CleanRawAfterExport { get; set; }
    public bool SuspendAsDeath { get; set; } = true;
    public bool RecordMenusAndLobbies { get; set; }
    public bool ContinuousMenus { get; set; } = true;
    public bool RemoveBlackFrames { get; set; } = true;
    public int BlackDetectionProfileVersion { get; set; } = 2;
    public double BlackPixelThreshold { get; set; } = 0.05;
    public double BlackPictureThreshold { get; set; } = 0.975;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BackgroundToolsDirectory { get; set; }
    public static RecorderConfig Load(string path, string? bundledMedia = null)
    {
        var result = File.Exists(path) ? JsonSerializer.Deserialize<RecorderConfig>(File.ReadAllText(path), JsonFiles.Options)! : new RecorderConfig();
        if (File.Exists(path)) {
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            if (!saved.RootElement.TryGetProperty(nameof(TimingProfileVersion), out _)) {
                result.TimingMode = "Automatic";
                // Preserve custom overrides. Only retire the previous defaults.
                if (result.RespawnDelayMs is 60 or 120) result.RespawnDelayMs = 0;
                if (result.DeathGuardMs == 50) result.DeathGuardMs = 0;
            }
            if (!saved.RootElement.TryGetProperty(nameof(BlackDetectionProfileVersion), out _) &&
                result.BlackPixelThreshold == 0.02 && result.BlackPictureThreshold == 0.995) {
                result.BlackPixelThreshold = 0.05; result.BlackPictureThreshold = 0.975;
            }
        }
        result.FfmpegPath = ResolveTool(result.FfmpegPath, "ffmpeg", bundledMedia);
        result.FfprobePath = ResolveTool(result.FfprobePath, "ffprobe", bundledMedia);
        result.BackgroundToolsDirectory = bundledMedia;
        result.Validate();
        return result;
    }
    private static string ResolveTool(string saved, string name, string? bundled)
    {
        var executable = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        if (bundled != null && File.Exists(Path.Combine(bundled, executable)) &&
            (saved == name || saved == name + ".exe" || Path.IsPathFullyQualified(saved) && !File.Exists(saved)))
            return Path.Combine(bundled, executable);
        return saved;
    }
    public void Validate()
    {
        if (TimingMode is not ("Automatic" or "Manual")) throw new ArgumentException("Choose Automatic or Manual timing.");
        if (ObsHost is not ("127.0.0.1" or "localhost" or "::1")) throw new ArgumentException("OBS must run on this computer (127.0.0.1).");
        if (ObsPort is < 1 or > 65535) throw new ArgumentException("Invalid OBS port.");
        if (string.IsNullOrWhiteSpace(OutputDirectory) || !Path.IsPathFullyQualified(OutputDirectory)) throw new ArgumentException("Choose an absolute output directory.");
        if (CaptureOffsetMs is < -2000 or > 2000 || Crf is < 0 or > 30) throw new ArgumentException("Invalid timing offset or CRF.");
        if (!double.IsFinite(PostRollSeconds) || PostRollSeconds is < 0 or > 3) throw new ArgumentException("Post-roll must be between 0 and 3 seconds.");
        if (RespawnDelayMs is < 0 or > 1000 || DeathGuardMs is < 0 or > 500) throw new ArgumentException("Invalid respawn/death buffer.");
        if (CompletionBufferMs is < 0 or > 5000) throw new ArgumentException("Completion buffer must be between 0 and 5000 milliseconds.");
        if (!double.IsFinite(TelescopeCameraTolerancePixels) || TelescopeCameraTolerancePixels is < 0 or > 32)
            throw new ArgumentException("Telescope camera tolerance must be between 0 and 32 game pixels.");
        if (!double.IsFinite(BlackPixelThreshold) || BlackPixelThreshold is < 0 or > 0.2 ||
            !double.IsFinite(BlackPictureThreshold) || BlackPictureThreshold is < 0.9 or > 1)
            throw new ArgumentException("Invalid black-frame detection thresholds.");
    }
}

public sealed class RunManifest
{
    public int Schema { get; set; } = 2;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Directory { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public bool RecordingStopped { get; set; }
    // Historical diagnostics; verified export coverage determines cleanup safety.
    public bool HadError { get; set; }
    public string OriginalObsDirectory { get; set; } = "";
    public List<MapRecording> Maps { get; set; } = [];
    public List<string> RawFiles { get; set; } = [];
    public string? RawExtension { get; set; }
    public Dictionary<string, CachedMediaInfo> RawMedia { get; set; } = [];
    public List<ExcludedInterval> ExcludedIntervals { get; set; } = [];
    public List<ObsClockSample> ClockSamples { get; set; } = [];
    public int CaptureOffsetMs { get; set; }
    public PictureCalibration? PictureCalibration { get; set; }
    public double? ClockTailCorrectionSeconds { get; set; }
    public string ClockTailStatus { get; set; } = "legacy";
    public int SuppressedRoomCheckpoints { get; set; }
    public bool IncludeJudgmentFrames { get; set; }
    public long ManifestRevision { get; set; }
    public int RecordingProcessId { get; set; }
    public DateTimeOffset RecordingProcessStarted { get; set; }
    public double RecordingPostRollSeconds { get; set; } = 1;
    public double RecordingDeathGuardSeconds { get; set; }
}
public sealed record ExcludedInterval(double Start, double End, string Reason = "telescope");
public sealed class MapRecording
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Key { get; set; } = "";
    public string Sid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Room { get; set; }
    public bool UsesRespawnPositionJoin { get; set; }
    public double? GameplayEnd { get; set; }
    public bool IsLobby { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public SavedClip? Intro { get; set; }
    public int GoldenRestarts { get; set; }
    public int FailedAttempts { get; set; }
    public string? RouteId { get; set; }
    public int SaveSlot { get; set; } = -2;
    public bool Suspended { get; set; }
    public bool DebugSuspended { get; set; }
    public string ResumeSpawn { get; set; } = "";
    public bool Partial { get; set; }
    public bool Completed { get; set; }
    public bool UserFinished { get; set; }
    public bool Exited { get; set; }
    public string? FinalPath { get; set; }
    public VerifiedExport? ExportedTo { get; set; }
    public List<Attempt> Attempts { get; set; } = [];
    public List<SavedClip> PrefixClips { get; set; } = [];
    public List<SavedClip> ManualClips { get; set; } = [];
    public HashSet<string> Collected { get; set; } = [];
    public string Interruption { get; set; } = "";
    public bool Abandoned { get; set; }
    public string? PreviousRunId { get; set; }
    public string? PreviousMapId { get; set; }
    public List<ResumePoint> ResumePoints { get; set; } = [];
    public MapInfo? PendingContinuationEntry { get; set; }
    public bool SeparateRecording { get; set; }
    public bool IncompleteEnding { get; set; }
    public SourceAudit? SourceAudit { get; set; }
    public bool HasLocalFootage(string runId) => Attempts.Any(a => a.Clip is { } c &&
        c.SourceRunId == runId && c.RequestedEnd > c.Start + .001);
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<SavedClip> SuccessfulClips => PrefixClips.Concat(Intro != null && PrefixClips.Count == 0 && Attempts.Any(a => a.Clip != null) ? new[] { Intro } : Array.Empty<SavedClip>()).Concat(Attempts.Where(a => a.Clip != null).Select(a => a.Clip!));
}
public sealed class Attempt
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double Start { get; set; }
    public string Spawn { get; set; } = "";
    public string LastCheckpoint { get; set; } = "";
    public string? CheckpointIdentity { get; set; }
    public bool Alive { get; set; } = true;
    public double? PendingEnd { get; set; }
    public double? ConfirmedEnd { get; set; }
    public RespawnApproach? Approach { get; set; }
    public SavedClip? Clip { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public List<PositionSample> PendingPositions { get; set; } = [];
}
public sealed class RespawnApproach
{
    public double UpdatedAt { get; set; }
    public PlayerPosition? Target { get; set; }
    public double? ReachedAt { get; set; }
}
public sealed class SavedClip
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double Start { get; set; }
    public double RequestedEnd { get; set; }
    public double SavedEnd { get; set; }
    public int Revision { get; set; }
    public int SavedRevision { get; set; }
    public bool IsIntro { get; set; }
    public bool Manual { get; set; }
    public string? Path { get; set; }
    // Schema 2: journaled interval, never a checkpoint video export. Legacy
    // fields above remain readable to recover or continue 0.1.x recordings.
    public string? SourceRunId { get; set; }
    public string? MapSessionId { get; set; }
    public List<SourceRange> Sources { get; set; } = [];
    public PositionJoin? PositionJoin { get; set; }
    public bool IncludeEndFrame { get; set; }
    public double? DeathLimit { get; set; }
}
public sealed record SourceRange(string RunId, string FileName, double Start, double End);
public sealed record VerifiedExport(string RunId, string MapId, string FinalPath, MediaFileStamp File);
public sealed record ClipRequest(MapRecording Map, SavedClip Clip, double Start, double End, int Revision);
public sealed record ResumePoint(string Spawn, string? ClipId, double End, List<string> Collected, string? SourceRunId = null);

public static class JsonFiles
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public static void Save(string path, object value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            JsonSerializer.Serialize(file, value, value.GetType(), Options);
        File.Move(temporary, path, true);
    }
    public static RunManifest ReadManifest(string path)
    {
        for (int retry = 0; ; retry++) {
            try {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var run = JsonSerializer.Deserialize<RunManifest>(file, Options) ?? throw new InvalidDataException("Empty manifest.");
                if (run.Schema is not (1 or 2)) throw new InvalidDataException("Unsupported manifest schema.");
                return run;
            } catch (IOException ex) when (OperatingSystem.IsWindows() && retry < 4 && (ex.HResult & 0xFFFF) is 5 or 32 or 33) {
                Thread.Sleep(10 * (retry + 1));
            }
        }
    }
    public static void SaveDurable(string path, object value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536)) {
            JsonSerializer.Serialize(file, value, value.GetType(), Options);
            file.Flush(true);
        }
        for (int retry = 0; ; retry++) {
            try {
                if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
                else File.Move(temporary, path);
                break;
            } catch (IOException ex) when (OperatingSystem.IsWindows() && retry < 4 && (ex.HResult & 0xFFFF) is 5 or 32 or 33) {
                Thread.Sleep(10 * (retry + 1));
            }
        }
    }
}
