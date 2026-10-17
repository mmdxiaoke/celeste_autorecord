namespace CelesteAutoRecord.Core;

public sealed record MediaFileStamp(long Length, long LastWriteUtcTicks)
{
    public static MediaFileStamp Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("Recording source is missing.", path);
        return new(file.Length, file.LastWriteTimeUtc.Ticks);
    }
    public bool Matches(string path) => File.Exists(path) && this == Read(path);
}

public sealed record CachedMediaInfo(MediaFileStamp File, MediaInfo Info);
public sealed record CompletedExport(string Path, BlackCleanupResult Cleanup);
