using System.Security.Cryptography;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

// Receipts are committed only after a subprocess finishes successfully. A killed
// scan/encoder leaves no receipt, so an incomplete artifact can never be reused.
public sealed class ExportCheckpoints
{
    private readonly string root;
    public ExportCheckpoints(string scratch)
    {
        root = Path.Combine(scratch, "checkpoints");
        MediaExporter.EnsureOwned(scratch, Path.Combine(root, ".check"));
        Directory.CreateDirectory(root);
    }
    public static string Key(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    public static object Tool(string path) => new { Path = Path.GetFullPath(path), File = File.Exists(path) ? MediaFileStamp.Read(path) : null };
    public static object Source(string path) => new { Path = Path.GetFullPath(path), File = MediaFileStamp.Read(path) };
    public string MediaPath(string key) => Path.Combine(root, "encoded_" + key + ".mkv");
    public T? Read<T>(string key) where T : class
    {
        var path = Path.Combine(root, key + ".json");
        MediaExporter.EnsureOwned(root, path);
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonFiles.Options); }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }
    public void Save(string key, object value)
    {
        var path = Path.Combine(root, key + ".json");
        MediaExporter.EnsureOwned(root, path);
        MediaExporter.EnsureOwned(root, path + ".tmp");
        JsonFiles.Save(path, value);
    }
    public static void CleanMedia(string scratch)
    {
        var root = Path.Combine(scratch, "checkpoints");
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.EnumerateFiles(root, "*.mkv")) {
            MediaExporter.EnsureOwned(scratch, path);
            File.Delete(path);
        }
    }
}

public sealed record BlackScanCheckpoint(List<VideoRange> Cuts);
public sealed record EncodedCheckpoint(MediaFileStamp File, MediaInfo Info, bool Verified = false)
{
    public bool Matches(string path) => File != null && Info != null && double.IsFinite(Info.VideoDuration) && Info.VideoDuration > 0 &&
        double.IsFinite(Info.FirstPts) && Info.Width > 0 && Info.Height > 0 && Info.AudioTracks >= 0 && File.Matches(path);
}
