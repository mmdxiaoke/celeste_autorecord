using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static async Task TransientPublish()
    {
        var folder = Path.Combine(testRoot, "publish-sharing"); Directory.CreateDirectory(folder);
        var candidate = Path.Combine(folder, "verified.mkv"); var destination = Path.Combine(folder, "final.mkv");
        File.WriteAllText(candidate, "new verified media"); File.WriteAllText(destination, "previous media");
        var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pending = VerifiedMediaPublish.MoveAsync(candidate, destination, default);
        await Task.Delay(180);
        Check(!pending.IsCompleted && File.Exists(candidate), "A transient sharing conflict was not retried safely.");
        reader.Dispose(); await pending;
        Check(!File.Exists(candidate) && File.ReadAllText(destination) == "new verified media", "Verified media did not publish after the reader released it.");
        File.WriteAllText(candidate, "next verified media");
        using var persistentReader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool refused = false;
        try { await VerifiedMediaPublish.MoveAsync(candidate, destination, default); }
        catch (IOException ex) { refused = ex.Message.Contains(candidate, StringComparison.Ordinal) && ex.Message.Contains(destination, StringComparison.Ordinal); }
        Check(refused && File.ReadAllText(candidate) == "next verified media" && File.ReadAllText(destination) == "new verified media",
            "A persistent publication failure lost the candidate/destination or its path diagnostics.");
    }
}
