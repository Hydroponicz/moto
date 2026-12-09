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

    public void SetRiderVisible(bool v) { if (_rider != null) _rider.Visible = v; }

    public override void _Process(double delta)
    {
        if (_bike == null) return;
        float dt = (float)delta;
        var t = _bike.T;

        // Rear hub follows suspension.
        _rearWheel.Position = _bike.ToLocal(_bike.Rear.HubWorld);
        // Front: steer the fork; wheel hub along fork in fork space.
        _fork.Rotation = new Vector3(0, -_bike.SteerAngle, 0);
        _frontWheel.Position = _fork.ToLocal(_bike.Front.HubWorld) * new Vector3(0, 1, 1);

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
