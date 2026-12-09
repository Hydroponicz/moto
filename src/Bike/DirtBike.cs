using System;
using Godot;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Bike;

/// <summary>
/// Raycast-suspension dirt bike on a RigidBody3D.
///
/// Model overview (all in _IntegrateForces, 120 Hz):
///  * Two wheels, each a ray along the bike's "pitch-only up" axis (ignores lean, so the
///    suspension keeps working mid-corner). Spring/damper with separate bump/rebound + bump stop.
///  * Tyres: slip-angle lateral force and slip-ratio longitudinal force, combined in a
///    friction circle, scaled by the terrain's surface grip (loose/packed/grass).
///  * Rear wheel has its own angular velocity driven by an engine torque curve through a
///    5-speed box with auto clutch, so wheelspin, roost, lock-ups and powerslides emerge.
///  * Balance: a PD controller holds the physically correct lean angle for the current
///    speed and steer angle (atan(v²·tan δ / g·L)). Rider weight shift adds pitch torque;
///    in the air the stick pitches/whips the bike.
///  * Crashes: body contact at high tilt or a big impulse → bail, auto reset to last safe spot.
///
/// Godot convention: forward is -Z, right is +X, up is +Y.
/// </summary>
public partial class DirtBike : RigidBody3D
{
    public sealed class Wheel
    {
        public string Name;
        public Vector3 MountLocal;
        public bool Grounded;
        public float Compression, PrevCompression;
        public float Omega;          // rad/s
        public float SpinAngle;      // for visuals
        public Vector3 Contact, Normal;
        public float Load, Fx, Fy, VLong, VLat, SlipRatio, SlipAngleDeg, Grip;
        public Vector3 HubWorld;     // for visuals
        public float Sink, Mud;      // soil feedback from the terrain (last tick)
        public float Loose, GrassCover; // soil under the tyre: 1 = fresh loose dirt; grass 0..1
        public float Spin;           // m/s the tyre surface slips over the ground (wheelspin / lock-up)
        public Vector2 RutSlope;     // gradient of the rut/berm detail under the tyre
    }

    public readonly BikeTuning T = new();
    public readonly Wheel Front = new() { Name = "front" };
    public readonly Wheel Rear = new() { Name = "rear" };
    public DeformableTerrain Terrain;

    // Input (set in _PhysicsProcess from GameInput, or by AI later)
    public bool PlayerControlled = true;
    public float InThrottle, InBrake, InRearBrake, InSteer, InLeanFwd, InLeanSide;

    // State
    public float SteerAngle;          // rad, + = right
    public int Gear = 1;
    public float Rpm;
    public float SpeedMs;             // forward speed
    public float LeanDeg, TargetLeanDeg;
    public float PitchDeg;            // nose up = +
    public float VelPitchDeg;         // direction of travel, up = +
    public float YawRateDeg;          // deg/s, right turn = +
    public bool Grounded => Front.Grounded || Rear.Grounded;
    /// <summary>Current ground trick, for the HUD and debug watches: "", "wheelie", "stoppie", "burnout".</summary>
    public string Trick { get; private set; } = "";
    /// <summary>Signed trick angle in degrees (wheelie/stoppie height vs the ground).</summary>
    public float TrickAngleDeg { get; private set; }
    public bool Burnout { get; private set; }
    public float AirTime { get; private set; }
    public float LastAirTime { get; private set; }
    public bool Crashed { get; private set; }
    public bool Frozen;
    public bool DrawDebug;
    public float BestAirTime;
    public float TopSpeed;

    private float _shiftTimer, _shiftCooldown, _crashTimer, _safeTimer;
    private Transform3D _safeXform;
    private bool _resetPending;
    private Transform3D _resetXform;
    private float _launchImpulse;
    private CollisionShape3D _bodyShape;
    private BikeVisual _visual;
    public BikeVisual Visual => _visual;
    /// <summary>Roost, mud splash and dust thrown by the tyres (visual only).</summary>
    public WheelSpray Spray { get; private set; }

    public event Action<float> Landed;      // air time
    public event Action Bailed;

    public override void _Ready()
    {
        CollisionLayer = PhysicsLayers.Vehicles;
        CollisionMask = PhysicsLayers.Terrain | PhysicsLayers.Props | PhysicsLayers.Vehicles;
        ContactMonitor = true;
        MaxContactsReported = 8;
        CanSleep = false;
        ContinuousCd = true;
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        AngularDampMode = DampMode.Replace;
        T.ApplyPreset(1); // Arcade by default; captured as the cvar defaults below
        ApplyPhysicalTuning();

        // Body collider sits above the wheels: only touches the ground in a crash or a huge bottom-out.
        _bodyShape = new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(0.36f, 0.55f, 1.25f) }, Position = new Vector3(0, 0.12f, 0) };
        AddChild(_bodyShape);
        // Rider torso/head for crash detection.
        AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = 0.22f }, Position = new Vector3(0, 1.05f, 0.1f) });

        _visual = new BikeVisual();
        AddChild(_visual);
        _visual.Bind(this);
        Spray = new WheelSpray();
        AddChild(Spray);
        Spray.Bind(this, _visual);

        _safeXform = GlobalTransform;
        T.Register(this, ApplyPhysicalTuning);
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public void ApplyPhysicalTuning()
    {
        Mass = T.Mass;
        CenterOfMass = new Vector3(0, T.ComHeight, 0);
        Inertia = T.Inertia * (T.Mass / 185f);
        AngularDamp = T.AngularDamp;
        float half = T.Wheelbase * 0.5f;
        Front.MountLocal = new Vector3(0, T.MountHeight, -half);
        Rear.MountLocal = new Vector3(0, T.MountHeight, half);
    }

    // ================================================================== input

    private float _traceLeft;
    private int _traceTick;

    public override void _PhysicsProcess(double delta)
    {
        if (_traceLeft > 0)
        {
            _traceLeft -= (float)delta;
            if (_traceTick++ % 6 == 0)
                Dbg.Log($"[trace] z={GlobalPosition.Z,6:0.0} v={SpeedMs * 3.6f,4:0} air={AirTime:0.00} pitch={PitchDeg,4:0} travel={VelPitchDeg,4:0} pRate={Mathf.RadToDeg(AngularVelocity.Dot(GlobalTransform.Basis.X)),5:0} lean={LeanDeg,4:0} yawRate={YawRateDeg,4:0} hdg={Mathf.RadToDeg(GlobalRotation.Y),4:0} F={(Front.Grounded ? Front.Compression.ToString("0.00") : "air ")} R={(Rear.Grounded ? Rear.Compression.ToString("0.00") : "air ")} thr={InThrottle:0.0} brk={InBrake:0.0} st={InSteer:0.0} lf={InLeanFwd:0.0}");
        }
        if (!PlayerControlled) return;
        bool alive = !Crashed;
        InThrottle = alive ? GameInput.Strength(GameInput.Throttle) : 0f;
        float brake = alive ? GameInput.Strength(GameInput.Brake) : 0f;
        InBrake = brake;
        InRearBrake = alive ? Mathf.Max(GameInput.Strength(GameInput.RearBrake), brake * (1f - T.BrakeFrontBias)) : 0f;
        InSteer = alive ? GameInput.Axis(GameInput.SteerLeft, GameInput.SteerRight) : 0f;
        InLeanFwd = alive ? GameInput.Axis(GameInput.LeanBack, GameInput.LeanForward) : 0f;
        InLeanSide = InSteer;

        if (!T.AutoShift)
        {
            if (GameInput.Pressed(GameInput.ShiftUp)) ShiftTo(Gear + 1);
            if (GameInput.Pressed(GameInput.ShiftDown)) ShiftTo(Gear - 1);
        }
        if (GameInput.Pressed(GameInput.ResetBike)) ResetToSafe();
    }

    // ================================================================== physics

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        float dt = state.Step;
        if (_resetPending)
        {
            state.Transform = _resetXform;
            state.LinearVelocity = Vector3.Zero;
            state.AngularVelocity = Vector3.Zero;
            _resetPending = false;
            Crashed = false;
            Front.Omega = Rear.Omega = 0;
            Front.Compression = Rear.Compression = Front.PrevCompression = Rear.PrevCompression = 0;
            AirTime = 0;
            _wasAirborne = false;
            Gear = 1;
            Rpm = T.IdleRpm;
            _visual?.SetRiderVisible(true);
            ResetPhysicsInterpolation();
            return;
        }
        if (Frozen)
        {
            state.LinearVelocity = Vector3.Zero;
            state.AngularVelocity = Vector3.Zero;
            return;
        }

        var xf = state.Transform;
        var b = xf.Basis.Orthonormalized();
        Vector3 fwd = -b.Z, up = b.Y;
        // Level "right" axis. fwd × up flips sign as the nose goes past vertical (back/front flips)
        // and is undefined at vertical, so near vertical use the bike's own side axis, and always
        // keep it on the same side as the bike's right. Otherwise the lean reading jumps 180° mid-flip
        // and the balance controller rolls the bike over sideways.
        Vector3 rightFlat = fwd.Cross(Vector3.Up);
        if (rightFlat.LengthSquared() < 0.04f) rightFlat = new Vector3(b.X.X, 0f, b.X.Z);
        if (rightFlat.Dot(b.X) < 0f) rightFlat = -rightFlat;
        rightFlat = rightFlat.LengthSquared() < 1e-4f ? b.X : rightFlat.Normalized();
        // In the air (both wheels off last tick) use the bike's own side axis, flattened. It stays
        // continuous through a whole flip at any lean, so nothing snaps as the bike passes vertical.
        bool airFrame = !Front.Grounded && !Rear.Grounded && !Crashed;
        if (airFrame)
        {
            Vector3 sideFlat = new(b.X.X, 0f, b.X.Z);
            if (sideFlat.LengthSquared() > 0.04f) rightFlat = sideFlat.Normalized();
        }
        Vector3 headingFlat = Vector3.Up.Cross(rightFlat).Normalized(); // level travel direction of the bike
        Vector3 upNR = rightFlat.Cross(fwd).Normalized(); // bike up with lean removed
        Vector3 com = state.CenterOfMass;                  // offset from origin, global orientation

        SpeedMs = state.LinearVelocity.Dot(fwd);
        // Full ±180° pitch (asin would fold back at 90° and confuse the air assist mid-flip).
        float pitch = Mathf.Atan2(fwd.Y, fwd.Dot(headingFlat));
        PitchDeg = Mathf.RadToDeg(pitch);
        {
            Vector3 lv = state.LinearVelocity;
            float horiz = new Vector2(lv.X, lv.Z).Length();
            VelPitchDeg = lv.LengthSquared() > 1f ? Mathf.RadToDeg(Mathf.Atan2(lv.Y, horiz)) : PitchDeg;
        }
        YawRateDeg = -Mathf.RadToDeg(state.AngularVelocity.Y);
        _lastSurfaceGrip = Rear.Grounded ? Rear.Grip / Mathf.Max(T.Grip, 0.01f) : _lastSurfaceGrip;
        float speed = Mathf.Abs(SpeedMs);
        TopSpeed = Mathf.Max(TopSpeed, speed);
        // Burnout: throttle + brake while (nearly) stopped. The front brake holds, the rear
        // brake lets go and traction assist steps aside so the back wheel spins up.
        Burnout = T.BurnoutEnabled && !Crashed && Rear.Grounded && Front.Grounded && speed < 3f && InThrottle > 0.5f && InBrake > 0.5f;
        _rearBrakeNow = Burnout ? 0f : InRearBrake;

        // ---- balance & steering
        // The stick asks for a lean angle (capped by what the tyres can hold). The front wheel
        // then steers to match the bike's *actual* lean for the current speed, like a real
        // rider's counter-steer settles into a coordinated turn. Below ~2 m/s it blends to
        // direct steering so you can still turn around slowly.
        Vector3 upNow = b.Y;
        // In the air, lean = how far the side axis tips out of level: 0 all the way round a clean flip.
        float roll = airFrame ? Mathf.Asin(Mathf.Clamp(-b.X.Y, -1f, 1f)) : Mathf.Atan2(upNow.Dot(rightFlat), upNow.Dot(upNR));
        LeanDeg = Mathf.RadToDeg(roll);
        const float g = 9.81f;
        float gripLean = Mathf.Atan(Mathf.Max(0.2f, T.Grip * _lastSurfaceGrip * T.LeanGripMargin));
        float maxLean = Mathf.Min(Mathf.DegToRad(T.MaxLeanDeg), gripLean);
        float targetLean = InSteer * maxLean * Mathf.Clamp((speed - 1f) / 4f, 0f, 1f);
        // Air: stick left/right only leans/whips the bike while it's near level and not being flipped.
        // Pulling a flip on one stick always picks up some sideways input, and mid-flip a lean or
        // whip torque points along the bike's spin plane and twists it out sideways.
        float airSteer = InSteer;
        if (airFrame)
        {
            float level = Mathf.Max(0f, Mathf.Cos(pitch));
            airSteer *= level * level * Mathf.Clamp(1f - Mathf.Abs(InLeanFwd) * T.AirFlipSteerCut, 0f, 1f);
            targetLean = airSteer * maxLean;
        }
        TargetLeanDeg = Mathf.RadToDeg(targetLean);

        float maxSteer = Mathf.DegToRad(Mathf.Lerp(T.MaxSteerDeg, T.HighSpeedSteerDeg, Mathf.Clamp(speed / T.SteerSpeedFalloff, 0, 1)));
        // Steer for a lean slightly ahead of the actual one so the bike turns in sharply.
        float steerLean = Mathf.Lerp(roll, targetLean, T.TurnInLead);
        float leanSteer = Mathf.Atan(Mathf.Tan(steerLean) * g * T.Wheelbase / Mathf.Max(speed * speed, 0.01f));
        float directSteer = InSteer * maxSteer;
        float blend = Mathf.Clamp((speed - 2f) / 3f, 0f, 1f);
        float wantSteer = Mathf.Clamp(Mathf.Lerp(directSteer, leanSteer, blend), -maxSteer, maxSteer);
        if (Crashed) wantSteer = 0f;
        SteerAngle = Mathf.MoveToward(SteerAngle, wantSteer, T.SteerRate * dt);
        Vector3 frontFwd = fwd.Rotated(upNR, -SteerAngle);

        // ---- engine
        float drive = UpdateEngine(dt);

        // ---- wheels
        var space = state.GetSpaceState();
        var exclude = new Godot.Collections.Array<Rid> { GetRid() };
        SimWheel(state, space, exclude, Front, xf, b, upNR, frontFwd, com, 0f, dt, isRear: false);
        SimWheel(state, space, exclude, Rear, xf, b, upNR, fwd, com, drive, dt, isRear: true);

        // ---- aero / rolling resistance
        Vector3 v = state.LinearVelocity;
        state.ApplyCentralForce(-v * v.Length() * T.AeroDrag);

        // ---- lean controller
        // Roll about the bike's own axis on two wheels; on one wheel or in the air the bike can be
        // pitched steeply (wheelie, stoppie, flip) and that axis would turn roll torque into yaw,
        // so use the level heading instead.
        Vector3 rollAxis = Front.Grounded && Rear.Grounded ? fwd : headingFlat;
        float rollRate = state.AngularVelocity.Dot(rollAxis);
        float assist = Grounded ? 1f : T.AirRollAssist;
        if (Grounded && speed < 3f) assist = Mathf.Max(assist, T.LowSpeedBalance);
        if (Crashed) assist = 0f;
        float rollAcc = (T.LeanKp * (targetLean - roll) - T.LeanKd * rollRate) * assist;
        state.ApplyTorque(rollAxis * rollAcc * Inertia.Z);

        // ---- turn-in assist (Arcade): drive the yaw rate straight to the rate the lean is heading
        // for. Rolling the bike about its CoM swings the contact patches sideways and the loaded
        // rear tyre kicks the nose the wrong way for a moment; this cancels that and sharpens turn-in.
        if (T.TurnAssist > 0f && Front.Grounded && Rear.Grounded && !Crashed && !Burnout && speed > 3f)
        {
            float leadLean = Mathf.Lerp(roll, targetLean, T.TurnInLead);
            float wantYaw = -g * Mathf.Tan(leadLean) / speed;          // + = left
            float yawNow = state.AngularVelocity.Dot(upNR);
            float fade = (1f - Mathf.Clamp(InRearBrake, 0f, 1f)) * Mathf.Clamp((speed - 3f) / 2f, 0f, 1f);
            state.ApplyTorque(upNR * (wantYaw - yawNow) * T.TurnAssist * fade * Inertia.Y);
        }

        // ---- yaw stability: damp rotation beyond what the steering geometry asks for
        // (stops throttle-on spin-outs; lower it for bigger slides).
        if (Front.Grounded && Rear.Grounded && !Crashed && speed > 3f)
        {
            float yawRate = state.AngularVelocity.Dot(upNR);           // + = left
            float geoRate = -SpeedMs * Mathf.Tan(SteerAngle) / T.Wheelbase; // steer right (+) = yaw right (-)
            float excess = yawRate - geoRate;
            if (Mathf.Sign(excess) == Mathf.Sign(yawRate) && Mathf.Abs(yawRate) > Mathf.Abs(geoRate))
                // Rear brake (○) deliberately lets the back step out for brake-slide turns.
                state.ApplyTorque(-upNR * excess * T.YawStability * (1f - Mathf.Clamp(InRearBrake, 0f, 1f)) * Inertia.Y);
        }

        // ---- rider weight shift / air control
        // Pitch is measured about the flat right axis: + = nose up.
        float pitchRate = state.AngularVelocity.Dot(rightFlat);
        Vector3 vel3 = state.LinearVelocity;
        float speed3 = vel3.Length();
        float velPitch = speed3 > 1f ? Mathf.Atan2(vel3.Y, new Vector2(vel3.X, vel3.Z).Length()) : pitch;
        // A projectile's direction of travel rotates nose-down at g·cos(θ)/v.
        float trajRate = speed3 > 2f ? -g * Mathf.Cos(velPitch) / speed3 : 0f;
        int wheelsDown = (Front.Grounded ? 1 : 0) + (Rear.Grounded ? 1 : 0);

        string trick = "";
        float trickAngle = 0f;
        float brakeScale = 1f;
        if (!Crashed)
        {
            // Touchdown: legs soak up leftover spin so slightly-off landings stick.
            if (wheelsDown > 0 && !_wasGroundedLastTick && AirTime > 0.25f && T.LandingAbsorb > 0f)
            {
                float rollRateNow = state.AngularVelocity.Dot(fwd);
                state.AngularVelocity -= (rightFlat * pitchRate + fwd * rollRateNow) * T.LandingAbsorb;
                pitchRate *= 1f - T.LandingAbsorb;
            }

            // Stick back = pull (wheelie), stick forward = push (stoppie); small dead zone.
            float pull = Mathf.Clamp((-InLeanFwd - 0.15f) / 0.85f, 0f, 1f);
            float push = Mathf.Clamp((InLeanFwd - 0.15f) / 0.85f, 0f, 1f);
            bool wheelie = T.WheelieAssist > 0f && Rear.Grounded && speed > 1.5f && !Burnout && (pull > 0f || !Front.Grounded);
            bool stoppie = !wheelie && T.StoppieAssist > 0f && Front.Grounded && ((speed > 2f && InBrake > 0.3f && push > 0f) || !Rear.Grounded);

            if (wheelie || stoppie)
            {
                // On one wheel nothing else stops the free end swinging round: the rider keeps it
                // pointing where the front wheel steers.
                float yawRateNow = state.AngularVelocity.Dot(upNR);
                float geoRate = -SpeedMs * Mathf.Tan(SteerAngle) / T.Wheelbase;
                float a = wheelie ? T.WheelieAssist : T.StoppieAssist;
                state.ApplyTorque(-upNR * (yawRateNow - geoRate) * T.YawStability * 1.5f * a * Inertia.Y);
                // A front-brake stoppie is yaw-unstable (the braking force tries to swap the ends),
                // so also spring the nose toward the direction of travel.
                Vector3 velFlat = new(state.LinearVelocity.X, 0f, state.LinearVelocity.Z);
                if (stoppie && velFlat.LengthSquared() > 1f)
                {
                    Vector3 fwdFlat = new Vector3(fwd.X, 0f, fwd.Z).Normalized();
                    float headingErr = fwdFlat.SignedAngleTo(velFlat.Normalized(), Vector3.Up);
                    state.ApplyTorque(Vector3.Up * headingErr * 100f * a * Inertia.Y);
                }
            }

            if (wheelie)
            {
                // Wheelie PD: the pull sets the angle (vs the ground under the back wheel), the throttle
                // has to back it up. Released, it sets the front down gently.
                float slope = Mathf.Atan2(-Rear.Normal.Dot(new Vector3(fwd.X, 0, fwd.Z).Normalized()), Rear.Normal.Y);
                float angle = pitch - slope;
                float target = pull * Mathf.DegToRad(T.WheelieMaxDeg) * Mathf.Clamp(0.3f + InThrottle, 0f, 1f);
                float acc = T.WheelieKp * (target - angle) - T.WheelieKd * pitchRate;
                state.ApplyTorque(rightFlat * acc * Inertia.X * T.WheelieAssist);
                if (!Front.Grounded) { trick = "wheelie"; trickAngle = Mathf.RadToDeg(angle); }
                if (Mathf.RadToDeg(angle) > T.WheelieLoopDeg) Crash($"looped out ({Mathf.RadToDeg(angle):0}°)");
            }
            else if (stoppie)
            {
                float slope = Mathf.Atan2(-Front.Normal.Dot(new Vector3(fwd.X, 0, fwd.Z).Normalized()), Front.Normal.Y);
                float angle = slope - pitch; // + = rear wheel up
                float target = speed > 2f ? push * Mathf.DegToRad(T.StoppieMaxDeg) * Mathf.Clamp(InBrake, 0f, 1f) : 0f;
                float acc = T.WheelieKp * (target - angle) + T.WheelieKd * pitchRate;
                // The rider eases the front brake as the rear climbs past the target (applied next tick).
                float over = Mathf.RadToDeg(angle - target) + Mathf.RadToDeg(-pitchRate) * 0.15f;
                brakeScale = Mathf.Clamp(1f - over / 12f, 0f, 1f);
                state.ApplyTorque(-rightFlat * acc * Inertia.X * T.StoppieAssist);
                if (!Rear.Grounded) { trick = "stoppie"; trickAngle = Mathf.RadToDeg(angle); }
                if (Mathf.RadToDeg(angle) > T.StoppieLoopDeg) Crash($"went over the bars ({Mathf.RadToDeg(angle):0}°)");
            }
            else if (wheelsDown == 2)
            {
                // Faded out at a standstill: leaning on the bars of a stopped bike shouldn't
                // pitch it (and it made the parked tyres creep round).
                state.ApplyTorque(-rightFlat * InLeanFwd * T.GroundPitchTorque * Mathf.Clamp((speed - 0.5f) / 1.5f, 0f, 1f));
            }
            else if (wheelsDown == 1)
            {
                // Rider absorbs bucking on crests and lips; also makes wheelies controllable.
                state.ApplyTorque(-rightFlat * InLeanFwd * T.GroundPitchTorque);
                state.ApplyTorque(-rightFlat * pitchRate * T.OneWheelPitchDamp * Inertia.X);
            }
            else
            {
                if (_wasGroundedLastTick && speed3 > 3f)
                {
                    // Takeoff: cancel most of the spin that doesn't match the arc (legs soak the kick).
                    float excess = pitchRate - trajRate;
                    state.AngularVelocity -= rightFlat * excess * T.TakeoffAbsorb;
                    pitchRate -= excess * T.TakeoffAbsorb;
                }
                // Assist: hold the nose on the trajectory, offset by the stick (back = nose up).
                // With stick override the assist lets go while you push, so you can flip it.
                float stick = Mathf.Abs(InLeanFwd);
                float assistW = T.AirPitchAssist * (1f - stick * T.AirStickOverride);
                float target = velPitch - InLeanFwd * Mathf.DegToRad(T.AirPitchRangeDeg);
                float relRate = pitchRate - trajRate;
                float err = Mathf.AngleDifference(pitch, target);
                // Let go past halfway round a flip: finish it the way it's already turning instead of
                // dragging it back (and don't dither when it's exactly upside down). Before that, or
                // when over-rotated past the landing, it's pulled back the short way.
                if (Mathf.Abs(err) > Mathf.DegToRad(160f) && Mathf.Sign(err) != Mathf.Sign(relRate) && Mathf.Abs(relRate) > 1f)
                    err += Mathf.Tau * Mathf.Sign(relRate);
                if (stick > 0.3f) _airManual = true;
                // Arcade: let go part way round a flip and the rider carries the spin on round to the
                // landing angle, rather than stopping it upside down.
                bool finishing = T.AirFlipFinish > 0f && T.AirFlipRateDeg > 0f && _airManual && stick < 0.3f
                                 && Mathf.Abs(err) > Mathf.DegToRad(60f) && Mathf.Sign(err) == Mathf.Sign(relRate);
                FlipFinishing = finishing;
                if (finishing)
                {
                    float keep = Mathf.DegToRad(T.AirFlipRateDeg) * 0.8f * T.AirFlipFinish;
                    float maxAcc = T.AirPitchTorque / Inertia.X;
                    float sustain = Mathf.Clamp((Mathf.Sign(err) * keep - relRate) * T.AirFlipResponse, -maxAcc, maxAcc);
                    state.ApplyTorque(rightFlat * sustain * Inertia.X);
                }
                else
                {
                    float maxAssist = Mathf.Max(T.AirPitchTorque, 300f) / Inertia.X;
                    float acc = Mathf.Clamp(T.AirPitchKp * err - T.AirPitchKd * relRate, -maxAssist, maxAssist);
                    state.ApplyTorque(rightFlat * acc * assistW * Inertia.X);
                    // After a manual rotation, releasing the stick stops the spin (relative to the arc).
                    if (_airManual) state.ApplyTorque(-rightFlat * relRate * T.AirHoldDamp * (1f - stick) * Inertia.X);
                }
                if (T.AirFlipRateDeg > 0f)
                {
                    // Flip control: the stick asks for a spin *rate*. The rider builds it up against the
                    // bike's inertia (AirFlipResponse, capped at AirPitchTorque) and then it holds steady,
                    // so a flip starts with a committed push and carries momentum instead of
                    // accelerating the whole way round.
                    if (stick > 0.05f)
                    {
                        float targetRate = -InLeanFwd * Mathf.DegToRad(T.AirFlipRateDeg);
                        float maxAcc = T.AirPitchTorque / Inertia.X;
                        float flipAcc = Mathf.Clamp((targetRate - (pitchRate - trajRate)) * T.AirFlipResponse, -maxAcc, maxAcc);
                        state.ApplyTorque(rightFlat * flipAcc * Inertia.X);
                    }
                }
                // Direct rider input on top (works even with the assist off).
                else state.ApplyTorque(-rightFlat * InLeanFwd * T.AirPitchTorque);
                state.ApplyTorque(upNR * -airSteer * T.AirYawTorque);
                state.ApplyTorque(rightFlat * _wheelReactionTorque);
            }

            if (Burnout)
            {
                // Pivot around the held front wheel: steer swings the back out (donut).
                state.ApplyTorque(upNR * -InSteer * T.BurnoutYawTorque);
                trick = "burnout";
            }
        }
        Trick = trick;
        TrickAngleDeg = trickAngle;
        _frontBrakeScale = T.StoppieAssist > 0f ? Mathf.Lerp(1f, brakeScale, T.StoppieAssist) : 1f;
        _wheelReactionTorque = 0f;
        _wasGroundedLastTick = wheelsDown > 0;
        if (wheelsDown > 0) { _airManual = false; FlipFinishing = false; }

        // ---- air time / landings
        if (Grounded)
        {
            if (_wasAirborne && AirTime > 0.1f)
            {
                LastAirTime = AirTime;
                BestAirTime = Mathf.Max(BestAirTime, LastAirTime);
                if (LastAirTime > 0.35f && !Crashed)
                {
                    GameInput.Rumble(0.4f, Mathf.Clamp(LastAirTime * 0.5f, 0.2f, 1f), 0.12f + LastAirTime * 0.05f);
                    Landed?.Invoke(LastAirTime);
                }
            }
            AirTime = 0f;
        }
        else AirTime += dt;
        _wasAirborne = !Grounded;

        // ---- test launch
        if (_launchImpulse > 0)
        {
            state.ApplyCentralImpulse((fwd * 0.8f + Vector3.Up * 0.6f).Normalized() * _launchImpulse);
            _launchImpulse = 0;
        }

        CheckCrash(state, up);

        // ---- safe respawn point
        _safeTimer -= dt;
        if (_safeTimer <= 0 && Front.Grounded && Rear.Grounded && !Crashed && Mathf.Abs(LeanDeg) < 25f && up.Dot(Vector3.Up) > 0.85f)
        {
            _safeXform = new Transform3D(Basis.LookingAt(new Vector3(fwd.X, 0, fwd.Z).Normalized(), Vector3.Up), xf.Origin);
            _safeTimer = 0.5f;
        }

        if (DrawDebug)
        {
            Vector3 comW = xf.Origin + com;
            DebugDraw.Cross(comW, 0.15f, Colors.Magenta);
            DebugDraw.Ray(comW, state.LinearVelocity * 0.1f, Colors.Cyan);
            DebugDraw.Ray(comW, upNR * 0.8f, new Color(0.4f, 0.4f, 1f));
            DebugDraw.Ray(comW, up * 0.8f, Colors.Blue);
        }
    }

    private bool _wasAirborne;
    /// <summary>True while the Arcade assist is carrying a released flip round to the landing angle.</summary>
    public bool FlipFinishing { get; private set; }
    private bool _wasGroundedLastTick = true;
    private float _wheelReactionTorque;
    private float _rearBrakeNow;
    private bool _airManual;
    private float _frontBrakeScale = 1f;
    private float _lastSurfaceGrip = 1f;

    private void SimWheel(PhysicsDirectBodyState3D state, PhysicsDirectSpaceState3D space, Godot.Collections.Array<Rid> exclude,
        Wheel w, Transform3D xf, Basis b, Vector3 upNR, Vector3 heading, Vector3 com, float driveTorque, float dt, bool isRear)
    {
        Vector3 mountRel = b * w.MountLocal;
        Vector3 mount = xf.Origin + mountRel;
        Vector3 down = -upNR;
        float rayLen = T.SuspRest + T.WheelRadius;
        w.PrevCompression = w.Compression;

        var query = PhysicsRayQueryParameters3D.Create(mount, mount + down * (rayLen + 0.4f), PhysicsLayers.Drivable, exclude);
        var hit = space.IntersectRay(query);

        // The collider is the 0.5 m terrain; ruts and berms live in a finer detail layer on top, so
        // move the hit onto that surface (and tilt the normal by its slope).
        Vector3 contact = Vector3.Zero, n = Vector3.Up;
        float dist = float.MaxValue;
        w.RutSlope = Vector2.Zero;
        if (hit.Count > 0)
        {
            contact = hit["position"].AsVector3();
            n = hit["normal"].AsVector3();
            if (Terrain != null && hit["collider"].AsGodotObject() is Node cn && cn.GetParent() is Moto.Terrain.TerrainChunk)
            {
                float off = Terrain.Data.SampleDetail(contact.X, contact.Z);
                if (off != 0f)
                {
                    contact -= down * (off / Mathf.Max(0.3f, -down.Y));
                    // A tyre bridges the rut, so it feels a gentler slope than the 10 cm grid; cap it.
                    w.RutSlope = Terrain.Data.SampleDetailGradient(contact.X, contact.Z).LimitLength(0.45f);
                    n = (n + new Vector3(-w.RutSlope.X, 0f, -w.RutSlope.Y)).Normalized();
                }
            }
            dist = (contact - mount).Length();
        }

        if (dist > rayLen)
        {
            w.Grounded = false;
            w.Load = w.Fx = w.Fy = 0;
            w.Sink = 0;
            w.Compression = Mathf.MoveToward(w.Compression, 0, dt * 2f);
            // free wheel: slowly spin down; the rear still gets engine torque (revving in the air)
            float before = w.Omega;
            if (isRear) w.Omega = Mathf.Max(0f, w.Omega + (driveTorque - Mathf.Sign(w.Omega) * (_rearBrakeNow * T.RearBrakeTorque + 2f)) / T.WheelInertia * dt);
            else w.Omega *= 1f - Mathf.Min(1f, (0.3f + InBrake * 20f) * dt);
            // Reaction torque on the chassis: spinning a wheel up pitches the nose up, braking it
            // pitches the nose down (the classic "rev / tap the rear brake in the air").
            float inertia = isRear ? T.WheelInertia : T.FrontWheelInertia;
            _wheelReactionTorque += inertia * (w.Omega - before) / dt * T.WheelReactionScale;
            w.HubWorld = mount + down * (T.SuspRest - w.Compression);
            return;
        }

        float comp = rayLen - dist;
        w.Compression = comp;
        w.Grounded = true;
        w.Contact = contact;
        w.Normal = n;
        w.HubWorld = mount + down * (T.SuspRest - Mathf.Min(comp, T.Travel));

        // ---- suspension
        float compVel = (comp - w.PrevCompression) / dt;
        float k = T.SpringK * (isRear ? 1f : T.FrontSpringScale);
        float spring = k * Mathf.Min(comp, T.Travel);
        float damp = compVel * (compVel > 0 ? T.BumpDamping : T.ReboundDamping);
        float stop = comp > T.Travel ? T.BumpStopK * (comp - T.Travel) : 0f;
        float susp = Mathf.Max(0f, spring + damp + stop);
        w.Load = susp;

        // Where forces act: the tyre patch of a *leaned* bike lies on the bike's centre plane,
        // below the CoM. Putting both the normal force and the tyre forces there gives the real
        // balance (tan(lean) = v²/gR) so the lean controller only has to stabilise, not fight.
        // TireForceLift raises that point toward the CoM to make the bike less twitchy.
        Vector3 contactRel = contact - xf.Origin;
        Vector3 local = b.Inverse() * contactRel;
        Vector3 comLocal = b.Inverse() * com;
        local.X = comLocal.X;
        Vector3 longLocal = local;
        local.Y = Mathf.Lerp(local.Y, comLocal.Y, T.TireForceLift);
        longLocal.Y = Mathf.Lerp(longLocal.Y, comLocal.Y, T.TireForceLiftLong);
        Vector3 applyRel = b * local;          // lateral + normal forces (roll behaviour)
        Vector3 applyLongRel = b * longLocal;  // drive/brake forces (pitch: weight transfer, wheelies, dive)
        state.ApplyForce(upNR * susp, applyRel);
        // Rut walls push the tyre back toward the bottom of the rut (rut-following).
        if (w.RutSlope != Vector2.Zero)
            state.ApplyForce(new Vector3(-w.RutSlope.X, 0f, -w.RutSlope.Y) * susp * T.RutGuide, applyRel);

        // ---- tyre frame
        Vector3 wf = (heading - n * heading.Dot(n)).Normalized();
        Vector3 side = wf.Cross(n).Normalized();
        Vector3 vel = state.LinearVelocity + state.AngularVelocity.Cross(contactRel - com);
        float vLong = vel.Dot(wf), vLat = vel.Dot(side);
        w.VLong = vLong; w.VLat = vLat;

        float surface = Terrain != null ? Terrain.GripAt(contact) : 1f;
        w.Grip = T.Grip * surface;
        float maxF = w.Grip * w.Load;
        // Drive/brake grip: the driven tyre digs in for drive (DriveGrip) and keeps some of its
        // dry-ground traction in mud (MudTraction), while side grip still drops in the mud.
        float surfaceLong = Terrain != null && T.MudTraction > 0f ? Terrain.GripAt(contact, 1f - T.MudTraction) : surface;
        float maxFLong = Mathf.Max(1e-3f, T.Grip * surfaceLong * w.Load * (isRear ? T.DriveGrip : 1f));

        // ---- lateral
        float latDenom = Mathf.Max(Mathf.Abs(vLong), T.LatLowSpeed) * Mathf.Tan(Mathf.DegToRad(T.LatPeakSlipDeg));
        float latGrip = isRear ? T.RearLatGrip : T.FrontLatGrip;
        float fy = -Mathf.Clamp(vLat / latDenom, -1f, 1f) * maxF * latGrip;
        // Near standstill the slip-angle curve is so steep that one 120 Hz step overshoots and the
        // tyres chatter (the parked bike slowly twists). Cap the force at what stops the sideways
        // motion of this end of the bike in one step.
        float endMass = Inertia.Y / (0.25f * T.Wheelbase * T.Wheelbase);
        fy = Mathf.Clamp(fy, -Mathf.Abs(vLat) * endMass / dt, Mathf.Abs(vLat) * endMass / dt);
        w.SlipAngleDeg = Mathf.RadToDeg(Mathf.Atan2(vLat, Mathf.Max(Mathf.Abs(vLong), 0.5f)));

        // ---- longitudinal
        float fx;
        if (isRear)
        {
            const int sub = 8;
            float h = dt / sub, sum = 0f;
            float brakeT = _rearBrakeNow * T.RearBrakeTorque;
            float r = T.WheelRadius;
            if (driveTorque > 0f && T.TractionControl > 0f && !Burnout)
            {
                // Arcade assist: cap drive torque near what the tyre can put down. Any surplus
                // spins the wheel up, so TC 1 = just under the grip limit, lower = more roost.
                // Keep the grip the tyre is already using for cornering (friction circle).
                float lat = Mathf.Min(Mathf.Abs(w.Fy), maxF * 0.95f) / Mathf.Max(maxF, 1e-3f);
                float available = maxFLong * Mathf.Sqrt(Mathf.Max(0f, 1f - lat * lat * T.TractionControl));
                float limit = available * r * (0.95f + 0.6f * (1f - T.TractionControl));
                driveTorque = Mathf.Min(driveTorque, limit);
            }
            for (int i = 0; i < sub; i++)
            {
                float slip = w.Omega * r - vLong;
                float sr = slip / Mathf.Max(Mathf.Abs(vLong), T.SlipLowSpeed);
                float f = Mathf.Clamp(sr / T.LongPeakSlip, -1f, 1f) * maxFLong;
                float before = slip;
                w.Omega += (driveTorque - f * r) / T.WheelInertia * h;
                // Don't let traction overshoot zero slip within a substep (stiff system).
                float after = w.Omega * r - vLong;
                if (Mathf.Sign(before) != Mathf.Sign(after) && Mathf.Abs(driveTorque) < 1e-3f) w.Omega = vLong / r;
                float dec = brakeT / T.WheelInertia * h;
                w.Omega = Mathf.Abs(w.Omega) <= dec ? 0f : w.Omega - Mathf.Sign(w.Omega) * dec;
                sum += f;
            }
            fx = sum / sub;
            w.SlipRatio = (w.Omega * r - vLong) / Mathf.Max(Mathf.Abs(vLong), 1f);
        }
        else
        {
            float brake = InBrake * T.FrontBrakeForce * _frontBrakeScale;
            float lowSpeed = Mathf.Clamp(Mathf.Abs(vLong) / 0.5f, 0f, 1f);
            fx = -Mathf.Sign(vLong) * Mathf.Min(brake, maxFLong * 0.98f) * lowSpeed;
            // brake hold at standstill
            if (InBrake > 0.2f && Mathf.Abs(vLong) < 0.5f) fx = Mathf.Clamp(-vLong * T.Mass * 0.5f / dt, -brake, brake);
            w.Omega = vLong / T.WheelRadius;
            w.SlipRatio = 0f;
        }
        fx -= vLong * T.RollingResistance;
        // Soft ground: the tyre keeps climbing out of the rut it's pressing (bulldozing).
        fx -= Mathf.Clamp(vLong / 0.5f, -1f, 1f) * w.Load * (w.Sink / T.WheelRadius) * T.SoilDrag;

        // Burnout: a tyre spinning far faster than the ground has almost no side grip
        // (combined slip: the force points along the slip velocity), so the back swings round.
        if (isRear && Burnout)
        {
            float spinSlip = Mathf.Abs(w.Omega * T.WheelRadius - vLong);
            float fyMax = maxF * Mathf.Abs(vLat) / Mathf.Max(0.3f, Mathf.Sqrt(vLat * vLat + spinSlip * spinSlip));
            fy = Mathf.Clamp(fy, -fyMax, fyMax);
        }

        // ---- friction circle (an ellipse when drive grip differs from side grip)
        float total = maxF > 1e-3f ? Mathf.Sqrt(fx * fx / (maxFLong * maxFLong) + fy * fy / (maxF * maxF)) : 0f;
        if (total > 1f) { fx /= total; fy /= total; }
        w.Fx = fx; w.Fy = fy;

        Vector3 tyre = wf * fx + side * fy;
        state.ApplyForce(side * fy, applyRel);
        // Burnout: the spinning tyre still eats its grip (lateral slides out) but only a share
        // of it pushes, so the held front wheel stays put.
        if (isRear && Burnout) fx *= T.BurnoutPush;
        state.ApplyForce(wf * fx, applyLongRel);

        // ---- terrain feedback (packing, grass wear, ruts)
        float slipSpeed = Mathf.Abs(vLat) + (isRear ? Mathf.Abs(w.Omega * T.WheelRadius - vLong) : 0f);
        w.Spin = Mathf.Abs(w.Omega * T.WheelRadius - vLong);
        if (Terrain != null)
        {
            var soil = Terrain.ApplyWheel(contact, wf, w.Load, vLong, isRear ? Mathf.Abs(w.Omega * T.WheelRadius - vLong) : 0f, isRear, dt);
            w.Sink = soil.Sink; w.Mud = soil.Moisture; w.Loose = soil.Loose; w.GrassCover = soil.Grass;
        }

        if (DrawDebug)
        {
            DebugDraw.Line(mount, contact, comp > T.Travel ? Colors.Red : Colors.Yellow);
            DebugDraw.Ray(contact, n * 0.4f, Colors.White);
            DebugDraw.Arrow(contact, contact + tyre / 1500f, isRear ? Colors.OrangeRed : Colors.LimeGreen);
            DebugDraw.Ray(contact, wf * 0.5f, Colors.Gray);
        }
    }

    private float UpdateEngine(float dt)
    {
        float ratio = T.TotalRatio(Gear);
        float wheelRpm = Rear.Omega * 60f / Mathf.Tau;
        float fromWheel = wheelRpm * ratio;
        float clutchFloor = T.IdleRpm + InThrottle * (T.ClutchRpm - T.IdleRpm);
        float targetRpm = Mathf.Max(fromWheel, clutchFloor);
        Rpm = Mathf.Lerp(Rpm, Mathf.Min(targetRpm, T.Redline + 200f), 1f - Mathf.Exp(-dt * 25f));

        _shiftTimer -= dt;
        _shiftCooldown -= dt;
        if (T.AutoShift && _shiftCooldown <= 0 && Grounded)
        {
            // Use wheel rpm, but cap it near road speed so big wheelspin doesn't cause upshifts
            // (normal driving slip of ~10-15% still counts).
            float roadWheelRpm = Mathf.Max(0f, SpeedMs) / T.WheelRadius * 60f / Mathf.Tau;
            float roadRpm = Mathf.Min(fromWheel, roadWheelRpm * ratio * 1.25f);
            if (roadRpm > T.ShiftUpRpm && Gear < T.GearRatios.Length) ShiftTo(Gear + 1);
            else if (roadRpm < T.ShiftDownRpm && Gear > 1)
            {
                // only downshift if the lower gear wouldn't over-rev
                float lower = roadWheelRpm * T.TotalRatio(Gear - 1);
                if (lower < T.ShiftUpRpm - 800f) ShiftTo(Gear - 1);
            }
        }

        if (_shiftTimer > 0 || Crashed) return 0f;
        if (fromWheel >= T.Redline) return 0f; // limiter

        if (InThrottle > 0.02f)
            return T.EngineTorque(Rpm) * InThrottle * ratio * T.DriveEfficiency;

        // engine braking (closed throttle)
        if (fromWheel > T.IdleRpm)
            return -T.EngineBrake * (fromWheel / T.Redline) * ratio;
        return 0f;
    }

    private void ShiftTo(int gear)
    {
        gear = Mathf.Clamp(gear, 1, T.GearRatios.Length);
        if (gear == Gear) return;
        Gear = gear;
        _shiftTimer = T.ShiftTime;
        _shiftCooldown = 0.35f;
    }

    private void CheckCrash(PhysicsDirectBodyState3D state, Vector3 up)
    {
        if (Crashed)
        {
            _crashTimer -= state.Step;
            if (_crashTimer <= 0) ResetToSafe();
            return;
        }
        if (!T.CrashEnabled) return;
        int n = state.GetContactCount();
        if (n == 0) return;
        float tilt = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(up.Dot(Vector3.Up), -1f, 1f)));
        float impulse = 0f;
        for (int i = 0; i < n; i++) impulse = Mathf.Max(impulse, state.GetContactImpulse(i).Length());
        if (tilt > T.CrashTiltDeg || impulse > T.CrashImpulse)
            Crash(tilt > T.CrashTiltDeg ? $"tipped over ({tilt:0}°)" : $"impact {impulse:0} N·s");
    }

    public void Crash(string reason)
    {
        if (Crashed) return;
        Crashed = true;
        _crashTimer = T.CrashResetDelay;
        _visual?.SetRiderVisible(false);
        GameInput.Rumble(1f, 1f, 0.35f);
        Dbg.Log($"BAIL: {reason}");
        Bailed?.Invoke();
    }

    // ================================================================== commands

    public void ResetToSafe() => TeleportTo(_safeXform.Origin, _safeXform.Basis);

    public void TeleportTo(Vector3 position, Basis facing)
    {
        // Lift above the terrain so the wheels start just touching.
        float ground = Terrain?.HeightAt(position) ?? position.Y;
        var flatFwd = -facing.Z; flatFwd.Y = 0;
        if (flatFwd.LengthSquared() < 1e-4f) flatFwd = Vector3.Forward;
        _resetXform = new Transform3D(Basis.LookingAt(flatFwd.Normalized(), Vector3.Up), new Vector3(position.X, ground + T.SuspRest + T.WheelRadius - T.MountHeight + 0.05f, position.Z));
        _resetPending = true;
        _safeXform = _resetXform;
    }

    public Transform3D SafeTransform => _safeXform;

    private void RegisterDebug()
    {
        Dbg.Action("bike.reset", "Reset to last safe spot", ResetToSafe, "Same as Create/R.", this);
        Dbg.Action("bike.set_safe_here", "Set safe spot here", () => _safeXform = GlobalTransform, null, this);
        Dbg.Action("bike.launch", "Launch (test jump)", () => _launchImpulse = T.Mass * 9f, "Fling the bike forward and up to test landings.", this);
        Dbg.Action("bike.flip", "Flip over (test crash)", () =>
        {
            var xf = GlobalTransform;
            TeleportTo(xf.Origin, xf.Basis);
            _resetXform = new Transform3D(_resetXform.Basis.Rotated(-_resetXform.Basis.Z.Normalized(), Mathf.Pi * 0.6f), _resetXform.Origin + Vector3.Up);
        }, null, this);
        Dbg.Bool("bike.frozen", "Freeze bike", () => Frozen, v => Frozen = v, "Hold the bike in place (handy for inspecting suspension).", this);
        Dbg.Bool("bike.debug_draw", "Draw forces", () => DrawDebug, v => DrawDebug = v, "Suspension rays, contact normals, tyre forces, CoM, velocity.", this, persist: true);
        Dbg.Bool("bike.player_control", "Player controlled", () => PlayerControlled, v => { PlayerControlled = v; if (!v) InThrottle = InBrake = InSteer = 0; }, null, this);
        Dbg.Command("bike.gear", "<n>", "Force a gear.", a => ShiftTo(Dbg.ParseInt(a[0])), this);
        Dbg.Command("bike.throttle", "<0..1>", "Hold a fixed throttle (disables player control). 'bike.player_control 1' to undo.", a =>
        {
            PlayerControlled = false; InThrottle = Mathf.Clamp(Dbg.ParseFloat(a[0]), 0, 1);
        }, this);
        Dbg.Command("bike.teleport", "<x> <z> [yawDeg]", "Teleport the bike.", a =>
        {
            float yaw = a.Length > 2 ? Mathf.DegToRad(Dbg.ParseFloat(a[2])) : 0f;
            TeleportTo(new Vector3(Dbg.ParseFloat(a[0]), 0, Dbg.ParseFloat(a[1])), Basis.FromEuler(new Vector3(0, yaw, 0)));
        }, this);
        Dbg.Command("bike.trace", "[seconds]", "Log speed/pitch/lean/suspension every 50 ms (default 5 s) for analysing jumps and turns.", a =>
        {
            _traceLeft = a.Length > 0 ? Dbg.ParseFloat(a[0]) : 5f; _traceTick = 0;
        }, this, trainer: true, label: "Trace telemetry 5 s");
        Dbg.Command("bike.input", "<throttle> <brake> <steer> [leanFwd] [rearBrake]", "Hold fixed inputs (disables player control) for repeatable tests.", a =>
        {
            PlayerControlled = false;
            InThrottle = Dbg.ParseFloat(a[0]); InBrake = a.Length > 1 ? Dbg.ParseFloat(a[1]) : 0; InSteer = InLeanSide = a.Length > 2 ? Dbg.ParseFloat(a[2]) : 0;
            InLeanFwd = a.Length > 3 ? Dbg.ParseFloat(a[3]) : 0;
            InRearBrake = a.Length > 4 ? Dbg.ParseFloat(a[4]) : InBrake * (1f - T.BrakeFrontBias);
        }, this);
        Dbg.Action("bike.clear_records", "Clear top speed / best air", () => { TopSpeed = 0; BestAirTime = 0; }, null, this);
        Dbg.Command("bike.state", "", "Dump full wheel/engine state to the log.", _ =>
        {
            foreach (var w in new[] { Front, Rear })
                Dbg.Log($"{w.Name}: grounded={w.Grounded} comp={w.Compression:0.000} load={w.Load:0} Fx={w.Fx:0} Fy={w.Fy:0} vLong={w.VLong:0.00} vLat={w.VLat:0.00} slipR={w.SlipRatio:0.00} slipA={w.SlipAngleDeg:0.0}° omega={w.Omega:0.0} grip={w.Grip:0.00}");
            Dbg.Log($"engine: gear {Gear} rpm {Rpm:0} throttle {InThrottle:0.00} | speed {SpeedMs * 3.6f:0.0} km/h lean {LeanDeg:0.0}° target {TargetLeanDeg:0.0}° steer {Mathf.RadToDeg(SteerAngle):0.0}°");
        }, this, trainer: true, label: "Dump state to log");

        Dbg.Watch("bike.speed", () => $"{SpeedMs * 3.6f,6:0.0} km/h  (top {TopSpeed * 3.6f:0})", this);
        Dbg.Watch("bike.engine", () => $"G{Gear} {Rpm,6:0} rpm  thr {InThrottle:0.00}", this);
        Dbg.Watch("bike.lean", () => $"{LeanDeg,5:0.0}° → {TargetLeanDeg,5:0.0}°  steer {Mathf.RadToDeg(SteerAngle),5:0.0}°", this);
        Dbg.Watch("bike.susp", () => $"F {Front.Compression:0.00}{(Front.Grounded ? "" : "*")}  R {Rear.Compression:0.00}{(Rear.Grounded ? "" : "*")}", this);
        Dbg.Watch("bike.load", () => $"F {Front.Load,5:0} N  R {Rear.Load,5:0} N", this);
        Dbg.Watch("bike.rear_slip", () => $"ratio {Rear.SlipRatio,5:0.00}  angle {Rear.SlipAngleDeg,5:0.0}°", this);
        Dbg.Watch("bike.grip", () => $"F {Front.Grip:0.00}  R {Rear.Grip:0.00}", this);
        Dbg.Watch("bike.pitch", () => $"{PitchDeg,5:0.0}°  travel {VelPitchDeg,5:0.0}°  yaw rate {YawRateDeg,5:0}°/s", this);
        Dbg.Watch("bike.air", () => Grounded ? $"last {LastAirTime:0.00}s  best {BestAirTime:0.00}s" : $"AIR {AirTime:0.00}s", this);
        Dbg.Watch("bike.trick", () => Trick == "" ? "-" : Trick == "burnout" ? $"burnout  rear slip {Rear.SlipRatio:0.0}" : $"{Trick} {TrickAngleDeg:0}°", this);
        Dbg.Watch("bike.soil", () => $"sink F {Front.Sink * 100f:0.0} R {Rear.Sink * 100f:0.0} cm  mud {Mathf.Max(Front.Mud, Rear.Mud) * 100f:0}%", this);
        Dbg.Watch("bike.state", () => Crashed ? "CRASHED" : Frozen ? "frozen" : PlayerControlled ? "ok" : "AI/fixed input", this);
    }
}
