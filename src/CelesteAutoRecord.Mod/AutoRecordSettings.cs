using Celeste.Mod;
using Microsoft.Xna.Framework.Input;

namespace CelesteAutoRecord.Mod;

public enum RecordingMode { ModeA, ModeB }

public sealed class AutoRecordSettings : EverestModuleSettings
{
    [SettingName("AUTORECORD_TOGGLE_KEY")]
    [DefaultButtonBinding(new Buttons[] { }, new[] { Keys.LeftControl, Keys.O })]
    public ButtonBinding RecordingCombination { get; set; } = new() { Keys = [Keys.LeftControl, Keys.O], Buttons = [] };
    [SettingName("AUTORECORD_FINISH_KEY")]
    [DefaultButtonBinding(new Buttons[] { }, new[] { Keys.LeftControl, Keys.F })]
    public ButtonBinding FinishCombination { get; set; } = new() { Keys = [Keys.LeftControl, Keys.F], Buttons = [] };
    [SettingName("AUTORECORD_MANUAL_KEY")]
    [DefaultButtonBinding(new Buttons[] { }, new[] { Keys.LeftControl, Keys.P })]
    public ButtonBinding ManualCheckpointCombination { get; set; } = new() { Keys = [Keys.LeftControl, Keys.P], Buttons = [] };
    [SettingName("AUTORECORD_CLEANUP_KEY")]
    public ButtonBinding CleanupCombination { get; set; } = new() { Keys = [], Buttons = [] };
    [SettingName("AUTORECORD_SKIP_SAVED_STATE")]
    public bool SkipSavedStateRecording { get; set; }
    [SettingName("AUTORECORD_RECORD_EXCLUDED")]
    public bool RecordMenusAndLobbies { get; set; }
    [SettingName("AUTORECORD_INTRO")]
    public bool KeepIntro { get; set; } = true;
    [SettingName("AUTORECORD_INTRO_LIMIT"), SettingRange(0, 120)]
    public int IntroLimitSeconds { get; set; }
    [SettingName("AUTORECORD_CONTINUOUS")]
    public bool ContinuousMenus { get; set; } = true;
    [SettingName("AUTORECORD_LOBBY_WALK")]
    public bool KeepLobbyWalk { get; set; }
    [SettingName("AUTORECORD_KEEP_CARD")]
    public bool KeepCard { get; set; } = true;
    [SettingName("AUTORECORD_STATS")]
    public bool KeepStats { get; set; } = true;
    [SettingName("AUTORECORD_STATS_HOLD"), SettingRange(0, 5)]
    public int StatsHoldSeconds { get; set; } = 1;
    [SettingName("AUTORECORD_GOLDEN")]
    public bool ContinuousGolden { get; set; } = true;
    [SettingIgnore]
    public Dictionary<string, bool> LobbyOverrides { get; set; } = new();
    [SettingName("AUTORECORD_QUICK_RETURNS")]
    public bool IgnoreQuickRoomReturns { get; set; } = true;
    [SettingName("AUTORECORD_MINIMAL_DISPLAY")]
    public bool MinimalDisplay { get; set; } = true;
    [SettingName("AUTORECORD_HIDE_WHILE_RECORDING")]
    public bool HideAllWhileRecording { get; set; }
    [SettingIgnore]
    public RecordingMode Mode { get; set; } = RecordingMode.ModeA;
    // Keep the old YAML property readable so existing players retain their
    // choice. It serializes the same choice as Mode and has no duplicate menu.
    [SettingIgnore]
    public bool UseRespawnPositionJoin {
        get => Mode == RecordingMode.ModeA;
        set => Mode = value ? RecordingMode.ModeA : RecordingMode.ModeB;
    }
    [SettingName("AUTORECORD_SHOW_STATUS")]
    public bool ShowStatus { get; set; } = true;
    [SettingName("AUTORECORD_NOTICES")]
    public bool ShowNotices { get; set; } = true;
}
