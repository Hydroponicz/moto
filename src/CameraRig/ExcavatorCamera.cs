using Godot;
using Moto.Build;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.CameraRig;

/// <summary>
/// Excavator camera: sits behind and above the cab, follows the cab's swing (so the bucket is
/// always ahead of you) and looks at a point between the cab and the bucket. D-pad ↑/↓ zooms.
/// </summary>
public partial class ExcavatorCamera : Camera3D
{
    public Excavator Target;
    public DeformableTerrain Terrain;

    public float Distance = 15f;
    public float PitchDeg = 40f;
    public float Side = 3f;            // m to the right (the arm side), so the cabin doesn't hide the bucket
    public float YawOffsetDeg;         // look from another angle (debug / screenshots)
    public float FollowSharpness = 5f;
    public float HeadingSharpness = 3.5f;
    public float FocusBlend = 0.75f;   // 0 = look at the cab, 1 = look at the bucket

    private float _yaw;
    private Vector3 _pos, _focus;
    private bool _snap = true;

    public override void _Ready()
    {
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off; // moved in _Process
        Fov = 62f;
        Far = 2000f;
        Dbg.Float("excavator.cam_distance", "Camera distance", () => Distance, v => Distance = v, 4f, 60f, 0.5f, "D-pad ↑/↓ in the excavator.", this, persist: true);
        Dbg.Float("excavator.cam_pitch", "Camera pitch (deg)", () => PitchDeg, v => PitchDeg = v, 5f, 85f, 1f, null, this, persist: true);
        Dbg.Float("excavator.cam_side", "Camera shoulder offset (m)", () => Side, v => Side = v, -10f, 10f, 0.25f, "Positive = over the right shoulder, the arm side.", this, persist: true);
        Dbg.Float("excavator.cam_yaw", "Camera yaw offset (deg)", () => YawOffsetDeg, v => YawOffsetDeg = v, -180f, 180f, 5f, "Look at the excavator from another side.", this);
        Dbg.Float("excavator.cam_focus", "Camera focus (cab → bucket)", () => FocusBlend, v => FocusBlend = v, 0f, 1f, 0.05f, null, this, persist: true);
        Dbg.Float("excavator.cam_sharpness", "Camera follow sharpness", () => FollowSharpness, v => FollowSharpness = v, 0.5f, 30f, 0.5f, null, this, persist: true);
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public void Snap() => _snap = true;

    public override void _Process(double delta)
    {
        if (Target == null || !Current) return;
        float dt = (float)delta;
        float zoom = (GameInput.Held(GameInput.ExZoomOut) ? 1f : 0f) - (GameInput.Held(GameInput.ExZoomIn) ? 1f : 0f);
        Distance = Mathf.Clamp(Distance * (1f + zoom * 1.3f * dt), 5f, 50f);

        Vector3 body = Target.GetGlobalTransformInterpolated().Origin + Vector3.Up * 2f;
        Vector3 focusWant = body.Lerp(Target.WorkPoint, FocusBlend);
        float k = _snap ? 1f : 1f - Mathf.Exp(-dt * FollowSharpness);
        _focus = _snap ? focusWant : _focus.Lerp(focusWant, k);
        float heading = Target.CabHeading + Mathf.DegToRad(YawOffsetDeg);
        _yaw = _snap ? heading : Mathf.LerpAngle(_yaw, heading, 1f - Mathf.Exp(-dt * HeadingSharpness));

        float p = Mathf.DegToRad(PitchDeg);
        Vector3 back = new(Mathf.Sin(_yaw), 0f, Mathf.Cos(_yaw));
        Vector3 right = new(Mathf.Cos(_yaw), 0f, -Mathf.Sin(_yaw));
        Vector3 want = _focus + back * Distance * Mathf.Cos(p) + right * Side + Vector3.Up * Distance * Mathf.Sin(p);
        if (Terrain != null) want.Y = Mathf.Max(want.Y, Terrain.HeightAt(want) + 1f);
        _pos = _snap ? want : _pos.Lerp(want, k);
        _snap = false;
        if ((_focus - _pos).LengthSquared() > 0.01f)
            GlobalTransform = new Transform3D(Basis.LookingAt(_focus - _pos, Vector3.Up), _pos);
    }
}
