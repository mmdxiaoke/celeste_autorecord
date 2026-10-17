namespace CelesteAutoRecord.Core;

public sealed record ObsClockSample(double GameTime, double VideoTime, double RoundTripSeconds);

public static class ObsClock
{
    public static double Estimate(IEnumerable<ObsClockSample> samples)
    {
        var offsets = samples.Where(s => double.IsFinite(s.GameTime) && double.IsFinite(s.VideoTime) &&
                double.IsFinite(s.RoundTripSeconds) && s.RoundTripSeconds >= 0 && s.RoundTripSeconds <= 0.25)
            .OrderBy(s => s.RoundTripSeconds).Take(5).Select(s => s.VideoTime - s.GameTime).Order().ToArray();
        if (offsets.Length == 0) throw new InvalidDataException("No reliable OBS clock samples.");
        return offsets[offsets.Length / 2];
    }
    public static double Adjust(double offset, double estimate) => Math.Abs(estimate - offset) < 0.25
        ? offset + Math.Clamp(estimate - offset, -0.001, 0.001) : offset;
    public static double EstimateOrDefault(IEnumerable<ObsClockSample> samples, double offset)
    {
        try { return Estimate(samples); }
        catch (InvalidDataException) { return offset; }
    }
}
