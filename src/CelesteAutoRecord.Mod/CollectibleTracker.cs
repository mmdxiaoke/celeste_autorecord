using Celeste;

namespace CelesteAutoRecord.Mod;

internal sealed class CollectibleTracker
{
    private readonly HashSet<EntityID> berries = [], keys = [];
    private bool cassette, heart;
    private int gems;
    public void Reset(Session session)
    {
        berries.Clear(); berries.UnionWith(session.Strawberries);
        keys.Clear(); keys.UnionWith(session.Keys);
        cassette = session.Cassette; heart = session.HeartGem;
        gems = 0;
        for (int i = 0; i < session.SummitGems.Length; i++) if (session.SummitGems[i]) gems |= 1 << i;
    }
    public IEnumerable<string> TakeNew(Session session)
    {
        // A following berry is not collected yet: dying can still lose it.
        foreach (var id in session.Strawberries) if (berries.Add(id)) yield return "strawberry:" + id.Key;
        foreach (var id in session.Keys) if (keys.Add(id)) yield return "key:" + id.Key;
        if (session.Cassette && !cassette) { cassette = true; yield return "cassette"; }
        if (session.HeartGem && !heart) { heart = true; yield return "heart"; }
        for (int i = 0; i < session.SummitGems.Length; i++) if (session.SummitGems[i] && (gems & (1 << i)) == 0) {
            gems |= 1 << i; yield return "summit:" + i;
        }
    }
}
