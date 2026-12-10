using System;
using Godot;
using Moto.Audio;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Build;

public enum ExcavatorOp { None, Dig, Dump, Level, Tamp, Smooth, Water }
public enum ScoopPhase { Idle, Plunge, Drag, Lift }

/// <summary>
/// The track-building excavator. Arcade-assisted so it's fun rather than a simulator:
///
/// - Left stick drives the tracks (tank turning). The body follows the ground and won't climb
///   slopes steeper than <see cref="ClimbLimitDeg"/>.
/// - Right stick swings the cab and moves the bucket out/in. You aim the bucket, not the joints:
///   the boom and stick angles are solved (two-link IK) and the bucket rides at a carry height
///   above whatever is under it, so it lifts itself over piles. R1/L1 raise/lower that height.
/// - R2 digs: each scoop plunges, drags toward the cab while cutting down to a floor, and lifts.
///   Keep holding to keep digging deeper. L2 dumps. ✕ levels to the height where you started,
///   ○ tamps (packs) the dirt, □ smooths, Create waters.
///
/// Dirt goes into the bucket first. With <see cref="UseStockpile"/> on (the default assist), a
/// full bucket overflows into the shared stockpile and dumping keeps pouring from it once the
/// bucket is empty, so you can dig here and dump over there without shuttling. Every terrain
/// change goes through <see cref="DeformableTerrain"/> and the m³ it moves, so soil is never
/// created or lost.
///
/// Driving, the ground fit, track marks and the engine live in <see cref="TrackedMachine"/>.
/// </summary>
public partial class Excavator : TrackedMachine
{
    public override string Prefix => "excavator";
    public override string DisplayName => "Excavator";

    // ---- tuning (cvars)
    public float SwingRateDeg = 90f;       // deg/s cab swing at full stick
    public float SwingResponse = 5f;       // 1/s, how quickly the swing follows the stick (weight)
    public float ReachSpeed = 3.5f;        // m/s bucket out/in at full stick
    public float RaiseSpeed = 2f;          // m/s carry height change (R1/L1)
    public float ArmSpeed = 6f;            // m/s fastest bucket travel
    public float ArmResponse = 9f;         // 1/s, hydraulic follow
    public float MinReach = 3.4f, MaxReach = 7.6f;  // m from the cab's swing axis
    public float BucketCapacity = 1.5f;    // m³
    public float DigRate = 3f;             // m³/s while the bucket drags through soil
    public float DumpRate = 3.5f;          // m³/s pour at full trigger
    public float Spread = 1.25f;           // m radius the bucket cuts / pours over (D-pad)
    public float ScoopDepth = 0.45f;       // m each scoop cuts below the ground
    public float Clearance = 0.5f;         // m the bucket carries above the ground under it
    public bool UseStockpile = true;       // assist: bucket overflows into / pours from the stockpile
    public float LevelRate = 1.2f;         // m/s
    public float TampStrength = 0.4f;      // compaction per tamp hit
    public float TampPeriod = 0.45f;       // s per tamp
    public float SmoothRate = 5f;
    public float WaterRate = 0.8f;

    // ---- geometry (m). Body origin is on the ground at the centre of the tracks; -Z forward.
    protected override float TrackHalfGauge => 1.2f;
    protected override float TrackHalfLength => 1.7f;
    protected override float TrackHalfWidth => 0.31f;
    private const float TrackHeight = 0.75f;
    private const float TurntableY = 1.0f;                     // cab origin above the body origin
    private const float ArmX = 0.3f;                           // arm plane offset (cab sits left of the boom)
    private const float PivotY = 1.1f, PivotZ = -1.0f;         // boom foot, cab-local
    private const float BoomLength = 4.3f, StickLength = 2.7f;
    private const float Hang = 0.9f;                           // bucket pin to bucket bottom
    private const float CarryCurl = 1.3f, IdleCurl = 0.9f, DumpCurl = -1.1f, DigCurl = -0.2f;
    private const float DragTime = 0.55f, DragPull = 0.9f;

    // ---- state
    public float CabYaw { get; private set; }
    /// <summary>Cab heading in world yaw (where the arm points), ignoring body tilt.</summary>
    public float CabHeading => Yaw + CabYaw;
    public override float CameraHeading => CabHeading;
    public override Vector3 CameraFocus => WorkPoint;
    public float Reach = 5f;
    public float HeightOffset;
    public float Load { get; set; }
    public ExcavatorOp CurrentOp { get; private set; }
    public ScoopPhase Phase { get; private set; }
    /// <summary>Bottom of the bucket in world space (where it cuts and pours).</summary>
    public Vector3 WorkPoint { get; private set; }
    public float BucketCurl { get; private set; }
    public float BoomAngle { get; private set; }
    public float StickAngle { get; private set; }
    /// <summary>Distance (m) between where the arm was told to put the bucket and where it can.</summary>
    public float ArmError { get; private set; }
    public float LastScoop { get; private set; }
    public float LevelHeight => _levelY;
    public bool Pouring { get; private set; }
    public float TotalDug { get; private set; }
    public float TotalDumped { get; private set; }

    private float _swingVel;
    private Vector2 _pin = new(4f, 0f);    // bucket pin relative to the boom foot, in the arm plane (forward, up)
    private Vector2 _pinTarget;
    private float _phaseT, _scoopFloor;
    private bool _levelLatched; private float _levelY;
    private float _tampT; private bool _tampHit;
    private float _wantY;

    // test / console input (drive / turn are in the base)
    private float _tSwing, _tReach;
    private ExcavatorOp _holdOp; private float _holdTime, _holdAmount = 1f;

    // nodes
    private Node3D _cab, _boom, _stick, _bucket;
    private MeshInstance3D _loadMesh;
    private CollisionShape3D _cabShape, _cabinShape;
    private readonly Node3D[] _cylBarrel = new Node3D[3], _cylRod = new Node3D[3];
    private GpuParticles3D _pour, _dust;
    private ImmediateMesh _ring;
    private StandardMaterial3D _ringMat;
    private MeshInstance3D _ringInst;

    // ================================================================== setup

    protected override void ConfigureEngine(EngineSound e)
    {
        e.SetLayers(EngineSound.Load("engine_excavator"), null);
        e.UnitSize = 18f;
        EngineIdlePitch = 0.85f; EngineLoadPitch = 1.2f;
    }

    protected override void OnTeleported()
    {
        _swingVel = 0;
        Phase = ScoopPhase.Idle;
        UpdateArm(0f, snap: true);
    }

    // ================================================================== simulation

    protected override void Simulate(float dt)
    {
        // ---- inputs
        float drive = 0, turn = 0, swing = 0, reach = 0, raise = 0;
        float dig = 0, dump = 0;
        bool level = false, tamp = false, smooth = false, water = false;
        (drive, turn) = DriveInput();
        if (Active && !TestInput)
        {
            swing = GameInput.Axis(GameInput.ExSwingLeft, GameInput.ExSwingRight);
            reach = GameInput.Axis(GameInput.ExReachIn, GameInput.ExReachOut);
            raise = (GameInput.Held(GameInput.ExRaise) ? 1f : 0f) - (GameInput.Held(GameInput.ExLower) ? 1f : 0f);
            dig = GameInput.Strength(GameInput.ToolDig);
            dump = GameInput.Strength(GameInput.ToolDump);
            level = GameInput.Held(GameInput.ToolFlatten);
            tamp = GameInput.Held(GameInput.ToolPack);
            smooth = GameInput.Held(GameInput.ToolSmooth);
            water = GameInput.Held(GameInput.ToolWater);
            if (GameInput.Held(GameInput.BrushBigger)) Spread = Mathf.Min(4f, Spread * (1f + 1.2f * dt));
            if (GameInput.Held(GameInput.BrushSmaller)) Spread = Mathf.Max(0.6f, Spread * (1f - 1.2f * dt));
        }
        else if (TestInput)
        {
            swing = _tSwing; reach = _tReach;
        }
        if (_holdTime > 0f)
        {
            _holdTime -= dt;
            dig = _holdOp == ExcavatorOp.Dig ? _holdAmount : 0f;
            dump = _holdOp == ExcavatorOp.Dump ? _holdAmount : 0f;
            level = _holdOp == ExcavatorOp.Level;
            tamp = _holdOp == ExcavatorOp.Tamp;
            smooth = _holdOp == ExcavatorOp.Smooth;
            water = _holdOp == ExcavatorOp.Water;
        }

        Drive(drive, turn, dt);

        // ---- cab swing and bucket aim
        _swingVel = Mathf.Lerp(_swingVel, -swing * Mathf.DegToRad(SwingRateDeg), 1f - Mathf.Exp(-SwingResponse * dt));
        CabYaw = Mathf.Wrap(CabYaw + _swingVel * dt, -Mathf.Pi, Mathf.Pi);
        Reach = Mathf.Clamp(Reach + reach * ReachSpeed * dt, MinReach, MaxReach);
        HeightOffset = Mathf.Clamp(HeightOffset + raise * RaiseSpeed * dt, -Clearance, 5f);

        float reachOffset = RunTools(dig, dump, level, tamp, smooth, water, dt, out float wantCurl);
        BucketCurl = Mathf.MoveToward(BucketCurl, wantCurl, 4.5f * dt);
        _reachOffset = reachOffset;
        UpdateArm(dt, snap: false);

        UpdateEffects();
        if (DebugDrawOn) DrawDebug();

        WorkLoad = CurrentOp switch
        {
            ExcavatorOp.Dig => Phase == ScoopPhase.Drag ? 1f : 0.7f,
            ExcavatorOp.Dump or ExcavatorOp.Level or ExcavatorOp.Tamp => 0.6f,
            ExcavatorOp.Smooth => 0.45f,
            _ => 0f,
        };
        WorkLoad = Mathf.Max(WorkLoad, Mathf.Clamp(Mathf.Abs(_swingVel) / Mathf.DegToRad(SwingRateDeg), 0f, 1f) * 0.6f
                                       + Mathf.Clamp((_pinTarget - _pin).Length() * 0.3f, 0f, 0.4f));
    }

    private float _reachOffset;

    // ================================================================== tools

    /// <summary>Highest ground under the bucket footprint around <paramref name="p"/>.</summary>
    private float GroundUnder(Vector3 p)
    {
        float h = Terrain.HeightAt(p);
        const float r = 0.55f;
        h = Mathf.Max(h, Terrain.HeightAt(p + new Vector3(r, 0, 0)));
        h = Mathf.Max(h, Terrain.HeightAt(p + new Vector3(-r, 0, 0)));
        h = Mathf.Max(h, Terrain.HeightAt(p + new Vector3(0, 0, r)));
        h = Mathf.Max(h, Terrain.HeightAt(p + new Vector3(0, 0, -r)));
        return h;
    }

    private Transform3D CabTransform => GlobalTransform * new Transform3D(new Basis(Vector3.Up, CabYaw), new Vector3(0, TurntableY, 0));

    /// <summary>Where (world XZ) the bucket is being aimed at the given reach.</summary>
    private Vector3 AimPoint(float reach) => CabTransform * new Vector3(ArmX, PivotY + _pin.Y - Hang, -reach);

    private void PourInto(float v)
    {
        if (v <= 0f) return;
        float toBucket = Mathf.Min(v, Mathf.Max(0f, BucketCapacity - Load));
        Load += toBucket;
        if (v - toBucket > 0f) Store?.AddStock(v - toBucket);
    }

    private void TakeOut(float v)
    {
        if (v <= 0f) return;
        float fromBucket = Mathf.Min(v, Load);
        Load -= fromBucket;
        if (v - fromBucket > 0f) Store?.AddStock(-(v - fromBucket));
    }

    private float Room => Mathf.Max(0f, BucketCapacity - Load) + (UseStockpile && Store != null ? Store.StockRoom : 0f);
    private float Available => Load + (UseStockpile && Store != null ? Store.StockAvailable : 0f);

    /// <summary>Runs the held tool; sets the wanted bucket height (_wantY) and curl. Returns how far a scoop pulls the bucket in.</summary>
    private float RunTools(float dig, float dump, bool level, bool tamp, bool smooth, bool water, float dt, out float wantCurl)
    {
        Vector3 aim = AimPoint(Reach);
        float ground = Terrain.HeightAt(aim);
        float carry = GroundUnder(aim) + Clearance + HeightOffset;
        _wantY = carry;
        wantCurl = Load > 0.02f ? CarryCurl : IdleCurl;
        float reachOffset = 0f;
        Pouring = false;
        CurrentOp = ExcavatorOp.None;
        _phaseT += dt;
        if (!level) _levelLatched = false;
        if (!tamp) { _tampT = 0f; _tampHit = false; }

        if (Phase != ScoopPhase.Idle || dig > 0.05f)
        {
            CurrentOp = ExcavatorOp.Dig;
            float pace = 0.55f + 0.45f * Mathf.Clamp(dig, 0f, 1f);
            switch (Phase)
            {
                case ScoopPhase.Idle:
                    SetPhase(ScoopPhase.Plunge);
                    _scoopFloor = ground - ScoopDepth;
                    LastScoop = 0f;
                    goto case ScoopPhase.Plunge;
                case ScoopPhase.Plunge:
                    _wantY = _scoopFloor;
                    wantCurl = DigCurl;
                    if (dig <= 0.05f) SetPhase(ScoopPhase.Lift);
                    else if (WorkPoint.Y < _scoopFloor + 0.15f || _phaseT > 0.8f)
                    {
                        SetPhase(ScoopPhase.Drag);
                        Rumble(0.25f, 0.45f, 0.12f);
                    }
                    break;
                case ScoopPhase.Drag:
                {
                    float t = Mathf.Clamp(_phaseT * pace / DragTime, 0f, 1f);
                    reachOffset = DragPull * t;
                    _wantY = _scoopFloor;
                    wantCurl = Mathf.Lerp(DigCurl, CarryCurl, t);
                    float room = Room;
                    if (room > 1e-4f)
                    {
                        float rate = DigRate * pace / DeformableTerrain.BrushArea(Spread);
                        float v = Terrain.Scoop(WorkPoint, Spread, _scoopFloor, rate, dt, room);
                        PourInto(v);
                        LastScoop += v;
                        TotalDug += v;
                    }
                    else Warn(UseStockpile ? "STOCKPILE FULL: dump some dirt first (L2)." : "BUCKET FULL: dump it (L2).");
                    if (t >= 1f) SetPhase(ScoopPhase.Lift);
                    break;
                }
                case ScoopPhase.Lift:
                    _wantY = carry;
                    wantCurl = CarryCurl;
                    if (WorkPoint.Y > carry - 0.3f || _phaseT > 0.8f) SetPhase(ScoopPhase.Idle);
                    break;
            }
            return reachOffset;
        }

        if (dump > 0.05f)
        {
            CurrentOp = ExcavatorOp.Dump;
            wantCurl = DumpCurl;
            if (BucketCurl < -0.3f)
            {
                float avail = Available;
                if (avail <= 1e-4f)
                    Warn(UseStockpile ? "OUT OF DIRT: dig (R2) to fill the bucket." : "BUCKET EMPTY: dig (R2) to fill it.");
                else if (WorkPoint.Y < GroundUnder(WorkPoint) + 0.1f)
                    Warn("PILE TOO HIGH HERE: move the bucket or raise it (R1).");
                else
                {
                    float rate = DumpRate * dump / DeformableTerrain.BrushArea(Spread);
                    float used = Terrain.Dump(new Vector3(WorkPoint.X, 0f, WorkPoint.Z), Spread, rate, dt, avail);
                    TakeOut(used);
                    TotalDumped += used;
                    Pouring = used > 0f;
                }
            }
            return 0f;
        }

        if (level)
        {
            CurrentOp = ExcavatorOp.Level;
            if (!_levelLatched) { _levelY = ground; _levelLatched = true; }
            _wantY = _levelY;
            wantCurl = 0.35f;
            if (Mathf.Abs(WorkPoint.Y - _levelY) < 0.3f)
            {
                float net = Terrain.Flatten(WorkPoint, Spread, _levelY, LevelRate, dt, Available);
                if (net > 0f) { PourInto(net); TotalDug += net; }
                else { TakeOut(-net); TotalDumped += -net; }
                if (Available < 0.01f && Terrain.HeightAt(WorkPoint) < _levelY - 0.05f) Warn("OUT OF DIRT: can't fill. Dig (R2) somewhere first.");
            }
            return 0f;
        }

        if (tamp)
        {
            CurrentOp = ExcavatorOp.Tamp;
            _tampT += dt;
            float u = Mathf.PosMod(_tampT, TampPeriod) / TampPeriod;
            wantCurl = 0.6f;
            if (u < 0.55f) { _wantY = ground + 0.7f; _tampHit = false; }
            else
            {
                _wantY = ground - 0.1f;
                if (!_tampHit && WorkPoint.Y < ground + 0.15f)
                {
                    _tampHit = true;
                    Terrain.Pack(WorkPoint, Spread, TampStrength, 1f);
                    Rumble(0.35f, 0.6f, 0.1f);
                    _dust?.Restart();
                }
            }
            return 0f;
        }

        if (smooth)
        {
            CurrentOp = ExcavatorOp.Smooth;
            _wantY = ground + 0.05f;
            wantCurl = 0.3f;
            if (WorkPoint.Y < ground + 0.35f) Terrain.Smooth(WorkPoint, Spread, SmoothRate, dt);
            return 0f;
        }

        if (water)
        {
            CurrentOp = ExcavatorOp.Water;
            Terrain.Wet(WorkPoint, Spread, WaterRate, dt);
        }
        return 0f;
    }

    private void SetPhase(ScoopPhase p)
    {
        Phase = p;
        _phaseT = 0f;
    }

    // ================================================================== arm

    /// <summary>Two-link IK for the boom and stick: aim the bucket pin, move it hydraulically, place the nodes.</summary>
    private void UpdateArm(float dt, bool snap)
    {
        var cab = CabTransform;
        float reach = Mathf.Clamp(Reach - _reachOffset, MinReach - DragPull, MaxReach);
        // Cab-local height of the bucket bottom that puts it at _wantY in the world (the cab may be tilted).
        float z = -reach;
        float y = (_wantY - cab.Origin.Y - cab.Basis.X.Y * ArmX - cab.Basis.Z.Y * z) / Mathf.Max(0.2f, cab.Basis.Y.Y);
        _pinTarget = new Vector2(reach + PivotZ, y + Hang - PivotY);

        if (snap) _pin = _pinTarget;
        else
        {
            Vector2 vel = (_pinTarget - _pin) * ArmResponse;
            if (vel.Length() > ArmSpeed) vel = vel.Normalized() * ArmSpeed;
            _pin += vel * dt;
        }
        _pin = ClampReach(_pin);
        ArmError = (ClampReach(_pinTarget) - _pinTarget).Length();

        float D = _pin.Length();
        float alpha = Mathf.Atan2(_pin.Y, _pin.X);
        float cosB = (BoomLength * BoomLength + D * D - StickLength * StickLength) / (2f * BoomLength * D);
        BoomAngle = alpha + Mathf.Acos(Mathf.Clamp(cosB, -1f, 1f));
        Vector2 elbow = new(BoomLength * Mathf.Cos(BoomAngle), BoomLength * Mathf.Sin(BoomAngle));
        StickAngle = Mathf.Atan2(_pin.Y - elbow.Y, _pin.X - elbow.X);

        WorkPoint = cab * new Vector3(ArmX, PivotY + _pin.Y - Hang, PivotZ - _pin.X);

        if (_cab == null) return;
        _cab.Transform = new Transform3D(new Basis(Vector3.Up, CabYaw), new Vector3(0, TurntableY, 0));
        _boom.Transform = new Transform3D(new Basis(Vector3.Right, BoomAngle), new Vector3(ArmX, PivotY, PivotZ));
        _stick.Transform = new Transform3D(new Basis(Vector3.Right, StickAngle - BoomAngle), new Vector3(0, 0, -BoomLength));
        _bucket.Transform = new Transform3D(new Basis(Vector3.Right, -BucketCurl - StickAngle), new Vector3(0, 0, -StickLength));
        var cabLocal = _cab.Transform;
        _cabShape.Transform = cabLocal * new Transform3D(Basis.Identity, new Vector3(0, 0.6f, 0.45f));
        _cabinShape.Transform = cabLocal * new Transform3D(Basis.Identity, new Vector3(-0.75f, 1.8f, -0.65f));

        // Hydraulic rams between the arm parts (cab-local).
        Vector3 P = new(ArmX, PivotY, PivotZ);
        Vector3 db = new(0, Mathf.Sin(BoomAngle), -Mathf.Cos(BoomAngle)), nb = new(0, Mathf.Cos(BoomAngle), Mathf.Sin(BoomAngle));
        Vector3 ds = new(0, Mathf.Sin(StickAngle), -Mathf.Cos(StickAngle)), ns = new(0, Mathf.Cos(StickAngle), Mathf.Sin(StickAngle));
        Vector3 E = P + db * BoomLength, pin = E + ds * StickLength;
        PlaceRam(0, new Vector3(ArmX, 0.45f, -1.25f), P + db * 1.9f - nb * 0.3f);
        PlaceRam(1, P + db * 2.5f + nb * 0.35f, E - ds * 0.55f + ns * 0.2f);
        PlaceRam(2, E + ds * 0.35f + ns * 0.25f, pin - ds * 0.35f + ns * 0.25f);

        float fill = BucketCapacity > 0f ? Mathf.Clamp(Load / BucketCapacity, 0f, 1f) : 0f;
        _loadMesh.Visible = fill > 0.01f;
        _loadMesh.Scale = new Vector3(1f, 0.25f + 0.75f * fill, 0.4f + 0.6f * Mathf.Sqrt(fill));
    }

    private static Vector2 ClampReach(Vector2 p)
    {
        float min = Mathf.Abs(BoomLength - StickLength) + 0.25f, max = BoomLength + StickLength - 0.03f;
        if (p.X < 0.8f) p.X = 0.8f;
        float d = p.Length();
        if (d > max) p *= max / d;
        else if (d < min) p *= min / Mathf.Max(d, 1e-3f);
        return p;
    }

    private void PlaceRam(int i, Vector3 a, Vector3 b)
    {
        Vector3 d = b - a;
        float len = Mathf.Max(d.Length(), 0.01f);
        Vector3 yAxis = d / len;
        Vector3 xAxis = Vector3.Right;                 // the arm moves in the cab's YZ plane
        Vector3 zAxis = xAxis.Cross(yAxis).Normalized();
        float barrel = Mathf.Min(len, 1.3f) * 0.6f;
        _cylBarrel[i].Transform = new Transform3D(new Basis(xAxis, yAxis * barrel, zAxis), a + yAxis * barrel * 0.5f);
        _cylRod[i].Transform = new Transform3D(new Basis(xAxis, yAxis * len, zAxis), (a + b) * 0.5f);
    }

    // ================================================================== effects

    private void UpdateEffects()
    {
        if (_pour != null) _pour.Emitting = Pouring;
        if (_dust != null)
        {
            _dust.GlobalPosition = new Vector3(WorkPoint.X, Terrain.HeightAt(WorkPoint) + 0.2f, WorkPoint.Z);
            bool cutting = CurrentOp == ExcavatorOp.Dig && Phase == ScoopPhase.Drag && LastScoop > 0f;
            bool landing = Pouring;
            if (cutting || landing) _dust.Emitting = true;
            else if (CurrentOp != ExcavatorOp.Tamp) _dust.Emitting = false;
        }
        if (Pouring) Rumble(0.12f, 0f, 0.05f);
    }

    public override void _Process(double delta)
    {
        // Ground ring under the bucket (world-space immediate mesh, so not interpolated).
        _ring.ClearSurfaces();
        if (!Active || Terrain == null) return;
        Color c = CurrentOp switch
        {
            ExcavatorOp.Dig => new Color(1f, 0.4f, 0.2f),
            ExcavatorOp.Dump => new Color(0.3f, 0.8f, 1f),
            ExcavatorOp.Level => new Color(1f, 1f, 0.3f),
            ExcavatorOp.Smooth => new Color(0.6f, 1f, 0.6f),
            ExcavatorOp.Tamp => new Color(0.9f, 0.6f, 1f),
            ExcavatorOp.Water => new Color(0.2f, 0.45f, 1f),
            _ => new Color(1, 1, 1, 0.85f),
        };
        if (Store != null && Store.StockWarning != "") c = new Color(1f, 0.15f, 0.15f);
        Vector3 w = WorkPoint;
        _ring.SurfaceBegin(Mesh.PrimitiveType.Lines, _ringMat);
        const int seg = 40;
        Vector3 prev = default;
        for (int i = 0; i <= seg; i++)
        {
            float a = Mathf.Tau * i / seg;
            Vector3 p = w + new Vector3(Mathf.Cos(a) * Spread, 0, Mathf.Sin(a) * Spread);
            p.Y = Terrain.HeightAt(p) + 0.05f;
            if (i > 0) { _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(prev); _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(p); }
            prev = p;
        }
        Vector3 g = new(w.X, Terrain.HeightAt(w) + 0.05f, w.Z);
        _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(g);
        _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(new Vector3(w.X, Mathf.Max(w.Y, g.Y), w.Z));
        if (CurrentOp == ExcavatorOp.Level)
        {
            Vector3 t = new(w.X, _levelY, w.Z);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t - Vector3.Right * Spread);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t + Vector3.Right * Spread);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t - Vector3.Forward * Spread);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t + Vector3.Forward * Spread);
        }
        _ring.SurfaceEnd();
    }

    private void DrawDebug()
    {
        var cab = CabTransform;
        DebugDraw.Cross(WorkPoint, 0.4f, Colors.Orange);
        Vector3 want = cab * new Vector3(ArmX, PivotY + _pinTarget.Y - Hang, PivotZ - _pinTarget.X);
        DebugDraw.Cross(want, 0.3f, ArmError > 0.05f ? Colors.Red : Colors.Green);
        DebugDraw.Circle(cab * new Vector3(ArmX, 0, 0), cab.Basis.Y, MaxReach, Colors.Yellow, 48);
        DebugDraw.Circle(cab * new Vector3(ArmX, 0, 0), cab.Basis.Y, MinReach, Colors.Yellow, 32);
    }

    // ================================================================== model

    protected override void BuildModel()
    {
        var yellow = Mat(new Color(0.95f, 0.68f, 0.1f), 0.5f);
        var darkYellow = Mat(new Color(0.75f, 0.52f, 0.08f), 0.6f);
        var track = Mat(new Color(0.12f, 0.12f, 0.13f), 0.85f);
        var steel = Mat(new Color(0.45f, 0.46f, 0.48f), 0.35f, 0.7f);
        var chrome = Mat(new Color(0.8f, 0.82f, 0.85f), 0.2f, 0.9f);
        var glass = Mat(new Color(0.12f, 0.17f, 0.22f), 0.08f, 0.3f);
        var dirt = Mat(new Color(0.42f, 0.3f, 0.2f), 0.95f);

        // Undercarriage (moves with the body)
        Box(this, new Vector3(1.9f, 0.5f, 2.4f), new Vector3(0, 0.6f, 0), track);
        BuildTracks(TrackHeight, track, steel);

        // Upper structure (swings)
        _cab = new Node3D { Name = "Cab", Position = new Vector3(0, TurntableY, 0) };
        AddChild(_cab);
        CylX(_cab, 1.05f, 0.25f, Vector3.Zero, track).Transform = new Transform3D(Basis.Identity, new Vector3(0, -0.05f, 0));
        Box(_cab, new Vector3(2.5f, 1.0f, 2.6f), new Vector3(0, 0.55f, 0.15f), yellow);
        Box(_cab, new Vector3(2.5f, 1.05f, 0.8f), new Vector3(0, 0.6f, 1.75f), darkYellow);       // counterweight
        Box(_cab, new Vector3(1.4f, 0.35f, 1.6f), new Vector3(0.55f, 1.2f, 0.6f), yellow);       // engine cover
        Box(_cab, new Vector3(1.0f, 1.5f, 1.3f), new Vector3(-0.75f, 1.8f, -0.65f), yellow);      // cabin
        Box(_cab, new Vector3(0.86f, 1.15f, 0.04f), new Vector3(-0.75f, 1.9f, -1.31f), glass);   // windscreen
        Box(_cab, new Vector3(0.04f, 1.05f, 1.1f), new Vector3(-1.26f, 1.9f, -0.65f), glass);
        Box(_cab, new Vector3(0.04f, 1.05f, 1.1f), new Vector3(-0.24f, 1.9f, -0.65f), glass);
        Box(_cab, new Vector3(1.04f, 0.06f, 1.34f), new Vector3(-0.75f, 2.58f, -0.65f), darkYellow); // roof
        Box(_cab, new Vector3(0.6f, 0.7f, 0.7f), new Vector3(ArmX, 0.8f, -1.05f), darkYellow);   // boom foot
        var exhaust = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.06f, BottomRadius = 0.06f, Height = 0.7f }, MaterialOverride = chrome, Position = new Vector3(0.95f, 1.6f, 0.95f) };
        _cab.AddChild(exhaust);

        _boom = new Node3D { Name = "Boom" };
        _cab.AddChild(_boom);
        Box(_boom, new Vector3(0.45f, 0.55f, BoomLength + 0.3f), new Vector3(0, 0, -BoomLength / 2f), yellow);
        CylX(_boom, 0.2f, 0.6f, Vector3.Zero, steel);

        _stick = new Node3D { Name = "Stick" };
        _boom.AddChild(_stick);
        Box(_stick, new Vector3(0.36f, 0.42f, StickLength + 0.55f), new Vector3(0, 0, (0.55f - StickLength) / 2f), yellow);
        CylX(_stick, 0.17f, 0.55f, Vector3.Zero, steel);

        // Bucket: built hanging straight down from the pin, opening toward the cab (+Z).
        _bucket = new Node3D { Name = "Bucket" };
        _stick.AddChild(_bucket);
        CylX(_bucket, 0.13f, 0.5f, Vector3.Zero, steel);
        Box(_bucket, new Vector3(1.1f, 1.0f, 0.07f), new Vector3(0, -0.55f, -0.32f), darkYellow);
        Box(_bucket, new Vector3(1.1f, 0.07f, 0.62f), new Vector3(0, -1.02f, -0.04f), darkYellow);
        Box(_bucket, new Vector3(0.06f, 1.0f, 0.66f), new Vector3(-0.55f, -0.55f, -0.02f), darkYellow);
        Box(_bucket, new Vector3(0.06f, 1.0f, 0.66f), new Vector3(0.55f, -0.55f, -0.02f), darkYellow);
        for (int k = 0; k < 5; k++)
            Box(_bucket, new Vector3(0.09f, 0.08f, 0.2f), new Vector3(-0.44f + k * 0.22f, -1.02f, 0.34f), steel);
        _loadMesh = Box(_bucket, new Vector3(1.0f, 0.85f, 0.55f), new Vector3(0, -0.6f, -0.02f), dirt);
        _loadMesh.Visible = false;

        // Hydraulic rams (placed every tick)
        for (int i = 0; i < 3; i++)
        {
            _cylBarrel[i] = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.09f, BottomRadius = 0.09f, Height = 1f, RadialSegments = 12 }, MaterialOverride = track };
            _cylRod[i] = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.045f, BottomRadius = 0.045f, Height = 1f, RadialSegments = 10 }, MaterialOverride = chrome };
            _cab.AddChild(_cylBarrel[i]);
            _cab.AddChild(_cylRod[i]);
        }

        // Collision: undercarriage + upper structure + cabin (the arm doesn't collide).
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2f * (TrackHalfGauge + TrackHalfWidth), 1.0f, 2f * TrackHalfLength + TrackHeight) }, Position = new Vector3(0, 0.5f, 0) });
        _cabShape = new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2.5f, 1.2f, 3.4f) } };
        _cabinShape = new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(1.0f, 1.5f, 1.3f) } };
        AddChild(_cabShape);
        AddChild(_cabinShape);

        // Dirt falling out of the bucket
        var clodMat = Mat(new Color(0.4f, 0.29f, 0.19f), 0.95f);
        _pour = new GpuParticles3D
        {
            Amount = 90,
            Lifetime = 0.9,
            Emitting = false,
            LocalCoords = false,
            Position = new Vector3(0, -0.7f, 0.05f),
            DrawPass1 = new BoxMesh { Size = new Vector3(0.14f, 0.12f, 0.14f), Material = clodMat },
            ProcessMaterial = new ParticleProcessMaterial
            {
                EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
                EmissionBoxExtents = new Vector3(0.45f, 0.15f, 0.2f),
                Direction = new Vector3(0, -1, 0),
                Spread = 20f,
                InitialVelocityMin = 0.3f,
                InitialVelocityMax = 1.2f,
                Gravity = new Vector3(0, -9.8f, 0),
                ScaleMin = 0.6f,
                ScaleMax = 1.4f,
                AngularVelocityMin = -200f,
                AngularVelocityMax = 200f,
            },
        };
        _bucket.AddChild(_pour);

        // Dust where the bucket cuts, lands dirt or tamps
        var dustMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.55f, 0.45f, 0.33f, 0.35f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            VertexColorUseAsAlbedo = true,
        };
        _dust = new GpuParticles3D
        {
            Amount = 40,
            Lifetime = 1.4,
            Emitting = false,
            LocalCoords = false,
            TopLevel = true,
            DrawPass1 = new QuadMesh { Size = new Vector2(0.9f, 0.9f), Material = dustMat },
            ProcessMaterial = new ParticleProcessMaterial
            {
                EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
                EmissionSphereRadius = 0.8f,
                Direction = new Vector3(0, 1, 0),
                Spread = 70f,
                InitialVelocityMin = 0.3f,
                InitialVelocityMax = 1.2f,
                Gravity = new Vector3(0, 0.15f, 0),
                ScaleMin = 0.6f,
                ScaleMax = 1.8f,
                Color = new Color(1, 1, 1, 0.6f),
            },
        };
        _dust.PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        AddChild(_dust);

        _ring = new ImmediateMesh();
        _ringMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true };
        _ringInst = new MeshInstance3D { Mesh = _ring, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 10000f, TopLevel = true };
        _ringInst.PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        AddChild(_ringInst);
    }

    // ================================================================== debug

    protected override void RegisterDebug()
    {
        void F(string name, string label, Func<float> get, Action<float> set, float min, float max, float step, string help = null) =>
            Dbg.Float($"excavator.{name}", label, get, set, min, max, step, help, this, persist: true);

        F("swing_rate", "Swing rate (deg/s)", () => SwingRateDeg, v => SwingRateDeg = v, 10f, 360f, 5f);
        F("swing_response", "Swing response", () => SwingResponse, v => SwingResponse = v, 0.5f, 30f, 0.5f, "How fast the swing follows the stick. Lower feels heavier.");
        F("reach_speed", "Reach speed (m/s)", () => ReachSpeed, v => ReachSpeed = v, 0.5f, 10f, 0.25f);
        F("raise_speed", "Raise speed (m/s)", () => RaiseSpeed, v => RaiseSpeed = v, 0.2f, 10f, 0.2f);
        F("arm_speed", "Arm speed (m/s)", () => ArmSpeed, v => ArmSpeed = v, 0.5f, 20f, 0.5f, "Fastest the bucket can travel.");
        F("arm_response", "Arm response", () => ArmResponse, v => ArmResponse = v, 1f, 40f, 0.5f, "How tightly the bucket follows its target.");
        F("min_reach", "Min reach (m)", () => MinReach, v => MinReach = Mathf.Min(v, MaxReach - 0.5f), 2.5f, 7f, 0.1f);
        F("max_reach", "Max reach (m)", () => MaxReach, v => MaxReach = Mathf.Max(v, MinReach + 0.5f), 4f, 7.9f, 0.1f);
        F("bucket_capacity", "Bucket capacity (m³)", () => BucketCapacity, v => BucketCapacity = v, 0.2f, 10f, 0.1f);
        F("dig_rate", "Dig rate (m³/s)", () => DigRate, v => DigRate = v, 0.2f, 20f, 0.1f, "Soil cut per second while the bucket drags.");
        F("dump_rate", "Dump rate (m³/s)", () => DumpRate, v => DumpRate = v, 0.2f, 20f, 0.1f);
        F("scoop_depth", "Scoop depth (m)", () => ScoopDepth, v => ScoopDepth = v, 0.05f, 1.5f, 0.05f, "How far below the ground each scoop cuts.");
        F("clearance", "Carry height (m)", () => Clearance, v => Clearance = v, 0f, 3f, 0.05f, "Bucket height above the ground under it while carrying.");
        F("level_rate", "Level rate (m/s)", () => LevelRate, v => LevelRate = v, 0.05f, 10f, 0.05f);
        F("tamp_strength", "Tamp strength", () => TampStrength, v => TampStrength = v, 0.01f, 1f, 0.01f, "Compaction added per tamp hit.");
        F("tamp_period", "Tamp period (s)", () => TampPeriod, v => TampPeriod = v, 0.15f, 2f, 0.05f);
        F("smooth_rate", "Smooth rate", () => SmoothRate, v => SmoothRate = v, 0.1f, 30f, 0.25f);
        F("water_rate", "Water rate", () => WaterRate, v => WaterRate = v, 0.05f, 5f, 0.05f);
        Dbg.Bool("excavator.use_stockpile", "Bucket ↔ stockpile assist", () => UseStockpile, v => UseStockpile = v,
            "On: a full bucket overflows into the stockpile and dumping keeps pouring from it. Off: you only carry what's in the bucket.", this, persist: true);
        Dbg.Float("excavator.spread", "Bucket spread radius (m)", () => Spread, v => Spread = v, 0.6f, 4f, 0.05f, "D-pad ←/→ in the excavator.", this);
        Dbg.Float("excavator.height", "Carry height offset (m)", () => HeightOffset, v => HeightOffset = v, -3f, 5f, 0.1f, "R1/L1 in the excavator.", this);
        Dbg.Float("excavator.load", "Bucket load (m³)", () => Load, v => Load = Mathf.Clamp(v, 0f, BucketCapacity), 0f, 10f, 0.1f, null, this);

        Dbg.Command("excavator.input", "<drive> <turn> [swing] [reach]", "Hold fixed stick inputs (-1..1) for tests. excavator.player_control to undo.", a =>
        {
            TestInput = true;
            TestDrive = Dbg.ParseFloat(a[0]); TestTurn = a.Length > 1 ? Dbg.ParseFloat(a[1]) : 0f;
            _tSwing = a.Length > 2 ? Dbg.ParseFloat(a[2]) : 0f; _tReach = a.Length > 3 ? Dbg.ParseFloat(a[3]) : 0f;
        }, this);
        Dbg.Action("excavator.player_control", "Give the excavator back to the pad", () => { TestInput = false; _holdTime = 0f; }, null, this);
        Dbg.Command("excavator.hold", "<dig|dump|level|tamp|smooth|water> <seconds> [amount 0..1]", "Hold a bucket action for a while (works in any mode).", a =>
        {
            if (a.Length < 2 || !Enum.TryParse(a[0], true, out ExcavatorOp op)) { Dbg.Error("usage: excavator.hold <op> <seconds> [amount]"); return; }
            _holdOp = op; _holdTime = Dbg.ParseFloat(a[1]); _holdAmount = a.Length > 2 ? Mathf.Clamp(Dbg.ParseFloat(a[2]), 0f, 1f) : 1f;
        }, this);
        Dbg.Command("excavator.aim", "<reach_m> [swing_deg] [height_offset]", "Point the arm: reach from the cab, cab swing relative to the tracks, carry height offset.", a =>
        {
            Reach = Mathf.Clamp(Dbg.ParseFloat(a[0]), MinReach, MaxReach);
            if (a.Length > 1) CabYaw = Mathf.DegToRad(Dbg.ParseFloat(a[1]));
            if (a.Length > 2) HeightOffset = Dbg.ParseFloat(a[2]);
        }, this);
        Dbg.Action("excavator.empty", "Empty the bucket into the stockpile", () => { Store?.AddStock(Load); Load = 0; }, null, this);
        Dbg.Command("excavator.fill", "[m3]", "Fill the bucket with free dirt (debug).", a =>
            Load = Mathf.Clamp(a.Length > 0 ? Dbg.ParseFloat(a[0]) : BucketCapacity, 0f, BucketCapacity), this);

        Dbg.Watch("excavator.arm", () => $"reach {Reach:0.0} m  swing {Mathf.RadToDeg(CabYaw):0}°  boom {Mathf.RadToDeg(BoomAngle):0}° stick {Mathf.RadToDeg(StickAngle):0}°  off-target {ArmError * 100f:0} cm", this);
        Dbg.Watch("excavator.bucket", () => $"{Load:0.00}/{BucketCapacity:0.0} m³  {CurrentOp}{(CurrentOp == ExcavatorOp.Dig ? " " + Phase : "")}  last scoop {LastScoop:0.00} m³  dug {TotalDug:0.0} dumped {TotalDumped:0.0}", this);
    }
}
