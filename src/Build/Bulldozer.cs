using System;
using Godot;
using Moto.Audio;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Build;

public enum DozerOp { None, Cut, Spread, GradeLock }

/// <summary>
/// The bulldozer: pushes dirt around with its blade. Arcade-assisted like the excavator:
///
/// - Left stick drives the tracks. Right stick ↑/↓ raises / lowers the blade, L1/R1 tilt it
///   (for banked turns and cambered berms).
/// - Hold R2 to cut: the blade drops to a floor <see cref="CutDepth"/> below the ground where you
///   pressed it and holds that height while you drive, so it shaves bumps off flat and carries
///   the dirt ahead in a heap. Release to carry the heap, back off to leave it.
/// - Hold L2 to spread: the blade rides <see cref="SpreadHeight"/> above the tracks so the heap
///   is laid down as an even layer.
/// - ✕ locks the blade at its current world height (grade lock, for flat pads and jump
///   landings); the right stick then nudges the grade. ○ puts the blade back on the ground.
///
/// The blade cuts and deposits through <see cref="DeformableTerrain.Blade"/>, so soil is never
/// created or lost. The heap in front slows the machine down as it grows.
/// </summary>
public partial class Bulldozer : TrackedMachine
{
    public override string Prefix => "dozer";
    public override string DisplayName => "Bulldozer";

    // ---- tuning (cvars)
    public float BladeSpeed = 0.9f;        // m/s blade raise / lower at full stick
    public float BladeResponse = 1.6f;     // m/s fastest the hydraulics move the blade to where it's wanted
    public float TiltRateDeg = 12f;        // deg/s
    public float MaxTiltDeg = 12f;
    public float CutDepth = 0.3f;          // m below the ground R2 cuts to
    public float SpreadHeight = 0.3f;      // m above the tracks L2 spreads at
    public float BladeCapacity = 5f;       // m³ heaped in front before it's down to a crawl
    public float PushSlowdown = 0.65f;     // share of top speed lost at a full blade

    // ---- geometry (m). Body origin is on the ground at the centre of the tracks; -Z forward.
    protected override float TrackHalfGauge => 1.0f;
    protected override float TrackHalfLength => 1.5f;
    protected override float TrackHalfWidth => 0.3f;
    private const float TrackHeight = 0.85f;
    /// <summary>The heap in front of the blade isn't a slope to climb: only look under the blade.</summary>
    protected override float ClimbLookAhead => 0.6f;
    public const float BladeHalfWidth = 1.7f;
    public const float BladeZ = 2.55f;            // blade edge ahead of the body origin
    private const float BladeTall = 1.15f;
    private const float MinBlade = -0.6f, MaxBlade = 1.3f;

    // ---- state
    /// <summary>Blade edge height above the track plane the player has set with the right stick.</summary>
    public float BladeHeight;
    /// <summary>Where the blade edge actually is (track-plane relative), after the hydraulics.</summary>
    public float BladeActual { get; private set; }
    public float TiltDeg;
    public bool GradeLock;
    public float GradeY;
    public DozerOp CurrentOp { get; private set; }
    public float Heap { get; private set; }
    public float LastMoved { get; private set; }
    public float TotalMoved { get; private set; }
    /// <summary>Blade edge (centre) in world space.</summary>
    public Vector3 EdgePoint { get; private set; }
    /// <summary>Edge height above the ground right under it (negative = dug in).</summary>
    public float EdgeAboveGround { get; private set; }

    public override Vector3 CameraFocus => EdgePoint + Forward * 1.5f;

    private bool _cutLatched; private float _cutGround;
    private float _wantH;

    // test / console input
    private DozerOp _holdOp; private float _holdTime, _holdAmount = 1f;

    // nodes
    private Node3D _blade;
    private CollisionShape3D _bladeShape;
    private readonly MeshInstance3D[] _arms = new MeshInstance3D[2], _liftBarrel = new MeshInstance3D[2], _liftRod = new MeshInstance3D[2];
    private GpuParticles3D _dust;

    // ================================================================== setup

    protected override void ConfigureEngine(EngineSound e)
    {
        e.SetLayers(EngineSound.Load("engine_dozer"), null);
        e.UnitSize = 18f;
        DriveSpeed = 3.2f;
        DriveAccel = 4f;
        TurnRateDeg = 45f;
        ClimbLimitDeg = 35f;
        EngineIdlePitch = 0.9f; EngineLoadPitch = 1.3f;
    }

    protected override void OnTeleported()
    {
        _cutLatched = false;
        BladeActual = _wantH = BladeHeight;
        PlaceBlade();
    }

    // ================================================================== simulation

    protected override void Simulate(float dt)
    {
        var (drive, turn) = DriveInput();
        float raise = 0, cut = 0, spread = 0;
        if (Active && !TestInput)
        {
            raise = GameInput.Axis(GameInput.DozerBladeDown, GameInput.DozerBladeUp);
            cut = GameInput.Strength(GameInput.ToolDig);
            spread = GameInput.Strength(GameInput.ToolDump);
            float tilt = (GameInput.Held(GameInput.DozerTiltRight) ? 1f : 0f) - (GameInput.Held(GameInput.DozerTiltLeft) ? 1f : 0f);
            TiltDeg = Mathf.Clamp(TiltDeg + tilt * TiltRateDeg * dt, -MaxTiltDeg, MaxTiltDeg);
            if (GameInput.Pressed(GameInput.ToolFlatten)) SetGradeLock(!GradeLock);
            if (GameInput.Pressed(GameInput.ToolPack)) ResetBlade();
        }
        if (_holdTime > 0f)
        {
            _holdTime -= dt;
            cut = _holdOp == DozerOp.Cut ? _holdAmount : 0f;
            spread = _holdOp == DozerOp.Spread ? _holdAmount : 0f;
        }

        // The heap in front slows the tracks down.
        float full = Mathf.Clamp(Heap / Mathf.Max(BladeCapacity, 0.1f), 0f, 1f);
        Drive(drive, turn, dt, 1f - PushSlowdown * full);

        // ---- where the blade edge should be
        var xf = GlobalTransform;
        Vector3 edgeFlat = xf * new Vector3(0f, 0f, -BladeZ);
        CurrentOp = DozerOp.None;
        if (cut > 0.1f)
        {
            if (!_cutLatched) { _cutLatched = true; _cutGround = Terrain.HeightAt(edgeFlat); }
            CurrentOp = DozerOp.Cut;
            _wantH = ToLocalHeight(xf, _cutGround - CutDepth * Mathf.Clamp(cut, 0f, 1f));
            if (Active) BladeHeight = Mathf.Clamp(BladeHeight + raise * BladeSpeed * dt, MinBlade, MaxBlade);
        }
        else
        {
            _cutLatched = false;
            if (GradeLock)
            {
                CurrentOp = DozerOp.GradeLock;
                GradeY += raise * BladeSpeed * 0.5f * dt;
                _wantH = ToLocalHeight(xf, GradeY);
            }
            else
            {
                BladeHeight = Mathf.Clamp(BladeHeight + raise * BladeSpeed * dt, MinBlade, MaxBlade);
                _wantH = BladeHeight;
                if (spread > 0.1f)
                {
                    CurrentOp = DozerOp.Spread;
                    _wantH = Mathf.Max(BladeHeight, SpreadHeight * Mathf.Clamp(spread, 0f, 1f));
                }
            }
        }
        _wantH = Mathf.Clamp(_wantH, MinBlade, MaxBlade);
        BladeActual = Mathf.MoveToward(BladeActual, _wantH, BladeResponse * dt);
        PlaceBlade();

        // ---- cut and push
        float tan = Mathf.Tan(Mathf.DegToRad(TiltDeg));
        Vector3 left = xf * new Vector3(-BladeHalfWidth, BladeActual + tan * BladeHalfWidth, -BladeZ);
        Vector3 right = xf * new Vector3(BladeHalfWidth, BladeActual - tan * BladeHalfWidth, -BladeZ);
        EdgePoint = (left + right) * 0.5f;
        EdgeAboveGround = EdgePoint.Y - Terrain.HeightAt(EdgePoint);
        // Which way the dirt goes comes from the tracks, not from how the edge moved this tick:
        // the edge jitters back and forth a little as the body pitches over the ground.
        float travel = Mathf.Abs(SpeedMs) < 0.05f ? 0f : SpeedMs * dt;
        var (moved, heap) = Terrain.Blade(left, right, Forward, travel);
        LastMoved = moved;
        TotalMoved += moved;
        Heap = Mathf.Lerp(Heap, heap, 1f - Mathf.Exp(-8f * dt));
        WorkLoad = Mathf.Clamp(full * 0.85f + (moved > 1e-4f ? 0.25f : 0f), 0f, 1f);

        if (_dust != null)
        {
            _dust.GlobalPosition = EdgePoint + Forward * 0.6f + Vector3.Up * 0.3f;
            _dust.Emitting = moved > 1e-3f && Mathf.Abs(SpeedMs) > 0.2f;
        }
        if (moved > 1e-3f) Rumble(0.15f + 0.3f * full, 0.25f * full, 0.06f);
        if (DebugDrawOn) DrawDebug(left, right);
    }

    /// <summary>Track-plane relative blade height that puts the edge centre at world height <paramref name="worldY"/>.</summary>
    private static float ToLocalHeight(Transform3D xf, float worldY) =>
        (worldY - xf.Origin.Y + xf.Basis.Z.Y * BladeZ) / Mathf.Max(0.3f, xf.Basis.Y.Y);

    public void SetGradeLock(bool on)
    {
        GradeLock = on;
        if (on) GradeY = (GlobalTransform * new Vector3(0f, BladeActual, -BladeZ)).Y;
    }

    public void ResetBlade()
    {
        GradeLock = false;
        BladeHeight = 0f;
        TiltDeg = 0f;
    }

    private void DrawDebug(Vector3 left, Vector3 right)
    {
        DebugDraw.Line(left, right, CurrentOp == DozerOp.Cut ? Colors.OrangeRed : Colors.Yellow);
        Vector3 f = Forward;
        DebugDraw.Line(left + f * 0.3f, left + f * 1.5f, Colors.SkyBlue);
        DebugDraw.Line(right + f * 0.3f, right + f * 1.5f, Colors.SkyBlue);
        if (GradeLock) DebugDraw.Cross(new Vector3(EdgePoint.X, GradeY, EdgePoint.Z), 0.5f, Colors.Lime);
    }

    // ================================================================== model

    /// <summary>Place the blade, its push arms and lift rams for the current height and tilt.</summary>
    private void PlaceBlade()
    {
        if (_blade == null) return;
        _blade.Transform = new Transform3D(new Basis(Vector3.Forward, Mathf.DegToRad(TiltDeg)), new Vector3(0f, BladeActual, -BladeZ));
        _bladeShape.Transform = _blade.Transform * new Transform3D(Basis.Identity, new Vector3(0f, BladeTall * 0.5f, 0.2f));
        for (int i = 0; i < 2; i++)
        {
            float s = i * 2 - 1;
            // Push arm: from the track frame pivot to the back of the blade, low down.
            Vector3 a = new(s * (TrackHalfGauge + TrackHalfWidth + 0.12f), 0.55f, -0.2f);
            Vector3 b = _blade.Transform * new Vector3(s * 1.25f, 0.3f, 0.35f);
            PlaceBeam(_arms[i], a, b);
            // Lift ram: from the front of the hull to the top of the blade.
            Vector3 c = new(s * 0.55f, 1.85f, -1.55f);
            Vector3 d = _blade.Transform * new Vector3(s * 0.55f, 0.95f, 0.3f);
            Vector3 dir = d - c;
            float len = Mathf.Max(dir.Length(), 0.05f);
            PlaceBeam(_liftBarrel[i], c, c + dir / len * Mathf.Min(len, 1.0f) * 0.65f);
            PlaceBeam(_liftRod[i], c, d);
        }
    }

    private static void PlaceBeam(MeshInstance3D mi, Vector3 a, Vector3 b)
    {
        Vector3 d = b - a;
        float len = Mathf.Max(d.Length(), 0.01f);
        Vector3 y = d / len;
        Vector3 x = Mathf.Abs(y.Dot(Vector3.Right)) > 0.95f ? Vector3.Up : Vector3.Right;
        Vector3 z = x.Cross(y).Normalized();
        x = y.Cross(z).Normalized();
        mi.Transform = new Transform3D(new Basis(x, y * len, z), (a + b) * 0.5f);
    }

    protected override void BuildModel()
    {
        var yellow = Mat(new Color(0.95f, 0.68f, 0.1f), 0.5f);
        var darkYellow = Mat(new Color(0.75f, 0.52f, 0.08f), 0.6f);
        var track = Mat(new Color(0.12f, 0.12f, 0.13f), 0.85f);
        var steel = Mat(new Color(0.45f, 0.46f, 0.48f), 0.35f, 0.7f);
        var chrome = Mat(new Color(0.8f, 0.82f, 0.85f), 0.2f, 0.9f);
        var glass = Mat(new Color(0.12f, 0.17f, 0.22f), 0.08f, 0.3f);
        var black = Mat(new Color(0.05f, 0.05f, 0.05f), 0.7f);

        BuildTracks(TrackHeight, track, steel);
        // Track frames and hull
        Box(this, new Vector3(1.4f, 0.55f, 2.9f), new Vector3(0, 0.6f, 0), track);
        Box(this, new Vector3(2.0f, 0.55f, 3.1f), new Vector3(0, 1.1f, 0.05f), yellow);            // deck over the tracks
        Box(this, new Vector3(1.25f, 0.75f, 1.75f), new Vector3(0, 1.72f, -0.7f), yellow);          // engine hood
        Box(this, new Vector3(1.15f, 0.6f, 0.06f), new Vector3(0, 1.62f, -1.6f), black);           // grille
        Box(this, new Vector3(1.3f, 0.06f, 1.8f), new Vector3(0, 2.11f, -0.7f), darkYellow);       // hood top
        var stack = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.07f, BottomRadius = 0.08f, Height = 0.8f }, MaterialOverride = chrome, Position = new Vector3(0.4f, 2.45f, -1.1f) };
        AddChild(stack);
        // Cab with ROPS
        Box(this, new Vector3(1.5f, 1.15f, 1.25f), new Vector3(0, 1.95f, 0.75f), glass);
        for (int sx = -1; sx <= 1; sx += 2)
        for (int sz = -1; sz <= 1; sz += 2)
            Box(this, new Vector3(0.1f, 1.6f, 0.1f), new Vector3(sx * 0.78f, 2.15f, 0.75f + sz * 0.65f), darkYellow);
        Box(this, new Vector3(1.75f, 0.1f, 1.55f), new Vector3(0, 2.98f, 0.75f), yellow);           // roof
        Box(this, new Vector3(1.6f, 0.5f, 0.5f), new Vector3(0, 1.55f, 1.65f), darkYellow);          // rear / fuel tank
        // Ripper at the back
        Box(this, new Vector3(1.4f, 0.18f, 0.5f), new Vector3(0, 1.0f, 1.95f), darkYellow);
        Box(this, new Vector3(0.16f, 0.9f, 0.18f), new Vector3(0, 0.6f, 2.15f), steel);

        // Blade: built with the cutting edge on its origin, the moldboard curving up and forward.
        _blade = new Node3D { Name = "Blade" };
        AddChild(_blade);
        float w = BladeHalfWidth * 2f;
        Box(_blade, new Vector3(w, 0.1f, 0.2f), new Vector3(0, 0.05f, 0.02f), steel);                // cutting edge
        var low = Box(_blade, new Vector3(w, 0.45f, 0.08f), new Vector3(0, 0.3f, 0.12f), yellow);
        low.Rotation = new Vector3(-0.25f, 0, 0);
        Box(_blade, new Vector3(w, 0.4f, 0.08f), new Vector3(0, 0.7f, 0.18f), yellow);
        var top = Box(_blade, new Vector3(w, 0.35f, 0.08f), new Vector3(0, 1.02f, 0.1f), yellow);
        top.Rotation = new Vector3(0.35f, 0, 0);
        for (int s = -1; s <= 1; s += 2)
            Box(_blade, new Vector3(0.08f, BladeTall, 0.55f), new Vector3(s * (BladeHalfWidth - 0.04f), BladeTall * 0.5f, 0.12f), darkYellow); // end bits
        Box(_blade, new Vector3(w - 0.3f, 0.5f, 0.12f), new Vector3(0, 0.55f, 0.3f), darkYellow);  // back bracing

        var armMesh = new BoxMesh { Size = new Vector3(0.18f, 1f, 0.22f) };
        var barrelMesh = new CylinderMesh { TopRadius = 0.09f, BottomRadius = 0.09f, Height = 1f, RadialSegments = 12 };
        var rodMesh = new CylinderMesh { TopRadius = 0.045f, BottomRadius = 0.045f, Height = 1f, RadialSegments = 10 };
        for (int i = 0; i < 2; i++)
        {
            _arms[i] = new MeshInstance3D { Mesh = armMesh, MaterialOverride = yellow };
            _liftBarrel[i] = new MeshInstance3D { Mesh = barrelMesh, MaterialOverride = track };
            _liftRod[i] = new MeshInstance3D { Mesh = rodMesh, MaterialOverride = chrome };
            AddChild(_arms[i]); AddChild(_liftRod[i]); AddChild(_liftBarrel[i]);
        }

        // Collision: tracks + hull + cab, and the blade (moves with it).
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2f * (TrackHalfGauge + TrackHalfWidth), 1.35f, 2f * TrackHalfLength + TrackHeight) }, Position = new Vector3(0, 0.68f, 0) });
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(1.6f, 1.6f, 3.0f) }, Position = new Vector3(0, 2.0f, 0.05f) });
        _bladeShape = new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(w, BladeTall, 0.5f) } };
        AddChild(_bladeShape);

        var dustMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.55f, 0.45f, 0.33f, 0.3f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            VertexColorUseAsAlbedo = true,
        };
        _dust = new GpuParticles3D
        {
            Amount = 48,
            Lifetime = 1.4,
            Emitting = false,
            LocalCoords = false,
            TopLevel = true,
            DrawPass1 = new QuadMesh { Size = new Vector2(1f, 1f), Material = dustMat },
            ProcessMaterial = new ParticleProcessMaterial
            {
                EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
                EmissionBoxExtents = new Vector3(1.6f, 0.3f, 0.4f),
                Direction = new Vector3(0, 1, 0),
                Spread = 60f,
                InitialVelocityMin = 0.3f,
                InitialVelocityMax = 1.1f,
                Gravity = new Vector3(0, 0.12f, 0),
                ScaleMin = 0.6f,
                ScaleMax = 1.8f,
                Color = new Color(1, 1, 1, 0.55f),
            },
        };
        _dust.PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        AddChild(_dust);
    }

    // ================================================================== debug

    protected override void RegisterDebug()
    {
        void F(string name, string label, Func<float> get, Action<float> set, float min, float max, float step, string help = null) =>
            Dbg.Float($"dozer.{name}", label, get, set, min, max, step, help, this, persist: true);

        F("blade_speed", "Blade raise speed (m/s)", () => BladeSpeed, v => BladeSpeed = v, 0.1f, 5f, 0.05f, "Right stick ↑/↓.");
        F("blade_response", "Blade hydraulics (m/s)", () => BladeResponse, v => BladeResponse = v, 0.1f, 10f, 0.1f, "Fastest the blade moves to where it's wanted.");
        F("tilt_rate", "Blade tilt rate (deg/s)", () => TiltRateDeg, v => TiltRateDeg = v, 1f, 90f, 1f);
        F("max_tilt", "Blade max tilt (deg)", () => MaxTiltDeg, v => MaxTiltDeg = v, 0f, 30f, 1f);
        F("cut_depth", "Cut depth (m)", () => CutDepth, v => CutDepth = v, 0.02f, 1.5f, 0.02f, "R2 cuts this far below the ground where you pressed it.");
        F("spread_height", "Spread height (m)", () => SpreadHeight, v => SpreadHeight = v, 0.02f, 1.2f, 0.02f, "L2 lays the heap down as a layer this thick.");
        F("blade_capacity", "Blade capacity (m³)", () => BladeCapacity, v => BladeCapacity = v, 0.5f, 30f, 0.5f, "Heap size at which pushing is slowest.");
        F("push_slowdown", "Push slowdown", () => PushSlowdown, v => PushSlowdown = v, 0f, 0.95f, 0.05f, "Share of top speed lost with a full blade.");
        Dbg.Float("dozer.blade_height", "Blade height (m)", () => BladeHeight, v => BladeHeight = Mathf.Clamp(v, MinBlade, MaxBlade), MinBlade, MaxBlade, 0.05f, "Above the track plane. Right stick in the dozer.", this);
        Dbg.Float("dozer.tilt", "Blade tilt (deg)", () => TiltDeg, v => TiltDeg = Mathf.Clamp(v, -MaxTiltDeg, MaxTiltDeg), -30f, 30f, 1f, "+ = right end down. L1/R1 in the dozer.", this);
        Dbg.Bool("dozer.grade_lock", "Grade lock", () => GradeLock, SetGradeLock, "Hold the blade edge at its current world height (✕ in the dozer).", this);
        Dbg.Command("dozer.grade", "<world_y>", "Lock the blade edge at this world height.", a => { GradeLock = true; GradeY = Dbg.ParseFloat(a[0]); }, this);
        Dbg.Action("dozer.blade_reset", "Blade back on the ground", ResetBlade, "Height 0, no tilt, grade lock off (○ in the dozer).", this);
        Dbg.Command("dozer.input", "<drive> <turn>", "Hold fixed stick inputs (-1..1) for tests. dozer.player_control to undo.", a =>
        {
            TestInput = true;
            TestDrive = Dbg.ParseFloat(a[0]); TestTurn = a.Length > 1 ? Dbg.ParseFloat(a[1]) : 0f;
        }, this);
        Dbg.Action("dozer.player_control", "Give the dozer back to the pad", () => { TestInput = false; _holdTime = 0f; }, null, this);
        Dbg.Command("dozer.hold", "<cut|spread> <seconds> [amount 0..1]", "Hold R2 (cut) or L2 (spread) for a while (works in any mode).", a =>
        {
            if (a.Length < 2 || !Enum.TryParse(a[0], true, out DozerOp op) || op is not (DozerOp.Cut or DozerOp.Spread)) { Dbg.Error("usage: dozer.hold <cut|spread> <seconds> [amount]"); return; }
            _holdOp = op; _holdTime = Dbg.ParseFloat(a[1]); _holdAmount = a.Length > 2 ? Mathf.Clamp(Dbg.ParseFloat(a[2]), 0f, 1f) : 1f;
        }, this);
        Dbg.Watch("dozer.blade", () => $"{CurrentOp}  edge {EdgeAboveGround * 100f:+0;-0} cm vs ground  set {BladeHeight:0.00} m  tilt {TiltDeg:0}°  heap {Heap:0.0} m³  moved {TotalMoved:0.0} m³" + (GradeLock ? $"  LOCK {GradeY:0.00}" : ""), this);
    }
}
