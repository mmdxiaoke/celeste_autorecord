using Celeste;

namespace CelesteAutoRecord.Mod;

internal sealed class CollectibleTracker
{
    private readonly HashSet<string> known = [];
    public void Reset(Session session)
    {
        known.Clear();
        known.UnionWith(Current(session));
    }
    public IEnumerable<string> TakeNew(Session session)
    {
        foreach (var id in Current(session)) if (known.Add(id)) yield return id;
    }
    private static IEnumerable<string> Current(Session session)
    {
        // A following berry is not collected yet: dying can still lose it.
        foreach (var id in session.Strawberries) yield return "strawberry:" + id.Key;
        foreach (var id in session.Keys) yield return "key:" + id.Key;
        if (session.Cassette) yield return "cassette";
        if (session.HeartGem) yield return "heart";
        for (int i = 0; i < session.SummitGems.Length; i++) if (session.SummitGems[i]) yield return "summit:" + i;
    }
}
