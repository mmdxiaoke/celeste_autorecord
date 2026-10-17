namespace CelesteAutoRecord.Core;

// Nested, duration-weighted scopes keep progress continuous across batches,
// re-encoding and validation. Only successful operations complete a scope.
public sealed class ProgressScope(Action<double, string> report, double start = 0, double length = 1)
{
    public ProgressScope Slice(double from, double size) => new(report, start + length * from, length * size);
    public void Update(double fraction, string stage)
    {
        if (double.IsFinite(fraction)) report(start + length * Math.Clamp(fraction, 0, 1), stage);
    }
    public void Complete(string stage) => Update(1, stage);
}

// Learn from this job on this machine. A recent window reacts to contention
// and faster/slower stages; the whole-job average limits abrupt ETA changes.
public sealed class ProgressEstimator
{
    private readonly Queue<(double Time, double Fraction)> samples = new();
    private readonly double started;
    private double fraction;
    private double? smoothedRate;
    public ProgressEstimator(double started) => this.started = started;
    public double Fraction => fraction;
    public void Observe(double value, double now)
    {
        if (!double.IsFinite(value) || !double.IsFinite(now) || now < started) return;
        value = Math.Clamp(value, fraction, 0.99); // Publishing/cleanup must succeed before 100%.
        if (value <= fraction) return;
        fraction = value;
        samples.Enqueue((now, value));
        while (samples.Count > 2 && now - samples.Peek().Time > 10) samples.Dequeue();
        var elapsed = now - started;
        if (elapsed < 2 || fraction < 0.01) return;
        var average = fraction / elapsed;
        var first = samples.Peek();
        var recent = now - first.Time >= 2 ? (fraction - first.Fraction) / (now - first.Time) : average;
        var rate = average * 0.65 + recent * 0.35;
        smoothedRate = smoothedRate is { } old ? old * 0.65 + rate * 0.35 : rate;
    }
    public double? Remaining(double now)
    {
        if (smoothedRate is not { } rate || rate <= 0 || !double.IsFinite(rate)) return null;
        // If progress pauses, grow the estimate instead of counting down to a
        // fictitious completion while FFmpeg is stalled or probing a file.
        var stalled = samples.Count == 0 ? 0 : Math.Max(0, now - samples.Last().Time - 2);
        return Math.Clamp((1 - fraction) / rate + stalled, 1, 7 * 86400);
    }
}

public sealed record ProcessingView(string State, string Stage, string MapName, double? Fraction,
    double? RemainingSeconds, double ElapsedSeconds, int QueuedJobs, bool Delayed);

public static class ProcessingViews
{
    public static ProcessingView? Create(IEnumerable<ProcessingStatus> states, int totalJobs, DateTimeOffset now)
    {
        if (totalJobs <= 0) return null;
        var active = states.Where(s => s.State is not ("completed" or "failed"))
            .OrderBy(s => s.State is "waiting" or "pending" ? 1 : 0).ThenBy(s => s.ProcessStarted).FirstOrDefault();
        if (active == null) return new("pending", "preparing", "", null, null, 0, totalJobs - 1, false);
        var waiting = active.State is "waiting" or "pending";
        var delayed = !waiting && ((now - active.Updated).TotalSeconds > 5 ||
            active.Fraction is > 0 && (now - active.ProgressUpdated).TotalSeconds > 20);
        var fraction = !waiting && active.Fraction is { } f && double.IsFinite(f) ? Math.Clamp(f, 0, 0.99) : (double?)null;
        var eta = !waiting && !delayed && active.EstimatedRemainingSeconds is { } e && double.IsFinite(e) && e > 0 ? e : (double?)null;
        return new(active.State, active.Stage, active.MapName, fraction, eta, Math.Max(0, active.ElapsedSeconds), Math.Max(0, totalJobs - 1), delayed);
    }
}
