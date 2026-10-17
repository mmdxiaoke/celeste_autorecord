using System.Reflection;
using Celeste;

namespace CelesteAutoRecord.Mod;

internal sealed class CompletionTail(double started, double bufferSeconds, bool expectPicture)
{
    private double? visibleSince;
    private double? lastRendered;
    private int renderedFrames;
    public double Started { get; } = started;
    public bool ExpectPicture { get; private set; } = expectPicture;
    public void SkipPicture() => ExpectPicture = false;
    public void PictureRendered(double now, bool ready)
    {
        if (!ready) { visibleSince = null; renderedFrames = 0; return; }
        visibleSince ??= now;
        if (lastRendered != now) renderedFrames++;
        lastRendered = now;
    }
    public double? ReadyAt(double now) => ExpectPicture
        ? visibleSince is { } visible && renderedFrames >= 2 && lastRendered >= visible + bufferSeconds ? lastRendered : null
        : now >= Started + bufferSeconds ? Started + bufferSeconds : null;
    public double FinishEarly(double now) => Math.Max(Started, Math.Min(now,
        ExpectPicture ? lastRendered ?? now : Started + bufferSeconds));
}

// Observe the completion renderer without changing its UI or animation. A
// scene switch or a finished loading thread is not proof that a frame drew.
internal sealed class CompletionPictureObserver
{
    private static readonly FieldInfo? RendererField = typeof(AreaComplete).GetField("complete", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FinishedField = typeof(AreaComplete).GetField("finishedSlide", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? FadeField = typeof(CompleteRenderer).GetField("fadeAlpha", BindingFlags.Instance | BindingFlags.NonPublic);
    private CompleteRenderer? renderer;
    private Action? callback;
    public static bool HasPicture(Session session)
    {
        var area = AreaData.Get(session);
        if (!string.IsNullOrWhiteSpace(area.Meta?.CompleteScreen?.Atlas)) return true;
        var name = area.CompleteScreenName;
        return !string.IsNullOrEmpty(name) && GFX.CompleteScreensXml?["Screens"]?[name] is { } xml &&
            !string.IsNullOrWhiteSpace(xml.GetAttribute("atlas"));
    }
    public void Attach(AreaComplete scene, Action<bool> rendered)
    {
        Reset();
        if (RendererField?.GetValue(scene) is not CompleteRenderer complete) return;
        renderer = complete;
        callback = () => rendered(FinishedField?.GetValue(scene) is true && FadeField?.GetValue(complete) is float fade && fade <= 0.001f);
        complete.RenderPostUI += callback;
    }
    public void Reset()
    {
        if (renderer != null && callback != null) renderer.RenderPostUI -= callback;
        renderer = null; callback = null;
    }
}
