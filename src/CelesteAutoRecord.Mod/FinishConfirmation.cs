namespace CelesteAutoRecord.Mod;

internal sealed class FinishConfirmation
{
    public const double WindowSeconds = 5;
    private string? mapKey;
    private double deadline;
    public bool Press(string key, double now)
    {
        if (mapKey == key && now < deadline) { Reset(); return true; }
        mapKey = key; deadline = now + WindowSeconds; return false;
    }
    public void Reset() { mapKey = null; deadline = 0; }
}
