using Godot;

using Moto.DebugTools;

namespace Moto.Bike;

/// <summary>
/// What the tyres throw: roost (clods flung back by wheelspin), mud splash (wet ground at speed)
/// and dust (dry dirt). Also builds up a mud coat on the bike. Visual only: the soil actually moved
/// by the tyres is handled by <see cref="Moto.Terrain.DeformableTerrain.ApplyWheel"/>.
/// Each wheel has a clod emitter and a dust emitter; their strength (0..1) is worked out every frame
/// from the wheel's spin, speed and the soil under it, and shown in the <c>spray.wheels</c> watch.
/// </summary>
public partial class WheelSpray : Node3D
{
    // Tuning (cvars)
    public bool Enabled = true;
    public float AmountScale = 1f;      // multiplies the particle budget
    public float RoostSpinFull = 6f;    // m/s of wheelspin for full roost
    public float SplashSpeed = 7f;      // m/s through mud for a full splash
    public float DustSpeed = 12f;       // m/s on dry dirt for full dust
    public float DustScale = 1f;
    public float ClodSize = 1f;
    public float RoostThrow = 0.7f;     // clod launch speed as a share of the wheelspin speed
    public float MudBuild = 0.05f;      // mud coat gained per second of full splash
    public bool Collide = true;

    /// <summary>Current strengths, 0..1 (read by the HUD watch and the self test).</summary>
    public float RearRoost, RearSplash, RearDust, FrontSplash, FrontDust;
    public float MudCoatForTest => _visual?.MudCoat ?? 0f;

    private const int ClodBudget = 220, DustBudget = 40;

    private DirtBike _bike;
    private BikeVisual _visual;
    private Emitters _front, _rear;
    private GpuParticlesCollisionHeightField3D _ground;
    private float _forceTime;

    private sealed class Emitters
    {
        public GpuParticles3D Clods, Dust;
        public ParticleProcessMaterial ClodMat, DustMat;
    }

    public void Bind(DirtBike bike, BikeVisual visual)
    {
        _bike = bike;
        _visual = visual;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off; // placed by hand in _Process
        _rear = MakeEmitters(rear: true);
        _front = MakeEmitters(rear: false);

        // Clods land on the ground instead of falling through it. Only layer 1 (terrain, props)
        // goes into the height map: the bike is on layer 2 so roost isn't caught under the fender.
        _ground = new GpuParticlesCollisionHeightField3D
        {
            Size = new Vector3(32f, 16f, 32f),
            Resolution = GpuParticlesCollisionHeightField3D.ResolutionEnum.Resolution256,
            UpdateMode = GpuParticlesCollisionHeightField3D.UpdateModeEnum.WhenMoved,
            FollowCameraEnabled = true,
            CullMask = 1,
        };
        AddChild(_ground);
        SetLayers(visual, 2);
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    private Emitters MakeEmitters(bool rear)
    {
        var e = new Emitters();

        // ---- clods: small lumps of dirt / mud
        e.ClodMat = new ParticleProcessMaterial
        {
            Direction = rear ? new Vector3(0f, 0.55f, 1f) : new Vector3(0f, 1f, 0.35f),
            Spread = rear ? 22f : 60f,
            InitialVelocityMin = 2f,
            InitialVelocityMax = 6f,
            Gravity = new Vector3(0f, -9.8f, 0f),
            DampingMin = 0.2f, DampingMax = 0.6f,
            ScaleMin = 0.5f, ScaleMax = 1.5f,
            ScaleCurve = Curve01(new[] { (0f, 1f), (0.8f, 1f), (1f, 0f) }),
            EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(0.1f, 0.03f, 0.08f),
            InheritVelocityRatio = 0.5f,
            AngularVelocityMin = -540f, AngularVelocityMax = 540f,
            CollisionMode = ParticleProcessMaterial.CollisionModeEnum.Rigid,
            CollisionFriction = 0.9f,
            CollisionBounce = 0.1f,
            CollisionUseScale = true,
        };
        var clodDraw = new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.75f };
        e.Clods = new GpuParticles3D
        {
            Name = rear ? "RearClods" : "FrontClods",
            Amount = ClodBudget,
            Lifetime = 1.3,
            LocalCoords = false,
            Emitting = false,
            ProcessMaterial = e.ClodMat,
            DrawPass1 = new SphereMesh { Radius = 0.024f, Height = 0.036f, RadialSegments = 5, Rings = 2, Material = clodDraw },
            VisibilityAabb = new Aabb(new Vector3(-12, -4, -12), new Vector3(24, 10, 24)),
            CollisionBaseSize = 0.03f,
            Layers = 2,
        };
        AddChild(e.Clods);

        // ---- dust: soft billboards that hang in the air
        var puff = new GradientTexture2D
        {
            Width = 64, Height = 64, Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f), FillTo = new Vector2(1f, 0.5f),
            Gradient = new Gradient { Colors = new[] { new Color(1, 1, 1, 1), new Color(1, 1, 1, 0) }, Offsets = new[] { 0f, 1f } },
        };
        e.DustMat = new ParticleProcessMaterial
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
        var dustDraw = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            AlbedoTexture = puff,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            BillboardKeepScale = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            DisableReceiveShadows = true,
        };
        e.Dust = new GpuParticles3D
        {
            Name = rear ? "RearDust" : "FrontDust",
            Amount = DustBudget,
            Lifetime = 1.8,
            LocalCoords = false,
            Emitting = false,
            ProcessMaterial = e.DustMat,
            DrawPass1 = new QuadMesh { Size = new Vector2(0.9f, 0.9f), Material = dustDraw },
            VisibilityAabb = new Aabb(new Vector3(-10, -3, -10), new Vector3(20, 10, 20)),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Layers = 2,
        };
        AddChild(e.Dust);
        return e;
    }

    private static CurveTexture Curve01((float x, float y)[] pts)
    {
        var c = new Curve();
        foreach (var (x, y) in pts) c.AddPoint(new Vector2(x, y));
        return new CurveTexture { Curve = c };
    }

    private static void SetLayers(Node n, uint layers)
    {
        if (n is VisualInstance3D vi) vi.Layers = layers;
        foreach (var child in n.GetChildren()) SetLayers(child, layers);
    }

    // ------------------------------------------------------------------ strengths

    /// <summary>How readily the soil under a wheel comes loose: fresh dirt and mud fly, grass and hard pack don't.</summary>
    private static float Soil(DirtBike.Wheel w) => Mathf.Clamp(Mathf.Max(w.Loose, w.Mud) * (1f - 0.7f * w.GrassCover * (1f - w.Mud)), 0f, 1f);

    private float Roost(DirtBike.Wheel w) => !w.Grounded ? 0f : Mathf.SmoothStep(0.6f, RoostSpinFull, w.Spin) * (0.2f + 0.8f * Soil(w));

    private float Splash(DirtBike.Wheel w) => !w.Grounded ? 0f : Mathf.SmoothStep(0.5f, SplashSpeed, Mathf.Abs(w.VLong) + 0.5f * w.Spin) * Mathf.SmoothStep(0.25f, 0.75f, w.Mud);

    private float Dust(DirtBike.Wheel w)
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
        RearDust = Mathf.Clamp(Dust(r) + 0.5f * RearRoost * (1f - r.Mud), 0f, 1f);
        FrontSplash = Splash(f);
        FrontDust = Mathf.Clamp(Dust(f) * 0.6f, 0f, 1f);
        if (_forceTime > 0f) RearRoost = RearSplash = RearDust = FrontSplash = FrontDust = 1f;
    }

    public override void _Process(double delta)
    {
        if (_bike == null) return;
        float dt = (float)delta;
        _forceTime = Mathf.Max(0f, _forceTime - dt);
        Evaluate();

        // Mud sticks to the bike as you ride through it.
        float muck = RearSplash + FrontSplash + RearRoost * _bike.Rear.Mud;
        if (muck > 0.01f && _forceTime <= 0f) _visual.SetMudCoat(_visual.MudCoat + muck * MudBuild * dt);

        Transform3D xf = _bike.GetGlobalTransformInterpolated();
        Transform3D inv = _bike.GlobalTransform.AffineInverse();
        Drive(_rear, _bike.Rear, xf, inv, Mathf.Max(RearRoost, RearSplash * 0.8f), RearDust, rear: true);
        Drive(_front, _bike.Front, xf, inv, FrontSplash * 0.8f, FrontDust, rear: false);
    }

    private static readonly Color DirtCol = new(0.42f, 0.31f, 0.21f);
    private static readonly Color MudCol = new(0.16f, 0.11f, 0.075f);
    private static readonly Color GrassCol = new(0.24f, 0.36f, 0.13f);
    private static readonly Color DustCol = new(0.66f, 0.56f, 0.44f);

    private void Drive(Emitters e, DirtBike.Wheel w, Transform3D xf, Transform3D inv, float clods, float dust, bool rear)
    {
        // Sit at the tyre's contact patch on the drawn (interpolated) bike.
        Vector3 at = xf * (inv * w.Contact) + xf.Basis.Y * 0.04f;
        var t = new Transform3D(xf.Basis.Orthonormalized(), at);
        e.Clods.GlobalTransform = t;
        e.Dust.GlobalTransform = t;

        bool on = Enabled;
        SetRate(e.Clods, on ? clods : 0f);
        SetRate(e.Dust, on ? dust : 0f);

        float spin = _forceTime > 0f ? RoostSpinFull * 1.5f : w.Spin;
        float speed = Mathf.Abs(w.VLong);
        float v = rear ? Mathf.Clamp(spin * RoostThrow, 2.5f, 13f) : Mathf.Clamp(speed * 0.45f, 1.5f, 6f);
        e.ClodMat.InitialVelocityMin = v * 0.55f;
        e.ClodMat.InitialVelocityMax = v;
        e.ClodMat.Color = DirtCol.Lerp(MudCol, w.Mud).Lerp(GrassCol, 0.5f * w.GrassCover * (1f - w.Mud));
        e.ClodMat.CollisionMode = Collide ? ParticleProcessMaterial.CollisionModeEnum.Rigid : ParticleProcessMaterial.CollisionModeEnum.Disabled;
        e.ClodMat.ScaleMin = 0.5f * ClodSize * (0.8f + 0.5f * w.Mud);
        e.ClodMat.ScaleMax = 1.5f * ClodSize * (0.8f + 0.5f * w.Mud);
        e.DustMat.Color = DustCol;
        e.DustMat.InitialVelocityMax = 0.5f + 0.15f * (speed + spin);
    }

    private void SetRate(GpuParticles3D p, float strength)
    {
        strength = Mathf.Clamp(strength, 0f, 1f);
        p.AmountRatio = strength;
        bool emit = strength > 0.02f;
        if (p.Emitting != emit) p.Emitting = emit;
    }

    private void Rebudget()
    {
        foreach (var e in new[] { _front, _rear })
        {
            e.Clods.Amount = Mathf.Max(1, Mathf.RoundToInt(ClodBudget * AmountScale));
            e.Dust.Amount = Mathf.Max(1, Mathf.RoundToInt(DustBudget * AmountScale));
        }
    }

    // ------------------------------------------------------------------ debug

    private void RegisterDebug()
    {
        const string cat = "Bike spray";
        Dbg.Bool("spray.enabled", "Tyre spray", () => Enabled, v => Enabled = v, "Roost, mud splash and dust from the wheels.", this, persist: true, category: cat);
        Dbg.Float("spray.amount", "Particle budget", () => AmountScale, v => { AmountScale = v; Rebudget(); }, 0.1f, 3f, 0.1f, "Scales the most clods/dust alive per wheel.", this, persist: true, category: cat);
        Dbg.Float("spray.roost_spin", "Full roost at spin (m/s)", () => RoostSpinFull, v => RoostSpinFull = v, 1f, 30f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.roost_throw", "Roost throw speed", () => RoostThrow, v => RoostThrow = v, 0.1f, 2f, 0.05f, "Clod speed as a share of wheelspin speed.", this, persist: true, category: cat);
        Dbg.Float("spray.splash_speed", "Full splash at (m/s)", () => SplashSpeed, v => SplashSpeed = v, 1f, 30f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.dust_speed", "Full dust at (m/s)", () => DustSpeed, v => DustSpeed = v, 1f, 40f, 0.5f, null, this, persist: true, category: cat);
        Dbg.Float("spray.dust", "Dust amount", () => DustScale, v => DustScale = v, 0f, 3f, 0.1f, null, this, persist: true, category: cat);
        Dbg.Float("spray.clod_size", "Clod size", () => ClodSize, v => ClodSize = v, 0.2f, 4f, 0.1f, null, this, persist: true, category: cat);
        Dbg.Bool("spray.collide", "Clods land on the ground", () => Collide, v => Collide = v, null, this, persist: true, category: cat);
        Dbg.Float("spray.mud_build", "Mud coat build-up", () => MudBuild, v => MudBuild = v, 0f, 1f, 0.01f, "Mud coat gained per second of full splash.", this, persist: true, category: cat);
        Dbg.Float("spray.bike_mud", "Bike mud coat", () => _visual.MudCoat, v => _visual.SetMudCoat(v), 0f, 1f, 0.05f, "How muddy the bike is right now.", this, category: cat);
        Dbg.Action("spray.wash", "Wash the bike", () => _visual.SetMudCoat(0f), null, this, category: cat);
        Dbg.Command("spray.test", "[seconds]", "Fire every emitter at full strength (check the look while parked).", a =>
            _forceTime = a.Length > 0 ? Dbg.ParseFloat(a[0]) : 3f, this, trainer: true, label: "Test tyre spray", category: cat);
        Dbg.Watch("spray.wheels", () =>
            $"R roost {RearRoost:0.00} splash {RearSplash:0.00} dust {RearDust:0.00} | F splash {FrontSplash:0.00} dust {FrontDust:0.00} | coat {_visual.MudCoat:0.00}", this);
    }
}
