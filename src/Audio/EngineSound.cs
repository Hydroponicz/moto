using Godot;
using Moto.DebugTools;

namespace Moto.Audio;

/// <summary>
/// A looping engine: one or two recorded loops (low / high rpm) played at a pitch that follows
/// the engine, crossfaded by <see cref="Blend"/>, louder under <see cref="Throttle"/>. Fades in
/// when <see cref="Running"/> turns on and out when it turns off (getting in and out).
/// Loops live in res://audio (see docs/AUDIO_CREDITS.md).
/// </summary>
public partial class EngineSound : Node3D
{
    // ---- global mix (audio.* cvars, registered by Main)
    public static float MasterDb = 0f;
    public static bool Enabled = true;

    public bool Running;
    public float Pitch = 1f;       // low layer pitch scale
    public float HighPitch = 1f;   // high layer pitch scale
    public float Blend;            // 0 = low layer only, 1 = high layer only
    public float Throttle;         // 0..1
    public float VolumeDb = 0f;    // this engine's level
    public float ThrottleDb = 6f;  // how much louder at full throttle
    public float UnitSize = 10f;   // distance (m) at which it's at full level
    public float FadeTime = 0.8f;

    /// <summary>0..1 fade-in level (for tests and the HUD).</summary>
    public float Level { get; private set; }
    public bool HasSound => _low != null;
    public float PlayingPitch => _low?.PitchScale ?? 0f;

    private AudioStreamPlayer3D _low, _high;

    public static AudioStream Load(string name)
    {
        string path = $"res://audio/{name}.ogg";
        if (!ResourceLoader.Exists(path)) { Dbg.Error($"missing sound {path}"); return null; }
        var s = GD.Load<AudioStream>(path);
        if (s is AudioStreamOggVorbis ogg) ogg.Loop = true;
        return s;
    }

    public void SetLayers(AudioStream low, AudioStream high)
    {
        _low?.QueueFree(); _high?.QueueFree();
        _low = low != null ? MakePlayer(low) : null;
        _high = high != null ? MakePlayer(high) : null;
    }

    private AudioStreamPlayer3D MakePlayer(AudioStream s)
    {
        var p = new AudioStreamPlayer3D
        {
            Stream = s,
            UnitSize = UnitSize,
            MaxDb = 6f,
            AttenuationFilterCutoffHz = 6000f,
            DopplerTracking = AudioStreamPlayer3D.DopplerTrackingEnum.Disabled,
            VolumeDb = -80f,
        };
        AddChild(p);
        return p;
    }

    public override void _Process(double delta)
    {
        if (_low == null) return;
        float dt = (float)delta;
        bool on = Running && Enabled;
        Level = Mathf.MoveToward(Level, on ? 1f : 0f, dt / Mathf.Max(FadeTime, 0.01f));
        float gain = Level * Mathf.DbToLinear(VolumeDb + MasterDb + ThrottleDb * (Mathf.Clamp(Throttle, 0f, 1f) - 1f));
        float b = _high != null ? Mathf.Clamp(Blend, 0f, 1f) : 0f;
        // Equal-power crossfade so the mix doesn't dip in the middle.
        Drive(_low, Pitch, gain * Mathf.Cos(b * Mathf.Pi * 0.5f));
        if (_high != null) Drive(_high, HighPitch, gain * Mathf.Sin(b * Mathf.Pi * 0.5f));
    }

    private void Drive(AudioStreamPlayer3D p, float pitch, float gain)
    {
        p.UnitSize = UnitSize;
        p.PitchScale = Mathf.Clamp(pitch, 0.25f, 4f);
        p.VolumeDb = Mathf.LinearToDb(Mathf.Max(gain, 1e-4f));
        bool want = gain > 1e-3f;
        if (want && !p.Playing) p.Play((float)GD.RandRange(0.0, 1.0));
        else if (!want && p.Playing) p.Stop();
    }
}
