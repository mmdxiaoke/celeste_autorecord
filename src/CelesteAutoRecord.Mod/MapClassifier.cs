using Celeste;
using CelesteAutoRecord.Core;
using Monocle;

namespace CelesteAutoRecord.Mod;

internal static class MapClassifier
{
    private const string ChapterPanelType = "Celeste.Mod.CollabUtils2.Triggers.ChapterPanelTrigger";
    public static bool IsChapterPanelType(Type? type)
    {
        for (; type != null; type = type.BaseType)
            if (type.FullName == ChapterPanelType) return true;
        return false;
    }
    public static CaptureLocation Classify(MapData? map, IEnumerable<Entity>? loadedEntities = null)
    {
        // Scan every room, including triggers outside the current room. Warp
        // pedestals spawn a ChapterPanelTrigger at runtime in CollabUtils2.
        if (map?.Levels == null || map.Levels.Count == 0) return CaptureLocation.OutsideMap;
        foreach (var room in map.Levels) {
            foreach (var data in (room.Entities ?? []).Concat(room.Triggers ?? []))
                if (data.Name is "CollabUtils2/ChapterPanelTrigger" or "CollabUtils2/ExitFromGymTrigger" or "CollabUtils2/WarpPedestal")
                    return CaptureLocation.LobbyMap;
        }
        if (loadedEntities?.Any(entity => IsChapterPanelType(entity.GetType())) == true) return CaptureLocation.LobbyMap;
        return CaptureLocation.GameplayMap;
    }
}
