using Celeste;
using Monocle;

namespace CelesteAutoRecord.Mod;

// Completion/exit scenes do not have Level's normal HUD renderer. Render only
// our overlay so their other entities and completion artwork stay untouched.
internal sealed class RecorderOverlayRenderer : HiresRenderer
{
    public override void RenderContent(Scene scene)
    {
        var hud = scene.Entities.OfType<RecorderHud>().FirstOrDefault(h => h.Visible);
        if (hud == null) return;
        BeginRender();
        hud.Render();
        EndRender();
    }
}
