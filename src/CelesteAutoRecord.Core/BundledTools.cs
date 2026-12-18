using System.IO.Compression;

namespace CelesteAutoRecord.Core;

public static class BundledTools
{
    public static void Extract(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries) {
            // PowerShell 5 Compress-Archive used backslashes in 0.2.0. ZIPs
            // from other packagers use '/', so normalize before matching.
            var path = entry.FullName.Replace('\\', '/');
            if (!path.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)) continue;
            var name = path[6..];
            var nestedWorker = name.StartsWith("runtime/", StringComparison.Ordinal) || name.StartsWith("worker/", StringComparison.Ordinal);
            if (name.Length == 0 || name.EndsWith('/') || name.Split('/').Any(p => p is "" or "." or ".." || p.Contains(':')) ||
                (!nestedWorker && (name.Contains('/') ||
                !(name is "ffmpeg.exe" or "ffprobe.exe" or "Library.ps1" or "Configure.ps1" or "Setup.ps1" or "ProcessVideo.ps1" or "RemoveBlackFrames.ps1" || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))))) continue;
            var target = Path.Combine(destination, name);
            MediaExporter.EnsureOwned(destination, target);
            if (File.Exists(target) && new FileInfo(target).Length == entry.Length) continue;
            var temporary = target + ".extract.tmp";
            MediaExporter.EnsureOwned(destination, temporary);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(temporary, true);
            File.Move(temporary, target, true);
        }
    }
}
