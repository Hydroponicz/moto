using Godot;

namespace Moto.Bike;

/// <summary>
/// Placeholder bike + rider built from primitives. Replace with a real model later; keep the
/// same hooks (wheel hubs follow suspension, fork follows steering, rider follows inputs).
/// </summary>
public partial class BikeVisual : Node3D
{
    private DirtBike _bike;
    private Node3D _frontWheel, _rearWheel, _fork, _rider, _riderTorso;
    private MeshInstance3D _frontTire, _rearTire;

    private static StandardMaterial3D Mat(Color c, float rough = 0.6f, float metal = 0f) => new() { AlbedoColor = c, Roughness = rough, Metallic = metal };

    // Mud coat: each material drifts toward the mud colour by its own exposure (tyres get the most).
    private readonly System.Collections.Generic.List<(StandardMaterial3D mat, Color col, float rough, float exposure)> _coat = new();
    private static readonly Color CoatCol = new(0.19f, 0.13f, 0.085f);

    private StandardMaterial3D Coated(StandardMaterial3D m, float exposure)
    {
        _coat.Add((m, m.AlbedoColor, m.Roughness, exposure));
        return m;
    }

    /// <summary>How muddy the bike looks, 0 = clean, 1 = caked.</summary>
    public float MudCoat { get; private set; }
    private float _coatShown = -1f;

    public void SetMudCoat(float amount)
    {
        MudCoat = Mathf.Clamp(amount, 0f, 1f);
        // Only touch the materials once the change is visible.
        if (Mathf.Abs(MudCoat - _coatShown) < 0.004f && MudCoat > 0f && MudCoat < 1f) return;
        _coatShown = MudCoat;
        amount = MudCoat;
        foreach (var (mat, col, rough, exposure) in _coat)
        {
            float k = amount * exposure;
            mat.AlbedoColor = col.Lerp(CoatCol, k);
            mat.Roughness = Mathf.Lerp(rough, 0.9f, k);
        }
    }

    public void Bind(DirtBike bike)
    {
        _bike = bike;
        Moto.DebugTools.Dbg.Watch("bike.visual", () => $"drop {_drop * 100f:0.0} cm  tyre gap F {TyreGap(false) * 100f:0.0} R {TyreGap(true) * 100f:0.0} cm", this);
        var plastic = Coated(Mat(new Color(0.95f, 0.35f, 0.08f), 0.4f), 0.55f);
        var dark = Mat(new Color(0.08f, 0.08f, 0.09f), 0.8f);
        var tyre = Coated(Mat(new Color(0.08f, 0.08f, 0.09f), 0.8f), 0.95f);
        var metal = Coated(Mat(new Color(0.7f, 0.7f, 0.72f), 0.3f, 0.8f), 0.6f);
        var gear = Coated(Mat(new Color(0.12f, 0.25f, 0.65f), 0.6f), 0.4f);
        var skin = Coated(Mat(new Color(0.9f, 0.9f, 0.92f), 0.3f), 0.15f);

        float r = bike.T.WheelRadius;
        _frontWheel = MakeWheel(r, tyre, metal, out _frontTire);
        _rearWheel = MakeWheel(r, tyre, metal, out _rearTire);
        AddChild(_rearWheel);

        // Frame / tank / seat / rear fender
        AddBox(new Vector3(0.16f, 0.30f, 0.75f), new Vector3(0, 0.12f, 0.0f), metal);
        AddBox(new Vector3(0.30f, 0.20f, 0.45f), new Vector3(0, 0.38f, -0.18f), plastic);           // tank/shrouds
        AddBox(new Vector3(0.24f, 0.08f, 0.75f), new Vector3(0, 0.46f, 0.28f), dark);               // seat
        AddBox(new Vector3(0.22f, 0.05f, 0.45f), new Vector3(0, 0.44f, 0.80f), plastic, -12f);      // rear fender
        AddBox(new Vector3(0.22f, 0.28f, 0.30f), new Vector3(0, -0.05f, 0.05f), metal);             // engine
        // swingarm (static approximation)
        AddBox(new Vector3(0.06f, 0.06f, 0.62f), new Vector3(0.10f, -0.12f, 0.42f), metal, 8f);
        AddBox(new Vector3(0.06f, 0.06f, 0.62f), new Vector3(-0.10f, -0.12f, 0.42f), metal, 8f);

        // Fork + bars + front fender (steers)
        _fork = new Node3D { Position = new Vector3(0, 0.45f, -0.55f) };
        AddChild(_fork);
        var bars = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.015f, BottomRadius = 0.015f, Height = 0.8f }, MaterialOverride = metal, RotationDegrees = new Vector3(0, 0, 90), Position = new Vector3(0, 0.22f, 0.08f) };
        _fork.AddChild(bars);
        var plate = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.25f, 0.22f, 0.04f) }, MaterialOverride = plastic, Position = new Vector3(0, 0.05f, -0.14f), RotationDegrees = new Vector3(-20, 0, 0) };
        _fork.AddChild(plate);
        _fork.AddChild(_frontWheel);

        // Rider
        _rider = new Node3D { Position = new Vector3(0, 0.55f, 0.15f) };
        AddChild(_rider);
        _riderTorso = new Node3D();
        _rider.AddChild(_riderTorso);
        _riderTorso.AddChild(new MeshInstance3D { Mesh = new CapsuleMesh { Radius = 0.16f, Height = 0.62f }, MaterialOverride = gear, Position = new Vector3(0, 0.32f, 0), RotationDegrees = new Vector3(-25, 0, 0) });
        _riderTorso.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.14f, Height = 0.28f }, MaterialOverride = skin, Position = new Vector3(0, 0.72f, -0.14f) });
        // legs (rough)
        foreach (float sx in new[] { -0.17f, 0.17f })
            _rider.AddChild(new MeshInstance3D { Mesh = new CapsuleMesh { Radius = 0.07f, Height = 0.6f }, MaterialOverride = gear, Position = new Vector3(sx, -0.08f, -0.05f), RotationDegrees = new Vector3(55, 0, 0) });
    }

    private Node3D MakeWheel(float r, Material tire, Material hub, out MeshInstance3D tireMesh)
    {
        var w = new Node3D();
        tireMesh = new MeshInstance3D { Mesh = new TorusMesh { InnerRadius = r - 0.09f, OuterRadius = r, Rings = 24, RingSegments = 10 }, MaterialOverride = tire, RotationDegrees = new Vector3(0, 0, 90) };
        w.AddChild(tireMesh);
        // spokes so you can see it spin
        for (int i = 0; i < 3; i++)
            tireMesh.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.02f, 0.03f, (r - 0.08f) * 2f) }, MaterialOverride = hub, RotationDegrees = new Vector3(0, i * 60f, 0) });
        return w;
    }

    private void AddBox(Vector3 size, Vector3 pos, Material m, float pitchDeg = 0f)
        => AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = size }, MaterialOverride = m, Position = pos, RotationDegrees = new Vector3(pitchDeg, 0, 0) });

    // ------------------------------------------------------------------ wheel placement
    // The physics casts its suspension rays straight down (lean removed), so the physics hub sits
    // off the bike's centre plane when leaned. Drawn wheels stay in the frame: each hub moves only
    // along the bike's up axis, at the height where the leaned tyre just touches the ground. A
    // leaned bike sits lower than the vertical rays say, so if a tyre needs more than full
    // extension the whole drawn bike drops instead (see WheelDrop).
    private const float TyreTube = 0.045f;   // torus tube radius (MakeWheel)
    private float _drop;

    /// <summary>How far (m, along the bike's up axis) the drawn bike sits below the physics body to keep leaned tyres on the ground.</summary>
    public float WheelDrop => _drop;

    /// <summary>Gap (m) between the drawn tyre's lowest point and the ground at its contact; ~0 when grounded. For tests and the bike.visual watch.</summary>
    public float TyreGap(bool rear)
    {
        var w = rear ? _bike.Rear : _bike.Front;
        if (!w.Grounded) return 0f;
        var wheel = rear ? _rearWheel : _frontWheel;
        Vector3 hub = wheel.GlobalPosition;
        Basis b = _bike.GlobalBasis.Orthonormalized();
        Vector3 bx = (rear ? b : b * _fork.Basis).X;
        float down = Mathf.Sqrt(Mathf.Max(0f, 1f - bx.Y * bx.Y));
        return hub.Y - (_bike.T.WheelRadius - TyreTube) * down - TyreTube - w.Contact.Y;
    }

    /// <summary>World height the hub needs for this tyre (lowest point of the leaned wheel) to touch the ground.</summary>
    private float TouchHeight(DirtBike.Wheel w, Vector3 axle)
    {
        float r = _bike.T.WheelRadius;
        // Lowest point of a leaned wheel: (r - tube) along the wheel plane's own "down", then the tube.
        float down = Mathf.Sqrt(Mathf.Max(0f, 1f - axle.Y * axle.Y));
        return w.Contact.Y + (r - TyreTube) * down + TyreTube;
    }

    private void PlaceWheels(float dt)
    {
        var t = _bike.T;
        Basis b = _bike.GlobalBasis.Orthonormalized();
        Vector3 origin = _bike.GlobalPosition;
        float full = t.MountHeight - t.SuspRest;          // hub y (bike-local) at full extension
        bool upright = b.Y.Y > 0.25f;
        _fork.Rotation = new Vector3(0, -_bike.SteerAngle, 0);
        Vector3 frontAxle = (b * _fork.Basis).X;
        // The front hub sits in the steered fork at a fixed fork-space z; only its height along the
        // fork (= along the bike's up axis, no rake yet) moves.
        float forkZ = _bike.Front.MountLocal.Z - _fork.Position.Z;
        Vector3 forkHubBase = _fork.Position + _fork.Basis * new Vector3(0f, 0f, forkZ); // bike-local, y excluded below
        forkHubBase.Y = 0f;

        // Bike-local hub heights (before the drop) where each tyre would touch.
        float yr = full + _bike.Rear.Compression, yf = full + _bike.Front.Compression;
        float want = 0f;
        if (upright)
        {
            if (_bike.Rear.Grounded)
            {
                float baseY = origin.Y + b.Z.Y * _bike.Rear.MountLocal.Z;
                yr = (TouchHeight(_bike.Rear, b.X) - baseY) / b.Y.Y;
                want = Mathf.Max(want, full - yr);
            }
            if (_bike.Front.Grounded)
            {
                float baseY = origin.Y + (b * forkHubBase).Y;
                yf = (TouchHeight(_bike.Front, frontAxle) - baseY) / b.Y.Y;
                want = Mathf.Max(want, full - yf);
            }
        }
        want = Mathf.Clamp(want, 0f, 0.5f);
        // Follow the lean closely; ease back up after it (takeoffs shouldn't pop).
        _drop = Mathf.MoveToward(_drop, want, dt * (want > _drop ? 8f : 2f));
        _drop = Mathf.Max(_drop, want - 0.01f);
        Position = new Vector3(0f, -_drop, 0f);

        float top = full + t.Travel + 0.02f;
        yr = Mathf.Clamp(yr + _drop, full, top);
        yf = Mathf.Clamp(yf + _drop, full, top);
        _rearWheel.Position = new Vector3(0f, yr, _bike.Rear.MountLocal.Z);
        _frontWheel.Position = new Vector3(0f, yf - _fork.Position.Y, forkZ);
    }

    public override void _ExitTree() => Moto.DebugTools.Dbg.RemoveOwner(this);

    public void SetRiderVisible(bool v) { if (_rider != null) _rider.Visible = v; }

    public override void _Process(double delta)
    {
        if (_bike == null) return;
        float dt = (float)delta;
        var t = _bike.T;

        PlaceWheels(dt);

        _bike.Front.SpinAngle += _bike.Front.Omega * dt;
        _bike.Rear.SpinAngle += _bike.Rear.Omega * dt;
        // Wheels roll about local X; -angle because forward is -Z.
        _frontTire.Rotation = new Vector3(-_bike.Front.SpinAngle, 0, Mathf.Pi / 2);
        _rearTire.Rotation = new Vector3(-_bike.Rear.SpinAngle, 0, Mathf.Pi / 2);

        // Rider body language: lean forward/back and into turns.
        var targetPos = new Vector3(_bike.InLeanSide * 0.12f, 0.55f + (_bike.Grounded ? 0 : 0.08f), 0.15f - _bike.InLeanFwd * 0.18f);
        _rider.Position = _rider.Position.Lerp(targetPos, 1f - Mathf.Exp(-dt * 10f));
        _riderTorso.Rotation = _riderTorso.Rotation.Lerp(new Vector3(-_bike.InLeanFwd * 0.35f, 0, -_bike.InLeanSide * 0.25f), 1f - Mathf.Exp(-dt * 10f));
    }
}
