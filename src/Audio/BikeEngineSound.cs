using Godot;
using Moto.Bike;
using Moto.DebugTools;

namespace Moto.Audio;

/// <summary>
/// The dirt bike's engine: an idle loop and an on-load rev loop from a single-cylinder bike,
/// each pitched by rpm against the rpm it was recorded at, crossfaded between the two.
/// </summary>
public partial class BikeEngineSound : EngineSound
{
    public DirtBike Bike;
    public System.Func<bool> IsRunning;

    public float IdleRefRpm = 2200f;   // the idle loop's recorded rpm (18 Hz firing)
    public float RevRefRpm = 5000f;    // the rev loop's recorded rpm (~42 Hz firing)
    public float BlendFrom = 2600f, BlendTo = 5500f;
    public float PitchCurve = 0.85f;   // < 1 squeezes very high rpm so it doesn't chipmunk
    public float OffThrottleDb = -5f;  // rev layer when the throttle is shut (engine braking)

    public override void _Ready()
    {
        SetLayers(Load("engine_bike_idle"), Load("engine_bike_rev"));
        UnitSize = 8f;
        VolumeDb = -2f;
        FadeTime = 0.4f;
        void F(string name, string label, System.Func<float> get, System.Action<float> set, float min, float max, float step, string help = null) =>
            Dbg.Float($"audio.bike_{name}", label, get, set, min, max, step, help, this, persist: true);
        F("idle_rpm", "Bike idle loop rpm", () => IdleRefRpm, v => IdleRefRpm = v, 800f, 6000f, 50f, "The rpm the idle recording was made at: higher = lower pitch.");
        F("rev_rpm", "Bike rev loop rpm", () => RevRefRpm, v => RevRefRpm = v, 2000f, 12000f, 100f, "The rpm the rev recording was made at.");
        F("blend_from", "Idle → rev blend start (rpm)", () => BlendFrom, v => BlendFrom = v, 1000f, 10000f, 100f);
        F("blend_to", "Idle → rev blend end (rpm)", () => BlendTo, v => BlendTo = v, 1500f, 12000f, 100f);
        F("pitch_curve", "Pitch curve", () => PitchCurve, v => PitchCurve = v, 0.4f, 1.2f, 0.05f, "1 = pitch exactly follows rpm; lower squeezes the top end.");
        F("volume", "Bike engine volume (dB)", () => VolumeDb, v => VolumeDb = v, -40f, 12f, 1f);
        Dbg.Watch("audio.bike", () => $"rpm {Bike?.Rpm:0}  pitch {Pitch:0.00}/{HighPitch:0.00}  blend {Blend:0.00}  level {Level:0.00}", this);
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public override void _Process(double delta)
    {
        if (Bike != null)
        {
            float rpm = Mathf.Max(Bike.Rpm, 300f);
            Running = IsRunning?.Invoke() ?? true;
            Pitch = Mathf.Pow(rpm / IdleRefRpm, PitchCurve);
            HighPitch = Mathf.Pow(rpm / RevRefRpm, PitchCurve);
            Blend = Mathf.SmoothStep(BlendFrom, BlendTo, rpm);
            Throttle = 0.35f + 0.65f * Bike.InThrottle;
            ThrottleDb = -OffThrottleDb;
        }
        base._Process(delta);
    }
}
