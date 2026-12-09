using Godot;
using Moto.Bike;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.CameraRig;

/// <summary>
/// Third-person bike camera. Follows the direction of travel (not the bike's nose, so
/// whips and slides read well), right stick orbits and springs back, R3 cycles presets.
/// </summary>
public partial class ChaseCamera : Camera3D
{
    public DirtBike Target;
    public DeformableTerrain Terrain;

    public struct Preset { public string Name; public float Distance, Height, LookHeight, Fov; }
    public Preset[] Presets =
    {
        new() { Name = "chase", Distance = 5.2f, Height = 1.8f, LookHeight = 0.9f, Fov = 70f },
        new() { Name = "far", Distance = 9f, Height = 3.2f, LookHeight = 0.8f, Fov = 65f },
        new() { Name = "close", Distance = 3.2f, Height = 1.3f, LookHeight = 1.0f, Fov = 75f },
    };
    public int PresetIndex;

    public float FollowSharpness = 4f;
    public float HeadingSharpness = 3f;
    public float SpeedFovBoost = 12f;
    public float OrbitSpeed = 2.5f;
    public float OrbitReturn = 2.5f;

    private float _heading;      // yaw of the follow direction
    private float _orbitYaw, _orbitPitch;
    private Vector3 _pos;
    private bool _snap = true;

    public override void _Ready()
    {
        // Moved in _Process, so it must not be physics-interpolated.
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        Dbg.Enum("camera.preset", "Chase preset", System.Array.ConvertAll(Presets, p => p.Name), () => PresetIndex, v => PresetIndex = v, null, this, persist: true);
        Dbg.Float("camera.distance", "Distance", () => Presets[PresetIndex].Distance, v => Presets[PresetIndex].Distance = v, 1, 30, 0.25f, "Distance for the current preset.", this);
        Dbg.Float("camera.height", "Height", () => Presets[PresetIndex].Height, v => Presets[PresetIndex].Height = v, 0, 15, 0.1f, null, this);
        Dbg.Float("camera.fov", "FOV", () => Presets[PresetIndex].Fov, v => Presets[PresetIndex].Fov = v, 30, 110, 1, null, this);
        Dbg.Float("camera.follow_sharpness", "Follow sharpness", () => FollowSharpness, v => FollowSharpness = v, 0.5f, 30, 0.5f, null, this, persist: true);
        Dbg.Float("camera.heading_sharpness", "Heading sharpness", () => HeadingSharpness, v => HeadingSharpness = v, 0.2f, 20, 0.2f, null, this, persist: true);
        Dbg.Float("camera.speed_fov", "Speed FOV boost", () => SpeedFovBoost, v => SpeedFovBoost = v, 0, 40, 1, null, this, persist: true);
        Dbg.Action("camera.snap", "Snap behind bike", () => _snap = true, null, this);
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public void Snap() => _snap = true;

    public override void _Process(double delta)
    {
        if (Target == null || !Current) return;
        float dt = (float)delta;
        if (GameInput.Pressed(GameInput.CameraCycle)) PresetIndex = (PresetIndex + 1) % Presets.Length;
        var p = Presets[PresetIndex];

        var bikeXf = Target.GetGlobalTransformInterpolated();
        Vector3 bikePos = bikeXf.Origin;
        Vector3 vel = Target.LinearVelocity; vel.Y = 0;
        Vector3 nose = -bikeXf.Basis.Z; nose.Y = 0;

        // Follow the velocity when moving, the nose when slow.
        Vector3 dir = vel.Length() > 3f ? vel.Normalized() : (nose.LengthSquared() > 1e-4f ? nose.Normalized() : Vector3.Forward);
        float wantHeading = Mathf.Atan2(-dir.X, -dir.Z);
        if (_snap) _heading = wantHeading;
        else _heading = Mathf.LerpAngle(_heading, wantHeading, 1f - Mathf.Exp(-dt * HeadingSharpness));

        // Right stick orbit, springs back when released.
        Vector2 look = GameInput.Vector(GameInput.LookLeft, GameInput.LookRight, GameInput.LookUp, GameInput.LookDown);
        if (look.LengthSquared() > 0.01f)
        {
            _orbitYaw -= look.X * OrbitSpeed * dt;
            _orbitPitch = Mathf.Clamp(_orbitPitch + look.Y * OrbitSpeed * 0.6f * dt, -0.6f, 1.0f);
        }
        else
        {
            _orbitYaw = Mathf.LerpAngle(_orbitYaw, 0, 1f - Mathf.Exp(-dt * OrbitReturn));
            _orbitPitch = Mathf.Lerp(_orbitPitch, 0, 1f - Mathf.Exp(-dt * OrbitReturn));
        }

        float yaw = _heading + _orbitYaw;
        Vector3 back = new Vector3(Mathf.Sin(yaw), 0, Mathf.Cos(yaw)); // +Z rotated = behind
        Vector3 want = bikePos + back * p.Distance * Mathf.Cos(_orbitPitch) + Vector3.Up * (p.Height + p.Distance * Mathf.Sin(_orbitPitch));

        if (Terrain != null)
        {
            float ground = Terrain.HeightAt(want) + 0.6f;
            if (want.Y < ground) want.Y = ground;
        }

        _pos = _snap ? want : _pos.Lerp(want, 1f - Mathf.Exp(-dt * FollowSharpness));
        _snap = false;

        Vector3 lookAt = bikePos + Vector3.Up * p.LookHeight;
        if ((lookAt - _pos).LengthSquared() > 0.01f)
            GlobalTransform = new Transform3D(Basis.LookingAt(lookAt - _pos, Vector3.Up), _pos);

        float speed = Target.LinearVelocity.Length();
        Fov = Mathf.Lerp(Fov, p.Fov + Mathf.Clamp(speed / 30f, 0, 1) * SpeedFovBoost, 1f - Mathf.Exp(-dt * 3f));
    }
}
