using System;
using Godot;
using Moto.Audio;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Build;

/// <summary>
/// Shared base for the tracked machines (excavator, bulldozer): tank-steered tracks that follow
/// the ground, a climb limit, track packing and track marks pressed into the soil, an engine
/// sound, and the debug entries for all of that under the machine's cvar prefix.
///
/// A kinematic body moved in _PhysicsProcess (the bike bumps into it). Subclasses read their own
/// controls, call <see cref="Drive"/> and do their tool work in <see cref="Simulate"/>.
/// </summary>
public abstract partial class TrackedMachine : AnimatableBody3D
{
    public DeformableTerrain Terrain;
    public TerraformTool Store;
    /// <summary>The player is in it.</summary>
    public bool Active;

    /// <summary>Cvar / command prefix, e.g. "excavator".</summary>
    public abstract string Prefix { get; }
    public abstract string DisplayName { get; }

    // ---- geometry (m). Body origin is on the ground at the centre of the tracks; -Z forward.
    protected abstract float TrackHalfGauge { get; }
    protected abstract float TrackHalfLength { get; }
    protected abstract float TrackHalfWidth { get; }
    /// <summary>How far past the leading end of the tracks the climb check looks (m).</summary>
    protected virtual float ClimbLookAhead => 1.5f;

    // ---- tuning (cvars)
    public float DriveSpeed = 4f;          // m/s, top track speed
    public float DriveAccel = 5f;          // m/s²
    public float TurnRateDeg = 60f;        // deg/s on the spot
    public float ClimbLimitDeg = 32f;      // steepest slope the tracks will climb
    public float TrackPack = 1f;           // how hard the tracks pack the ground they roll over
    public bool TrackMarks = true;
    public float TrackMarkDepth = 0.6f;    // × the soil's deepest tyre rut
    public float TrackMarkStep = 0.15f;    // m of travel between presses
    public float EngineIdlePitch = 0.9f, EngineLoadPitch = 1.25f;
    public bool DebugDrawOn;

    // ---- state
    public float Yaw { get; private set; }
    public float SpeedMs { get; protected set; }
    public float TurnVel => _turnVel;
    public float PitchDeg { get; private set; }
    public float RollDeg { get; private set; }
    public bool ClimbBlocked { get; private set; }
    /// <summary>0..1 how hard the engine is working, for the sound and the HUD.</summary>
    public float EngineLoad { get; protected set; }
    /// <summary>Extra engine load from the work (pushing dirt, digging), 0..1.</summary>
    protected float WorkLoad;
    public int TrackPresses { get; private set; }

    /// <summary>Which way the camera should look from (world yaw).</summary>
    public virtual float CameraHeading => Yaw;
    /// <summary>What the camera should look at besides the body.</summary>
    public virtual Vector3 CameraFocus => GlobalPosition + Forward * 4f;

    public Vector3 Forward => new(-Mathf.Sin(Yaw), 0f, -Mathf.Cos(Yaw));
    public Vector3 Right => new(Mathf.Cos(Yaw), 0f, -Mathf.Sin(Yaw));

    protected Vector3 _pos;                // ground-level origin (Y from the fit)
    protected float _y;
    private Quaternion _rot = Quaternion.Identity;
    private float _turnVel;
    private float _packTimer;
    private readonly Vector3[] _lastPress = new Vector3[2];
    private float _lastPressYaw;
    private bool _pressedOnce;

    // test / console input
    protected bool TestInput;
    protected float TestDrive, TestTurn;

    protected EngineSound Engine;
    public EngineSound EngineAudio => Engine;

    public override void _Ready()
    {
        SyncToPhysics = true;
        CollisionLayer = PhysicsLayers.Vehicles;
        CollisionMask = 0;
        BuildModel();
        Engine = new EngineSound { Name = "Engine", Position = new Vector3(0, 2f, 0.5f) };
        AddChild(Engine);
        ConfigureEngine(Engine);
        RegisterMachineDebug();
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    protected abstract void BuildModel();
    protected abstract void RegisterDebug();
    protected abstract void ConfigureEngine(EngineSound e);
    /// <summary>One physics tick of the machine's own work. Call <see cref="Drive"/> from here.</summary>
    protected abstract void Simulate(float dt);
    /// <summary>After a teleport, snap the machine's moving parts.</summary>
    protected virtual void OnTeleported() { }

    /// <summary>Put the machine down at a ground position facing <paramref name="yaw"/> (world yaw, -Z forward at 0).</summary>
    public void Teleport(Vector3 pos, float yaw)
    {
        _pos = new Vector3(pos.X, 0f, pos.Z);
        Yaw = yaw;
        SpeedMs = 0; _turnVel = 0;
        _pressedOnce = false;
        if (Terrain == null) return;
        var (y, basis) = FitGround(_pos, Yaw);
        _y = y;
        _rot = basis.GetRotationQuaternion();
        GlobalTransform = new Transform3D(new Basis(_rot), new Vector3(_pos.X, _y, _pos.Z));
        ResetPhysicsInterpolation();
        OnTeleported();
    }

    public override void _PhysicsProcess(double delta)
    {
        if (Terrain == null) return;
        float dt = (float)delta;
        Simulate(dt);
        PackUnderTracks(dt);
        PressTracks();
        float move = Mathf.Clamp(Mathf.Abs(SpeedMs) / Mathf.Max(DriveSpeed, 0.1f) + Mathf.Abs(_turnVel) / Mathf.Max(Mathf.DegToRad(TurnRateDeg), 0.01f) * 0.6f, 0f, 1f);
        float want = Mathf.Clamp(Mathf.Max(move * 0.75f, WorkLoad), 0f, 1f);
        EngineLoad = Mathf.MoveToward(EngineLoad, want, (want > EngineLoad ? 2.5f : 1.2f) * dt);
        if (Engine != null)
        {
            Engine.Running = Active;
            Engine.Pitch = Mathf.Lerp(EngineIdlePitch, EngineLoadPitch, EngineLoad);
            Engine.Throttle = EngineLoad;
        }
        if (DebugDrawOn) DrawTrackDebug();
    }

    /// <summary>Stick inputs from the console, if a test set them.</summary>
    protected (float drive, float turn) DriveInput()
    {
        if (TestInput) return (TestDrive, TestTurn);
        if (!Active) return (0f, 0f);
        return (GameInput.Axis(GameInput.ExBack, GameInput.ExForward), GameInput.Axis(GameInput.ExTurnLeft, GameInput.ExTurnRight));
    }

    /// <summary>Run the tracks: accelerate toward <paramref name="drive"/> × top speed × <paramref name="speedScale"/>, turn, climb check, follow the ground.</summary>
    protected void Drive(float drive, float turn, float dt, float speedScale = 1f)
    {
        SpeedMs = Mathf.MoveToward(SpeedMs, drive * DriveSpeed * speedScale, DriveAccel * dt);
        _turnVel = Mathf.MoveToward(_turnVel, -turn * Mathf.DegToRad(TurnRateDeg), Mathf.DegToRad(TurnRateDeg) * 4f * dt);
        float newYaw = Yaw + _turnVel * dt;

        var d = Terrain.Data;
        Vector3 fwd = new(-Mathf.Sin(newYaw), 0f, -Mathf.Cos(newYaw));
        Vector3 cand = _pos + fwd * SpeedMs * dt;
        const float margin = 5f;
        cand.X = Mathf.Clamp(cand.X, d.Origin.X + margin, d.Origin.X + d.SizeX - margin);
        cand.Z = Mathf.Clamp(cand.Z, d.Origin.Z + margin, d.Origin.Z + d.SizeZ - margin);

        // Climb limit: the slope of the ground just ahead of the leading end of the tracks, over
        // ClimbLookAhead (1.5 m) so small lips and ruts don't count. Downhill is always allowed.
        ClimbBlocked = false;
        if (Mathf.Abs(SpeedMs) > 0.01f)
        {
            float dir = Mathf.Sign(SpeedMs);
            float slope = 0f;
            for (int s = -1; s <= 1; s += 2)
            {
                Vector3 nose = cand + fwd * dir * TrackHalfLength + new Vector3(-fwd.Z, 0f, fwd.X) * s * TrackHalfGauge;
                slope = Mathf.Max(slope, (Terrain.HeightAt(nose + fwd * dir * ClimbLookAhead) - Terrain.HeightAt(nose)) / ClimbLookAhead);
            }
            if (slope > Mathf.Tan(Mathf.DegToRad(ClimbLimitDeg)))
            {
                ClimbBlocked = true;
                SpeedMs = 0f;
                cand = _pos;
            }
        }
        _pos = cand;
        Yaw = Mathf.Wrap(newYaw, -Mathf.Pi, Mathf.Pi);

        var (y, basis) = FitGround(_pos, Yaw);
        float k = 1f - Mathf.Exp(-12f * dt);
        _y = y > _y + 0.4f ? y : Mathf.Lerp(_y, y, k);
        _rot = _rot.Slerp(basis.GetRotationQuaternion(), k).Normalized();
        var b = new Basis(_rot);
        PitchDeg = Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(-b.Z.Y, -1f, 1f)));
        RollDeg = Mathf.RadToDeg(Mathf.Asin(Mathf.Clamp(b.X.Y, -1f, 1f)));
        GlobalTransform = new Transform3D(b, new Vector3(_pos.X, _y, _pos.Z));
    }

    /// <summary>Rest the tracks on the ground: a plane fitted to six track samples, lifted so none of them sticks through.</summary>
    private (float y, Basis basis) FitGround(Vector3 pos, float yaw)
    {
        Vector3 f = new(-Mathf.Sin(yaw), 0f, -Mathf.Cos(yaw));
        Vector3 r = new(Mathf.Cos(yaw), 0f, -Mathf.Sin(yaw));
        float sum = 0, front = 0, back = 0, left = 0, right = 0;
        Span<float> hs = stackalloc float[6];
        Span<float> ts = stackalloc float[] { -TrackHalfLength, 0f, TrackHalfLength };
        int n = 0;
        for (int s = -1; s <= 1; s += 2)
        for (int ti = 0; ti < 3; ti++)
        {
            float h = Terrain.HeightAt(pos + r * s * TrackHalfGauge + f * ts[ti]);
            hs[n++] = h;
            sum += h;
            if (ti == 2) front += h * 0.5f;
            if (ti == 0) back += h * 0.5f;
            if (s < 0) left += h / 3f; else right += h / 3f;
        }
        float mean = sum / 6f;
        float pitch = (front - back) / (2f * TrackHalfLength);
        float roll = (right - left) / (2f * TrackHalfGauge);
        float lift = 0f;
        n = 0;
        for (int s = -1; s <= 1; s += 2)
        for (int ti = 0; ti < 3; ti++)
            lift = Mathf.Max(lift, hs[n++] - (mean + pitch * ts[ti] + roll * s * TrackHalfGauge));

        Vector3 fwd3 = (f + Vector3.Up * pitch).Normalized();
        Vector3 right3 = (r + Vector3.Up * roll).Normalized();
        Vector3 backV = -fwd3;
        Vector3 up = backV.Cross(right3).Normalized();
        right3 = up.Cross(backV).Normalized();
        return (mean + lift, new Basis(right3, up, backV));
    }

    /// <summary>
    /// How the tracks sit on the ground: the highest point (m) of the ground above the bottom of
    /// the tracks at six points along them. ~0 = resting on it, &gt; 0 = sunk in, &lt; 0 = floating.
    /// </summary>
    public float TrackContact()
    {
        var xf = GlobalTransform;
        float worst = float.NegativeInfinity;
        for (int s = -1; s <= 1; s += 2)
        for (int t = -1; t <= 1; t++)
        {
            Vector3 p = xf * new Vector3(s * TrackHalfGauge, 0f, t * TrackHalfLength);
            worst = Mathf.Max(worst, Terrain.HeightAt(p) - p.Y);
        }
        return worst;
    }

    private void PackUnderTracks(float dt)
    {
        if (TrackPack <= 0f) return;
        _packTimer += dt;
        const float every = 0.15f;
        if (_packTimer < every) return;
        _packTimer = 0f;
        if (Mathf.Abs(SpeedMs) < 0.2f && Mathf.Abs(_turnVel) < 0.1f) return;
        for (int s = -1; s <= 1; s += 2)
        for (int t = -1; t <= 1; t += 2)
            Terrain.Pack(_pos + Right * s * TrackHalfGauge + Forward * t * TrackHalfLength * 0.6f, 0.9f, TrackPack, every, settle: false);
    }

    /// <summary>Press the track footprints into the soil each time a track has moved a little.</summary>
    private void PressTracks()
    {
        if (!TrackMarks || TrackMarkDepth <= 0f) return;
        bool turned = Mathf.Abs(Mathf.AngleDifference(_lastPressYaw, Yaw)) > Mathf.DegToRad(2f);
        for (int s = 0; s < 2; s++)
        {
            Vector3 c = _pos + Right * (s * 2 - 1) * TrackHalfGauge;
            if (_pressedOnce && !turned && c.DistanceSquaredTo(_lastPress[s]) < TrackMarkStep * TrackMarkStep) continue;
            Terrain.ApplyTrack(c, Forward, TrackHalfLength, TrackHalfWidth, TrackMarkDepth);
            _lastPress[s] = c;
            TrackPresses++;
        }
        _lastPressYaw = Yaw;
        _pressedOnce = true;
    }

    private void DrawTrackDebug()
    {
        for (int s = -1; s <= 1; s += 2)
            DebugDraw.Line(_pos + Right * s * TrackHalfGauge + Forward * TrackHalfLength + Vector3.Up * _y,
                           _pos + Right * s * TrackHalfGauge - Forward * TrackHalfLength + Vector3.Up * _y, ClimbBlocked ? Colors.Red : Colors.Cyan);
    }

    protected void Rumble(float weak, float strong, float dur)
    {
        if (Active) GameInput.Rumble(weak, strong, dur);
    }

    protected void Warn(string msg) => Store?.Warn(msg);

    // ================================================================== model helpers

    protected static StandardMaterial3D Mat(Color c, float rough = 0.6f, float metal = 0f) =>
        new() { AlbedoColor = c, Roughness = rough, Metallic = metal };

    protected static MeshInstance3D Box(Node3D parent, Vector3 size, Vector3 pos, Material m)
    {
        var mi = new MeshInstance3D { Mesh = new BoxMesh { Size = size }, MaterialOverride = m, Position = pos };
        parent.AddChild(mi);
        return mi;
    }

    protected static MeshInstance3D CylX(Node3D parent, float radius, float length, Vector3 pos, Material m)
    {
        var mi = new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = radius, BottomRadius = radius, Height = length, RadialSegments = 16 },
            MaterialOverride = m,
            Transform = new Transform3D(new Basis(Vector3.Back, Mathf.Pi / 2f), pos),
        };
        parent.AddChild(mi);
        return mi;
    }

    /// <summary>Two track runs with idlers, sprockets and grousers on the body.</summary>
    protected void BuildTracks(float trackHeight, Material track, Material steel)
    {
        for (int s = -1; s <= 1; s += 2)
        {
            float x = s * TrackHalfGauge, w = TrackHalfWidth * 2f, L = TrackHalfLength;
            Box(this, new Vector3(w, trackHeight, L * 2f), new Vector3(x, trackHeight / 2f, 0), track);
            CylX(this, trackHeight / 2f, w, new Vector3(x, trackHeight / 2f, -L), track);
            CylX(this, trackHeight / 2f, w, new Vector3(x, trackHeight / 2f, L), track);
            CylX(this, trackHeight * 0.29f, w + 0.04f, new Vector3(x, trackHeight / 2f, L), steel);
            CylX(this, trackHeight * 0.24f, w + 0.04f, new Vector3(x, trackHeight / 2f, -L), steel);
            int n = Mathf.FloorToInt((L * 2f - 0.2f) / 0.4f) + 1;
            for (int k = 0; k < n; k++)   // grousers along the top run
                Box(this, new Vector3(w + 0.02f, 0.05f, 0.12f), new Vector3(x, trackHeight + 0.01f, -L + 0.2f + k * 0.4f), track);
        }
    }

    // ================================================================== debug

    private void RegisterMachineDebug()
    {
        string p = Prefix;
        void F(string name, string label, Func<float> get, Action<float> set, float min, float max, float step, string help = null) =>
            Dbg.Float($"{p}.{name}", label, get, set, min, max, step, help, this, persist: true);

        F("drive_speed", "Track speed (m/s)", () => DriveSpeed, v => DriveSpeed = v, 0.5f, 15f, 0.25f);
        F("drive_accel", "Track accel (m/s²)", () => DriveAccel, v => DriveAccel = v, 0.5f, 30f, 0.5f);
        F("turn_rate", "Turn rate (deg/s)", () => TurnRateDeg, v => TurnRateDeg = v, 5f, 180f, 5f);
        F("climb_limit", "Climb limit (deg)", () => ClimbLimitDeg, v => ClimbLimitDeg = v, 5f, 60f, 1f, "Steepest slope the tracks will climb.");
        F("track_pack", "Track packing", () => TrackPack, v => TrackPack = v, 0f, 5f, 0.1f, "How hard the tracks pack the ground they drive over (0 = off).");
        Dbg.Bool($"{p}.track_marks", "Track marks", () => TrackMarks, v => TrackMarks = v, "Press the tracks and grousers into the soil.", this, persist: true);
        F("track_mark_depth", "Track mark depth", () => TrackMarkDepth, v => TrackMarkDepth = v, 0f, 2f, 0.05f,
            "× the soil's deepest tyre rut (terrain.rut_max_*): ~6 cm in loose dirt, ~1 cm on hard pack, deep in mud.");
        F("engine_idle_pitch", "Engine idle pitch", () => EngineIdlePitch, v => EngineIdlePitch = v, 0.3f, 2f, 0.05f);
        F("engine_load_pitch", "Engine full-load pitch", () => EngineLoadPitch, v => EngineLoadPitch = v, 0.3f, 3f, 0.05f);
        Dbg.Bool($"{p}.debug_draw", $"{DisplayName} debug draw", () => DebugDrawOn, v => DebugDrawOn = v, "Tracks (red when the climb limit stops them) and tool gizmos.", this);

        Dbg.Command($"{p}.teleport", "<x> <z> [yaw_deg]", $"Put the {DisplayName.ToLower()} down here.", a =>
            Teleport(new Vector3(Dbg.ParseFloat(a[0]), 0, Dbg.ParseFloat(a[1])), a.Length > 2 ? Mathf.DegToRad(Dbg.ParseFloat(a[2])) : Yaw), this);

        Dbg.Watch($"{p}.drive", () => $"{SpeedMs * 3.6f:0.0} km/h  yaw {Mathf.RadToDeg(Yaw):0}°  pitch {PitchDeg:0.0}° roll {RollDeg:0.0}°  engine {EngineLoad * 100:0}%" + (ClimbBlocked ? "  TOO STEEP" : ""), this);
    }
}
