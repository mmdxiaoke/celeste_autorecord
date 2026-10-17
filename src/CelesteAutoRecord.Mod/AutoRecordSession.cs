using Celeste.Mod;

namespace CelesteAutoRecord.Mod;

// Everest saves module sessions alongside Save and Quit. New map sessions and
// restarts receive a new instance, so footage cannot cross unrelated runs.
public sealed class AutoRecordSession : EverestModuleSession
{
    public string RouteId { get; set; } = Guid.NewGuid().ToString("N");
    public string Sid { get; set; } = "";
}
