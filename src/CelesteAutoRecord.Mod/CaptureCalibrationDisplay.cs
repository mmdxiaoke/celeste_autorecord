using Celeste;
using CelesteAutoRecord.Core;
using Microsoft.Xna.Framework;
using Monocle;
using System.Runtime.InteropServices;

namespace CelesteAutoRecord.Mod;

internal sealed class CaptureCalibrationDisplay : ICaptureCalibrationDisplay
{
    private readonly object gate = new();
    private readonly List<MarkerObservation> observations = [];
    private volatile bool active;
    private volatile bool markerVisible;
    private double cleanFrame = double.NaN;
    private double updateTime;
    private double? audioRequested;
    private double? audioStarted;
    private FMOD.Sound? cue;
    private Level? held;
    private bool wasFrozen;
    public bool Active => active;
    public void Begin() { lock (gate) { observations.Clear(); audioRequested = audioStarted = null; Volatile.Write(ref cleanFrame, double.NaN); markerVisible = true; active = true; } }
    public void RequestAudioCue() { lock (gate) audioRequested = RecordClock.Now; }
    public double? AudioCueStart { get { lock (gate) return audioStarted; } }
    public IReadOnlyList<MarkerObservation> Snapshot() { lock (gate) return observations.ToArray(); }
    public void End() => active = false;
    public void GameUpdated(double time) => updateTime = time;
    public void HideMarker() => markerVisible = false;
    public double? CleanFrameTime => double.IsNaN(Volatile.Read(ref cleanFrame)) ? null : Volatile.Read(ref cleanFrame);

    // Freeze gameplay independently of the pause menu: the player may close
    // that menu during calibration. Never restore a stale Paused=true flag
    // after its menu has closed, which would leave no way to resume.
    public void Update(Scene? scene)
    {
        if (active || cue != null) {
            try { UpdateAudio(); }
            catch (Exception e) when (e is ExternalException or DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) {
                // A missing native audio binding must not interrupt picture calibration.
                cue = null;
            }
        }
        if (scene is not Level) GameUpdated(RecordClock.Now);
        if (held != null && (!active || !ReferenceEquals(held, scene))) {
            held.Frozen = wasFrozen; held = null;
        }
        if (active && scene is Level level) {
            if (held == null) { held = level; wasFrozen = level.Frozen; }
            level.Frozen = true;
        }
    }
    // Use Celeste's mixer on the game thread, including when OBS captures
    // only the game process. Never let a late request play during gameplay.
    private void UpdateAudio()
    {
        lock (gate) {
            if (!active || !markerVisible) {
                audioRequested = null;
                if (cue != null) {
                    if (Audio.AudioInitialized) cue.release();
                    cue = null;
                }
                return;
            }
            if (audioRequested is not { } requested) return;
            audioRequested = null;
            if (RecordClock.Now - requested > .15 || !Audio.AudioInitialized || Settings.Instance.SFXVolume <= 0) return;
            if (Audio.System.getLowLevelSystem(out var mixer) != FMOD.RESULT.OK ||
                mixer.getMasterChannelGroup(out var group) != FMOD.RESULT.OK) return;
            var data = AudioSyncCalibration.CuePcm();
            var format = new FMOD.CREATESOUNDEXINFO {
                cbsize = Marshal.SizeOf<FMOD.CREATESOUNDEXINFO>(), length = (uint)data.Length,
                numchannels = 1, defaultfrequency = AudioSyncCalibration.Rate, format = FMOD.SOUND_FORMAT.PCM16
            };
            if (mixer.createSound(data, FMOD.MODE.OPENMEMORY | FMOD.MODE.OPENRAW, ref format, out var sound) != FMOD.RESULT.OK) return;
            cue = sound;
            if (mixer.playSound(sound, group, true, out var channel) != FMOD.RESULT.OK ||
                channel.setVolume(Math.Clamp(Settings.Instance.SFXVolume / 10f, 0, 1)) != FMOD.RESULT.OK) return;
            var now = RecordClock.Now;
            if (now - requested <= .15 && channel.setPaused(false) == FMOD.RESULT.OK) audioStarted = now;
        }
    }
    public void Render()
    {
        if (!active) return;
        if (!markerVisible) { if (CleanFrameTime == null) Volatile.Write(ref cleanFrame, RecordClock.Now); return; }
        if (MarkerRendered(RecordClock.Now) is not { } id) return;
        Draw.Rect(200, 380, 1520, 320, Color.Black);
        for (int y = 0; y < CalibrationMarker.Rows; y++)
            for (int x = 0; x < CalibrationMarker.Columns; x++)
                if (CalibrationMarker.White(id, x, y)) Draw.Rect(240 + x * 40, 420 + y * 40, 40, 40, Color.White);
        ActiveFont.DrawOutline(RecorderText.Get("AUTORECORD_CALIBRATING"), new Vector2(960, 330), new Vector2(.5f, .5f), Vector2.One * .65f, Color.White, 2, Color.Black);
    }
    internal int? MarkerRendered(double rendered)
    {
        lock (gate) {
            if (!active || !markerVisible || observations.Count >= 4095) return null;
            int id = observations.Count + 1;
            // Match the phase used for checkpoint/position telemetry. Render
            // can happen milliseconds after Level.OnAfterUpdate on busy maps.
            observations.Add(new(id, updateTime > 0 ? updateTime : rendered, rendered));
            return id;
        }
    }
}
