using System;

using Godot;

using Moto.DebugTools;

namespace Moto.Bike;

/// <summary>
/// What the tyres throw: roost (clods flung back by wheelspin), mud splash (wet ground at speed)
/// and dust (dry dirt). Also builds up a mud coat on the bike. Visual only: the soil actually moved
/// by the tyres is handled by <see cref="Moto.Terrain.DeformableTerrain.ApplyWheel"/>.
///
/// Each wheel's strength (0..1) is worked out every frame from its spin, speed and the soil under it
/// (<c>spray.wheels</c> watch). Clods are simulated here on the CPU against the real terrain surface
/// (ruts included) and drawn with one MultiMesh, so they always land on the ground whatever the
/// renderer. Dust is GPU particles: it only drifts, so it needs no collision.
/// </summary>
public partial class WheelSpray : Node3D
{
    // Tuning (cvars)
    public bool Enabled = true;
    public float AmountScale = 1f;      // multiplies the clod rate / dust budget
    public float RoostSpinFull = 6f;    // m/s of wheelspin for full roost
    public float SplashSpeed = 7f;      // m/s through mud for a full splash
    public float DustSpeed = 12f;       // m/s on dry dirt for full dust
    public float DustScale = 1f;
    public float ClodSize = 1f;
    public float ClodRate = 160f;       // clods per second per wheel at full strength
    public float ClodLinger = 2.5f;     // seconds a landed clod stays before shrinking away
    public float RoostThrow = 0.7f;     // clod launch speed as a share of the wheelspin speed
    public float MudBuild = 0.05f;      // mud coat gained per second of full splash
    public bool Collide = true;

    /// <summary>Current strengths, 0..1 (read by the HUD watch and the self test).</summary>
    public float RearRoost, RearSplash, RearDust, FrontSplash, FrontDust;
    public float MudCoatForTest => _visual?.MudCoat ?? 0f;

    private const int DustBudget = 40;
    private const float ClodRadius = 0.022f;
    private const float Gravity = 9.81f;

    private DirtBike _bike;
    private BikeVisual _visual;
    private Dust _frontDust, _rearDust;
    private float _forceTime;
    private readonly Random _rng = new();

    // ---- clods
    private struct Clod
    {
        public Vector3 P, V, Axis;
        public float Age, Size, Angle, Spin, LandedAt;
        public Color C;
        public bool Landed, Sticky;
        public int Bounces;
    }

    private Clod[] _clods = Array.Empty<Clod>();
    private int _clodCount;
    private float _rearAcc, _frontAcc;
    private MultiMeshInstance3D _clodInst;
    private MultiMesh _clodMesh;
    private float[] _clodBuf = Array.Empty<float>();

    /// <summary>Clods alive / sitting on the ground (debug and tests).</summary>
    public int ClodCount => _clodCount;
    public int LandedClods { get; private set; }
    /// <summary>Deepest any clod has been below the terrain surface since the last reset (m). Should stay ~0.</summary>
    public float WorstClodBelowGround { get; private set; }
    public void ResetClodStats() => WorstClodBelowGround = 0f;

    private sealed class Dust
    {
        public GpuParticles3D Particles;
        public ParticleProcessMaterial Mat;
    }

    public void Bind(DirtBike bike, BikeVisual visual)
    {
        _bike = bike;
        _visual = visual;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off; // placed by hand in _Process
        _rearDust = MakeDust(rear: true);
        _frontDust = MakeDust(rear: false);

        _clodMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = new SphereMesh
            {
                Radius = ClodRadius, Height = ClodRadius * 1.5f, RadialSegments = 5, Rings = 2,
                Material = new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.7f },
            },
        };
        _clodInst = new MultiMeshInstance3D
        {
            Name = "Clods",
            Multimesh = _clodMesh,
            TopLevel = true, // world-space instance transforms
            CustomAabb = new Aabb(new Vector3(-1000, -200, -1000), new Vector3(2000, 400, 2000)),
        };
        AddChild(_clodInst);
        _clodInst.GlobalTransform = Transform3D.Identity;
        Rebudget();
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    private Dust MakeDust(bool rear)
    {
        var puff = new GradientTexture2D
        {
            Width = 64, Height = 64, Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f), FillTo = new Vector2(1f, 0.5f),
            Gradient = new Gradient { Colors = new[] { new Color(1, 1, 1, 1), new Color(1, 1, 1, 0) }, Offsets = new[] { 0f, 1f } },
        };
        var mat = new ParticleProcessMaterial
        {
            Direction = rear ? new Vector3(0f, 0.6f, 1f) : new Vector3(0f, 1f, 0.3f),
            Spread = 40f,
            InitialVelocityMin = 0.5f,
            InitialVelocityMax = 2f,
            Gravity = new Vector3(0f, 0.15f, 0f),
            DampingMin = 1.2f, DampingMax = 2f,
            ScaleMin = 0.6f, ScaleMax = 1.1f,
            ScaleCurve = Curve01(new[] { (0f, 0.4f), (1f, 1.8f) }),
            ColorRamp = new GradientTexture1D
            {
                Gradient = new Gradient { Colors = new[] { new Color(1, 1, 1, 0f), new Color(1, 1, 1, 0.45f), new Color(1, 1, 1, 0f) }, Offsets = new[] { 0f, 0.15f, 1f } },
            },
            EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(0.15f, 0.05f, 0.15f),
            InheritVelocityRatio = 0.15f,
            AngleMin = 0f, AngleMax = 360f,
        };
        var draw = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            AlbedoTexture = puff,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            BillboardKeepScale = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            DisableReceiveShadows = true,
        };
        var p = new GpuParticles3D
        {
            Name = rear ? "RearDust" : "FrontDust",
            Amount = DustBudget,
            Lifetime = 1.8,
            LocalCoords = false,
            Emitting = false,
            ProcessMaterial = mat,
            DrawPass1 = new QuadMesh { Size = new Vector2(0.9f, 0.9f), Material = draw },
            VisibilityAabb = new Aabb(new Vector3(-10, -3, -10), new Vector3(20, 10, 20)),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(p);
        return new Dust { Particles = p, Mat = mat };
    }

    private static CurveTexture Curve01((float x, float y)[] pts)
    {
        var c = new Curve();
        foreach (var (x, y) in pts) c.AddPoint(new Vector2(x, y));
        return new CurveTexture { Curve = c };
    }

    // ------------------------------------------------------------------ strengths

    /// <summary>How readily the soil under a wheel comes loose: fresh dirt and mud fly, grass and hard pack don't.</summary>
    private static float Soil(DirtBike.Wheel w) => Mathf.Clamp(Mathf.Max(w.Loose, w.Mud) * (1f - 0.7f * w.GrassCover * (1f - w.Mud)), 0f, 1f);

    private float Roost(DirtBike.Wheel w) => !w.Grounded ? 0f : Mathf.SmoothStep(0.6f, RoostSpinFull, w.Spin) * (0.2f + 0.8f * Soil(w));

    private float Splash(DirtBike.Wheel w) => !w.Grounded ? 0f : Mathf.SmoothStep(0.5f, SplashSpeed, Mathf.Abs(w.VLong) + 0.5f * w.Spin) * Mathf.SmoothStep(0.25f, 0.75f, w.Mud);

    private float DustAmount(DirtBike.Wheel w)
    {
        if (!w.Grounded) return 0f;
        float dry = (1f - w.Mud) * (1f - w.Mud);
        return Mathf.SmoothStep(2f, DustSpeed, Mathf.Abs(w.VLong) + w.Spin) * dry * (0.35f + 0.65f * w.Loose) * (1f - 0.8f * w.GrassCover) * DustScale;
    }

    /// <summary>Recompute the strengths from the wheels' current state. Called every frame; public for tests.</summary>
    public void Evaluate()
    {
        if (_bike == null) return;
        var r = _bike.Rear; var f = _bike.Front;
        RearRoost = Roost(r);
        RearSplash = Splash(r);
        RearDust = Mathf.Clamp(DustAmount(r) + 0.5f * RearRoost * (1f - r.Mud), 0f, 1f);
        FrontSplash = Splash(f);
        FrontDust = Mathf.Clamp(DustAmount(f) * 0.6f, 0f, 1f);
        if (_forceTime > 0f) RearRoost = RearSplash = RearDust = FrontSplash = FrontDust = 1f;
    }

    public override void _Process(double delta)
    {
        if (_bike == null) return;
        float dt = Mathf.Min((float)delta, 0.05f);
        _forceTime = Mathf.Max(0f, _forceTime - dt);
        Evaluate();

        // Mud sticks to the bike as you ride through it.
        float muck = RearSplash + FrontSplash + RearRoost * _bike.Rear.Mud;
        if (muck > 0.01f && _forceTime <= 0f) _visual.SetMudCoat(_visual.MudCoat + muck * MudBuild * dt);

        Transform3D xf = _bike.GetGlobalTransformInterpolated();
        Transform3D inv = _bike.GlobalTransform.AffineInverse();
        float rearClods = Enabled ? Mathf.Max(RearRoost, RearSplash * 0.8f) : 0f;
        float frontClods = Enabled ? FrontSplash * 0.8f : 0f;
        Emit(_bike.Rear, xf, inv, rearClods, ref _rearAcc, dt, rear: true);
        Emit(_bike.Front, xf, inv, frontClods, ref _frontAcc, dt, rear: false);
        StepClods(dt);
        DrawClods();
        DriveDust(_rearDust, _bike.Rear, xf, inv, Enabled ? RearDust : 0f);
        DriveDust(_frontDust, _bike.Front, xf, inv, Enabled ? FrontDust : 0f);
    }

    private static readonly Color DirtCol = new(0.42f, 0.31f, 0.21f);
    private static readonly Color MudCol = new(0.16f, 0.11f, 0.075f);
    private static readonly Color GrassCol = new(0.24f, 0.36f, 0.13f);
    private static readonly Color DustCol = new(0.66f, 0.56f, 0.44f);

    /// <summary>The tyre's contact patch on the drawn (interpolated) bike.</summary>
    private static Vector3 ContactOnDrawnBike(DirtBike.Wheel w, Transform3D xf, Transform3D inv) => xf * (inv * w.Contact) + xf.Basis.Y * 0.04f;

    private float Rand(float a, float b) => a + (float)_rng.NextDouble() * (b - a);

    private void Emit(DirtBike.Wheel w, Transform3D xf, Transform3D inv, float strength, ref float acc, float dt, bool rear)
    {
        if (strength < 0.02f) { acc = 0f; return; }
        acc += strength * ClodRate * AmountScale * dt;
        int n = (int)acc;
        acc -= n;
        if (n == 0) return;

        Basis b = xf.Basis.Orthonormalized();
        Vector3 at = ContactOnDrawnBike(w, xf, inv);
        // Roost goes back and up off the rear tyre; splash fans up and out round either wheel.
        Vector3 dir = (b * (rear ? new Vector3(0f, 0.55f, 1f) : new Vector3(0f, 1f, 0.35f))).Normalized();
        float spread = Mathf.DegToRad(rear ? 22f : 60f);
        float spin = _forceTime > 0f ? RoostSpinFull * 1.5f : w.Spin;
        float v = rear ? Mathf.Clamp(spin * RoostThrow, 2.5f, 13f) : Mathf.Clamp(Mathf.Abs(w.VLong) * 0.45f, 1.5f, 6f);
        if (rear && RearSplash > RearRoost) v = Mathf.Max(v, Mathf.Clamp(Mathf.Abs(w.VLong) * 0.45f, 1.5f, 6f));
        Vector3 inherit = _bike.LinearVelocity * 0.5f;
        Color baseCol = DirtCol.Lerp(MudCol, w.Mud).Lerp(GrassCol, 0.5f * w.GrassCover * (1f - w.Mud));
        float size = ClodSize * (0.8f + 0.5f * w.Mud);
        Vector3 side = b.X;
        Vector3 e1 = (side - dir * side.Dot(dir)).Normalized(), e2 = dir.Cross(e1);
        bool sticky = w.Mud > 0.5f;

        for (int i = 0; i < n; i++)
        {
            if (_clodCount >= _clods.Length) Remove(0); // budget full: recycle the oldest
            // Random direction inside a cone round dir.
            float ang = Rand(0f, Mathf.Tau), cone = spread * Mathf.Sqrt((float)_rng.NextDouble());
            Vector3 perp = e1 * Mathf.Cos(ang) + e2 * Mathf.Sin(ang);
            Vector3 d = (dir * Mathf.Cos(cone) + perp * Mathf.Sin(cone)).Normalized();
            var c = new Clod
            {
                P = at + side * Rand(-0.1f, 0.1f) + b.Z * Rand(-0.08f, 0.08f),
                V = d * v * Rand(0.55f, 1f) + inherit,
                Axis = new Vector3(Rand(-1, 1), Rand(-1, 1), Rand(-1, 1)).Normalized(),
                Angle = Rand(0f, Mathf.Tau),
                Spin = Rand(-12f, 12f),
                Size = size * Rand(0.5f, 1.5f),
                C = baseCol * Rand(0.85f, 1.12f),
                Sticky = sticky,
            };
            if (c.Axis.LengthSquared() < 0.5f) c.Axis = Vector3.Up;
            c.C.A = 1f;
            _clods[_clodCount++] = c;
        }
    }

    private void Remove(int i)
    {
        // Keep oldest-first order so the budget recycles the oldest clod.
        Array.Copy(_clods, i + 1, _clods, i, _clodCount - i - 1);
        _clodCount--;
    }

    private void StepClods(float dt)
    {
        var terrain = _bike.Terrain;
        int landed = 0;
        int write = 0;
        for (int i = 0; i < _clodCount; i++)
        {
            ref Clod c = ref _clods[i];
            c.Age += dt;
            float r = ClodRadius * c.Size;
            if (!c.Landed)
            {
                c.V.Y -= Gravity * dt;
                c.V *= 1f - 0.25f * dt; // air drag
                c.P += c.V * dt;
                c.Angle += c.Spin * dt;
                if (Collide && terrain != null)
                {
                    float ground = terrain.HeightAt(c.P);
                    if (c.P.Y - r < ground)
                    {
                        c.P.Y = ground + r;
                        // Dry clods skip once; mud splats and sticks.
                        if (!c.Sticky && c.Bounces == 0 && c.V.Y < -2f)
                        {
                            c.V = new Vector3(c.V.X * 0.35f, -c.V.Y * 0.2f, c.V.Z * 0.35f);
                            c.Bounces++;
                        }
                        else
                        {
                            c.Landed = true;
                            c.LandedAt = c.Age;
                            c.V = Vector3.Zero;
                        }
                    }
                }
            }
            else if (terrain != null)
            {
                // Sit on the ground, even as ruts get dug under it.
                c.P.Y = terrain.HeightAt(c.P) + r * 0.6f;
            }

            bool dead = c.Landed ? c.Age - c.LandedAt > ClodLinger : c.Age > 4f;
            if (dead) continue;
            if (c.Landed) landed++;
            if (terrain != null)
            {
                float below = terrain.HeightAt(c.P) - (c.P.Y - r * 0.6f);
                if (Collide && below > WorstClodBelowGround) WorstClodBelowGround = below;
            }
            if (write != i) _clods[write] = c;
            write++;
        }
        _clodCount = write;
        LandedClods = landed;
    }

    private void DrawClods()
    {
        const int stride = 16; // 12 floats transform + 4 colour
        for (int i = 0; i < _clodCount; i++)
        {
            ref Clod c = ref _clods[i];
            float shrink = c.Landed ? Mathf.Clamp((ClodLinger - (c.Age - c.LandedAt)) / 0.4f, 0f, 1f) : 1f;
            float s = c.Size * shrink;
            Basis bs = new Basis(c.Axis, c.Angle).Scaled(new Vector3(s, c.Landed ? s * 0.6f : s, s));
            int o = i * stride;
            _clodBuf[o + 0] = bs.X.X; _clodBuf[o + 1] = bs.Y.X; _clodBuf[o + 2] = bs.Z.X; _clodBuf[o + 3] = c.P.X;
            _clodBuf[o + 4] = bs.X.Y; _clodBuf[o + 5] = bs.Y.Y; _clodBuf[o + 6] = bs.Z.Y; _clodBuf[o + 7] = c.P.Y;
            _clodBuf[o + 8] = bs.X.Z; _clodBuf[o + 9] = bs.Y.Z; _clodBuf[o + 10] = bs.Z.Z; _clodBuf[o + 11] = c.P.Z;
            _clodBuf[o + 12] = c.C.R; _clodBuf[o + 13] = c.C.G; _clodBuf[o + 14] = c.C.B; _clodBuf[o + 15] = 1f;
        }
        _clodMesh.VisibleInstanceCount = _clodCount;
        if (_clodCount > 0) RenderingServer.MultimeshSetBuffer(_clodMesh.GetRid(), _clodBuf);
    }

    private void DriveDust(Dust d, DirtBike.Wheel w, Transform3D xf, Transform3D inv, float strength)
    {
        d.Particles.GlobalTransform = new Transform3D(xf.Basis.Orthonormalized(), ContactOnDrawnBike(w, xf, inv));
        strength = Mathf.Clamp(strength, 0f, 1f);
        d.Particles.AmountRatio = strength;
        bool emit = strength > 0.02f;
        if (d.Particles.Emitting != emit) d.Particles.Emitting = emit;
        float spin = _forceTime > 0f ? RoostSpinFull * 1.5f : w.Spin;
        d.Mat.Color = DustCol;
        d.Mat.InitialVelocityMax = 0.5f + 0.15f * (Mathf.Abs(w.VLong) + spin);
    }

    private void Rebudget()
    {
        // Enough for ~2.5 s of full roost from both wheels plus the ones lying on the ground.
        int cap = Mathf.Clamp(Mathf.RoundToInt(ClodRate * AmountScale * 2f * 2.5f), 64, 4000);
        if (cap != _clods.Length)
        {
            _clods = new Clod[cap];
            _clodCount = 0;
            _clodBuf = new float[cap * 16];
            _clodMesh.VisibleInstanceCount = 0;
            _clodMesh.InstanceCount = cap;
        }
        foreach (var d in new[] { _frontDust, _rearDust })
            d.Particles.Amount = Mathf.Max(1, Mathf.RoundToInt(DustBudget * AmountScale));
    }

    // ------------------------------------------------------------------ debug

    private void RegisterDebug()
    {
        const string cat = "Bike spray";
        Dbg.Bool("spray.enabled", "Tyre spray", () => Enabled, v => Enabled = v, "Roost, mud splash and dust from the wheels.", this, persist: true, category: cat);
        Dbg.Float("spray.amount", "Spray amount", () => AmountScale, v => { AmountScale = v; Rebudget(); }, 0.1f, 3f, 0.1f, "Scales the clod rate and dust budget.", this, persist: true, category: cat);
        Dbg.Float("spray.clod_rate", "Clods per second", () => ClodRate, v => { ClodRate = v; Rebudget(); }, 10f, 800f, 10f, "Per wheel at full strength.", this, persist: true, category: cat);
        Dbg.Float("spray.clod_linger", "Clods stay on ground (s)", () => ClodLinger, v => ClodLinger = v, 0f, 30f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.roost_spin", "Full roost at spin (m/s)", () => RoostSpinFull, v => RoostSpinFull = v, 1f, 30f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.roost_throw", "Roost throw speed", () => RoostThrow, v => RoostThrow = v, 0.1f, 2f, 0.05f, "Clod speed as a share of wheelspin speed.", this, persist: true, category: cat);
        Dbg.Float("spray.splash_speed", "Full splash at (m/s)", () => SplashSpeed, v => SplashSpeed = v, 1f, 30f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.dust_speed", "Full dust at (m/s)", () => DustSpeed, v => DustSpeed = v, 1f, 40f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.dust", "Dust amount", () => DustScale, v => DustScale = v, 0f, 3f, 0.1f, null, this, persist: true, category: cat);
        Dbg.Float("spray.clod_size", "Clod size", () => ClodSize, v => ClodSize = v, 0.2f, 4f, 0.1f, null, this, persist: true, category: cat);
        Dbg.Bool("spray.collide", "Clods land on the ground", () => Collide, v => Collide = v, "Off = clods fall through the terrain (cheaper).", this, persist: true, category: cat);
        Dbg.Float("spray.mud_build", "Mud coat build-up", () => MudBuild, v => MudBuild = v, 0f, 1f, 0.01f, "Mud coat gained per second of full splash.", this, persist: true, category: cat);
        Dbg.Float("spray.bike_mud", "Bike mud coat", () => _visual.MudCoat, v => _visual.SetMudCoat(v), 0f, 1f, 0.05f, "How muddy the bike is right now.", this, category: cat);
        Dbg.Action("spray.wash", "Wash the bike", () => _visual.SetMudCoat(0f), null, this, category: cat);
        Dbg.Action("spray.clear", "Clear clods", () => { _clodCount = 0; ResetClodStats(); }, "Remove every clod lying around.", this, category: cat);
        Dbg.Command("spray.test", "[seconds]", "Fire every emitter at full strength (check the look while parked).", a =>
            _forceTime = a.Length > 0 ? Dbg.ParseFloat(a[0]) : 3f, this, trainer: true, label: "Test tyre spray", category: cat);
        Dbg.Watch("spray.wheels", () =>
            $"R roost {RearRoost:0.00} splash {RearSplash:0.00} dust {RearDust:0.00} | F splash {FrontSplash:0.00} dust {FrontDust:0.00} | coat {_visual.MudCoat:0.00}", this);
        Dbg.Watch("spray.clods", () => $"{_clodCount} ({LandedClods} landed), worst below ground {WorstClodBelowGround * 100f:0.0} cm", this);
    }
}
