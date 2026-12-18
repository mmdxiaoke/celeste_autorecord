namespace CelesteAutoRecord.Core;

public static class VerifiedMediaPublish
{
    // Windows scanners/readers can briefly deny rename after final validation.
    // Retry only sharing/access failures, preserving the verified candidate and
    // any earlier destination until an atomic replace actually succeeds.
    public static async Task MoveAsync(string candidate, string destination, CancellationToken token, bool overwrite = true)
    {
        for (int attempt = 0; ; attempt++) {
            token.ThrowIfCancellationRequested();
            try { File.Move(candidate, destination, overwrite); return; }
            catch (Exception ex) when (Transient(ex)) {
                if (attempt >= 6) throw new IOException($"Cannot publish verified video: {candidate} -> {destination}. The files were retained; close applications holding the destination and retry.", ex);
                await Task.Delay(50 * (attempt + 1), token);
            }
        }
    }
    private static bool Transient(Exception ex) => ex is UnauthorizedAccessException ||
        ex is IOException && (ex.HResult & 0xFFFF) is 5 or 32 or 33;
}
