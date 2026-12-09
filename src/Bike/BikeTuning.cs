using Godot;
using Moto.DebugTools;

namespace Moto.Bike;

/// <summary>
/// Every tunable of the bike in one place. All fields are registered as persistent cvars under
/// "bike.*" so you can tune live from the trainer, then 'cvars.save' (keeps them between runs)
/// or 'cvars.diff bike.' (prints what you changed so it can be baked into these defaults).
///
/// Units: metres, kilograms, seconds, newtons, degrees (where noted).
/// Approximate reference: a 450cc motocross bike + rider.
/// </summary>
public sealed class BikeTuning
{
    // Mass
    public float Mass = 185f;              // bike 110 + rider 75
    public float ComHeight = -0.05f;       // centre of mass, local Y
    public Vector3 Inertia = new(45f, 34f, 16f); // pitch (X), yaw (Y), roll (Z)
    public float AngularDamp = 0.6f;

    // Geometry
    public float Wheelbase = 1.48f;
    public float MountHeight = 0.0f;
    public float WheelRadius = 0.34f;

    // Suspension
    public float SuspRest = 0.36f;         // mount → hub at full extension
    public float Travel = 0.30f;
    public float SpringK = 10500f;         // N/m per wheel
    public float BumpDamping = 900f;       // N·s/m when compressing
    public float ReboundDamping = 1300f;   // N·s/m when extending
    public float BumpStopK = 120000f;
    public float FrontSpringScale = 0.9f;

    // Tyres
    public float Grip = 1.35f;             // base friction coefficient
    public float LatPeakSlipDeg = 7f;      // slip angle at peak lateral force
    public float LatLowSpeed = 1.2f;       // m/s floor for slip-angle calc (stability at standstill)
    public float LongPeakSlip = 0.14f;     // slip ratio at peak drive/brake force
    public float SlipLowSpeed = 3f;
    public float FrontLatGrip = 1.05f;
    public float RearLatGrip = 0.92f;      // < front makes the rear step out under power
    public float TireForceLift = 0.6f;     // lateral: 0 = at contact patch, 1 = at CoM height (less tipping torque)
    public float TireForceLiftLong = 0.1f; // drive/brake: lower = more weight transfer, wheelies and stoppies
    public float RollingResistance = 12f;  // N per m/s
    public float AeroDrag = 0.38f;         // N per (m/s)², ½·ρ·Cd·A

    // Engine / drivetrain
    public float PeakTorque = 46f;         // N·m at the crank
    public float PeakTorqueRpm = 8500f;
    public float IdleRpm = 1800f;
    public float ClutchRpm = 4800f;        // auto clutch slips up to this rpm from a stop
    public float Redline = 11500f;
    public float[] GearRatios = { 2.17f, 1.73f, 1.42f, 1.18f, 1.0f };
    public float PrimaryRatio = 2.73f;
    public float FinalDrive = 3.85f;
    public float DriveEfficiency = 0.9f;
    public float EngineBrake = 14f;        // crank N·m at redline, throttle closed
    public float WheelInertia = 1.3f;      // rear wheel + drivetrain, kg·m²
    public float TractionControl = 1.0f;   // 0 = raw (easy wheelspin), 1 = drive torque capped at the grip limit
    public bool AutoShift = true;
    public float ShiftUpRpm = 10800f;
    public float ShiftDownRpm = 5200f;
    public float ShiftTime = 0.09f;

    // Brakes
    public float FrontBrakeForce = 2600f;  // N at the contact patch
    public float RearBrakeTorque = 520f;   // N·m on the rear wheel
    public float BrakeFrontBias = 0.7f;    // combined brake (L2) split

    // Steering & balance
    public float MaxSteerDeg = 32f;
    public float HighSpeedSteerDeg = 7f;
    public float SteerSpeedFalloff = 22f;  // m/s where steering reaches HighSpeedSteerDeg
    public float SteerRate = 5f;           // rad/s
    public float MaxLeanDeg = 52f;
    public float LeanKp = 110f;
    public float LeanKd = 17f;
    public float LowSpeedBalance = 1f;     // assist that keeps the bike up when stopped
    public float TurnInLead = 0.35f;       // 0..1 front steers toward the target lean before the bike gets there
    public float YawStability = 5f;        // 1/s damping of yaw beyond the steering geometry (anti spin-out)
    public float TurnAssist = 0f;          // 1/s (Arcade): yaw follows the lean's turn rate right away (no wrong-way kick)
    public float LeanGripMargin = 0.95f;    // max lean = atan(grip × margin): <1 keeps turns inside the grip limit

    // Rider weight shift / air control
    public float GroundPitchTorque = 220f;
    public float OneWheelPitchDamp = 4f;   // 1/s, pitch-rate damping with only one wheel down (crests, lips, wheelies)
    public float TakeoffAbsorb = 0.75f;    // 0..1 share of the lip "kick" cancelled at takeoff
    public float AirPitchAssist = 0.8f;    // 0 = raw physics, 1 = nose firmly follows the arc (+ stick offset)
    public float AirPitchRangeDeg = 40f;   // full stick back/forward = this much nose up/down vs the arc
    public float AirPitchKp = 18f;
    public float AirPitchKd = 7f;
    public float AirPitchTorque = 120f;    // direct stick torque on top of the assist
    public float AirYawTorque = 120f;
    public float AirRollAssist = 0.35f;    // 0..1 how much the auto-balance works in the air
    public float AirStickOverride = 0f;    // 0..1 how much stick input switches the air assist off (1 = full manual flips)
    public float AirHoldDamp = 0f;         // 1/s pitch damping with the stick released (stops rotation)
    public float AirFlipRateDeg = 0f;      // > 0: full stick = this spin rate (°/s) instead of a raw torque
    public float AirFlipResponse = 5f;     // 1/s how quickly the rider builds up to that rate
    public float AirFlipFinish = 0f;       // 0..1 (Arcade): releasing mid-flip carries the spin round to the landing angle
    public float AirFlipSteerCut = 1f;     // how much stick-forward/back mutes stick-left/right in the air (keeps flips in plane)
    public float WheelReactionScale = 1f;  // rev = nose up, brake = nose down while airborne

    // Tricks / arcade ground control
    public float WheelieAssist = 0f;       // 0 = physics only, 1 = stick pull sets the wheelie angle
    public float WheelieMaxDeg = 65f;      // full pull back
    public float WheelieLoopDeg = 82f;     // past this you loop out and bail
    public float WheelieKp = 40f;
    public float WheelieKd = 16f;
    public float StoppieAssist = 0f;
    public float StoppieMaxDeg = 35f;      // full push forward + front brake
    public float StoppieLoopDeg = 65f;
    public float LandingAbsorb = 0f;       // 0..1 share of pitch/roll spin cancelled on touchdown
    public bool BurnoutEnabled = true;     // throttle + brake while (nearly) stopped = burnout, steer = pivot donut
    public float BurnoutYawTorque = 400f;
    public float BurnoutPush = 0.25f;      // share of rear drive force that reaches the bike during a burnout
    public float FrontWheelInertia = 0.6f;

    // Soil
    public float DriveGrip = 1f;           // × grip for the rear tyre's drive force (side grip unchanged)
    public float MudTraction = 0f;         // 0..1 share of the mud grip loss the tyres skip for drive/brake
    public float SoilDrag = 0.45f;         // rolling resistance from sinking in (× sink / wheel radius)
    public float RutGuide = 1f;            // how strongly rut walls steer the tyre back into the rut

    // Crash
    public bool CrashEnabled = true;
    public float CrashTiltDeg = 70f;
    public float CrashImpulse = 2600f;
    public float CrashResetDelay = 1.6f;

    // ------------------------------------------------------------------ presets

    public static readonly string[] Presets = { "Sim", "Arcade" };
    public int PresetIndex;

    /// <summary>
    /// Sim = the field defaults above (closer to a real 450).
    /// Arcade = open-world-action-game feel: snappy high-grip steering, stick wheelies/stoppies,
    /// manual flips that self-level when released, forgiving landings.
    /// </summary>
    public void ApplyPreset(int index)
    {
        var fresh = new BikeTuning();
        foreach (var f in typeof(BikeTuning).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            if (!f.IsInitOnly) f.SetValue(this, f.GetValue(fresh));
        PresetIndex = index;
        if (Presets[index] != "Arcade") return;

        Inertia = new Vector3(38f, 30f, 14f);
        AngularDamp = 0.8f;
        PeakTorque = 60f;
        DriveGrip = 1.3f;
        MudTraction = 0.5f;
        SoilDrag = 0.3f;
        Grip = 1.85f;
        FrontLatGrip = 1.1f;
        RearLatGrip = 1.0f;
        LeanKp = 190f;
        LeanKd = 24f;
        TurnInLead = 0.6f;
        TurnAssist = 20f;
        MaxLeanDeg = 58f;
        MaxSteerDeg = 36f;
        LeanGripMargin = 1.0f;
        HighSpeedSteerDeg = 10f;
        SteerRate = 8f;
        YawStability = 8f;

        TakeoffAbsorb = 0.85f;
        AirPitchAssist = 0.8f;
        AirStickOverride = 1f;
        AirHoldDamp = 2.5f;
        AirFlipRateDeg = 450f;
        AirFlipResponse = 6f;
        AirFlipFinish = 1f;
        AirPitchTorque = 1100f;
        AirYawTorque = 220f;
        AirRollAssist = 0.6f;

        WheelieAssist = 1f;
        StoppieAssist = 1f;
        LandingAbsorb = 0.7f;
        CrashTiltDeg = 85f;
        CrashImpulse = 4500f;
    }

    public float TotalRatio(int gear) => GearRatios[Mathf.Clamp(gear - 1, 0, GearRatios.Length - 1)] * PrimaryRatio * FinalDrive;

    public float EngineTorque(float rpm)
    {
        // Broad single-hump curve: ~60% at idle, peak at PeakTorqueRpm, ~75% at redline.
        float x = (rpm - PeakTorqueRpm) / PeakTorqueRpm;
        return PeakTorque * Mathf.Clamp(1f - 0.9f * x * x, 0.45f, 1f);
    }

    public void Register(object owner, System.Action onPhysicalChange)
    {
        void F(string n, string label, System.Func<float> g, System.Action<float> s, float min, float max, float step, string help = null, bool physical = false)
            => Dbg.Float("bike." + n, label, g, v => { s(v); if (physical) onPhysicalChange?.Invoke(); }, min, max, step, help, owner, persist: true, category: "Bike tuning");

        Dbg.Enum("bike.preset", "Handling preset", Presets, () => PresetIndex, v => { ApplyPreset(v); onPhysicalChange?.Invoke(); Dbg.Log($"Handling preset: {Presets[v]}"); },
            "Sim = realistic 450, Arcade = snappy open-world-action feel. Resets all bike tuning.", owner, persist: true, category: "Bike");
        F("mass", "Mass (kg)", () => Mass, v => Mass = v, 60, 400, 5, "Bike + rider.", true);
        F("com_height", "CoM height", () => ComHeight, v => ComHeight = v, -0.4f, 0.6f, 0.02f, "Lower = more stable, higher = flickable.", true);
        F("inertia_pitch", "Inertia pitch", () => Inertia.X, v => Inertia.X = v, 5, 150, 1, null, true);
        F("inertia_yaw", "Inertia yaw", () => Inertia.Y, v => Inertia.Y = v, 5, 150, 1, null, true);
        F("inertia_roll", "Inertia roll", () => Inertia.Z, v => Inertia.Z = v, 2, 100, 1, null, true);
        F("angular_damp", "Angular damping", () => AngularDamp, v => AngularDamp = v, 0, 5, 0.05f, null, true);

        F("spring_k", "Spring rate (N/m)", () => SpringK, v => SpringK = v, 2000, 40000, 250);
        F("front_spring_scale", "Front spring scale", () => FrontSpringScale, v => FrontSpringScale = v, 0.3f, 2f, 0.05f);
        F("bump_damping", "Bump damping", () => BumpDamping, v => BumpDamping = v, 0, 6000, 50);
        F("rebound_damping", "Rebound damping", () => ReboundDamping, v => ReboundDamping = v, 0, 6000, 50);
        F("travel", "Travel (m)", () => Travel, v => Travel = v, 0.05f, 0.5f, 0.01f);
        F("susp_rest", "Rest length (m)", () => SuspRest, v => SuspRest = v, 0.1f, 0.8f, 0.01f);
        F("bumpstop_k", "Bump stop rate", () => BumpStopK, v => BumpStopK = v, 10000, 500000, 5000);

        F("grip", "Tyre grip (mu)", () => Grip, v => Grip = v, 0.2f, 3f, 0.05f);
        F("front_lat_grip", "Front lateral grip", () => FrontLatGrip, v => FrontLatGrip = v, 0.2f, 2f, 0.02f);
        F("rear_lat_grip", "Rear lateral grip", () => RearLatGrip, v => RearLatGrip = v, 0.2f, 2f, 0.02f, "Lower = easier powerslides.");
        F("lat_peak_slip_deg", "Peak slip angle", () => LatPeakSlipDeg, v => LatPeakSlipDeg = v, 1, 30, 0.5f);
        F("long_peak_slip", "Peak slip ratio", () => LongPeakSlip, v => LongPeakSlip = v, 0.02f, 0.6f, 0.01f);
        F("tire_force_lift", "Tyre force lift", () => TireForceLift, v => TireForceLift = v, 0, 1, 0.05f, "Raises where tyre forces act (reduces tipping torque).");
        F("tire_force_lift_long", "Drive force lift", () => TireForceLiftLong, v => TireForceLiftLong = v, 0, 1, 0.05f, "Lower = more weight transfer (wheelies, nose dives).");
        F("rolling_resistance", "Rolling resistance", () => RollingResistance, v => RollingResistance = v, 0, 100, 1);
        F("aero_drag", "Aero drag", () => AeroDrag, v => AeroDrag = v, 0, 3, 0.02f);

        F("peak_torque", "Engine torque (Nm)", () => PeakTorque, v => PeakTorque = v, 5, 200, 1);
        F("peak_torque_rpm", "Peak torque rpm", () => PeakTorqueRpm, v => PeakTorqueRpm = v, 2000, 14000, 100);
        F("redline", "Redline rpm", () => Redline, v => Redline = v, 5000, 16000, 100);
        F("clutch_rpm", "Auto clutch rpm", () => ClutchRpm, v => ClutchRpm = v, 1000, 10000, 100);
        F("final_drive", "Final drive", () => FinalDrive, v => FinalDrive = v, 1, 8, 0.05f, "Higher = more acceleration, lower top speed.");
        F("engine_brake", "Engine braking", () => EngineBrake, v => EngineBrake = v, 0, 80, 1);
        F("traction_control", "Traction assist", () => TractionControl, v => TractionControl = v, 0, 1, 0.05f, "0 = full wheelspin, 1 = torque capped at grip.");
        F("wheel_inertia", "Rear wheel inertia", () => WheelInertia, v => WheelInertia = v, 0.2f, 10f, 0.1f);
        F("shift_up_rpm", "Auto upshift rpm", () => ShiftUpRpm, v => ShiftUpRpm = v, 3000, 16000, 100);
        F("shift_down_rpm", "Auto downshift rpm", () => ShiftDownRpm, v => ShiftDownRpm = v, 1000, 12000, 100);
        Dbg.Bool("bike.auto_shift", "Automatic gearbox", () => AutoShift, v => AutoShift = v, "Off = L1/R1 shift (Q/E).", owner, persist: true, category: "Bike tuning");

        F("front_brake_force", "Front brake (N)", () => FrontBrakeForce, v => FrontBrakeForce = v, 0, 8000, 50);
        F("rear_brake_torque", "Rear brake (Nm)", () => RearBrakeTorque, v => RearBrakeTorque = v, 0, 3000, 10);
        F("brake_front_bias", "L2 front bias", () => BrakeFrontBias, v => BrakeFrontBias = v, 0, 1, 0.05f);

        F("max_steer_deg", "Max steer (deg)", () => MaxSteerDeg, v => MaxSteerDeg = v, 5, 60, 1);
        F("high_speed_steer_deg", "Steer at speed (deg)", () => HighSpeedSteerDeg, v => HighSpeedSteerDeg = v, 1, 40, 0.5f);
        F("steer_speed_falloff", "Steer falloff speed", () => SteerSpeedFalloff, v => SteerSpeedFalloff = v, 1, 60, 1);
        F("steer_rate", "Steer rate (rad/s)", () => SteerRate, v => SteerRate = v, 0.5f, 30, 0.5f);
        F("max_lean_deg", "Max lean (deg)", () => MaxLeanDeg, v => MaxLeanDeg = v, 10, 70, 1);
        F("lean_kp", "Lean stiffness", () => LeanKp, v => LeanKp = v, 0, 300, 1);
        F("lean_kd", "Lean damping", () => LeanKd, v => LeanKd = v, 0, 60, 0.5f);
        F("low_speed_balance", "Low speed balance", () => LowSpeedBalance, v => LowSpeedBalance = v, 0, 1, 0.05f);
        F("turn_in_lead", "Turn-in lead", () => TurnInLead, v => TurnInLead = v, 0, 1, 0.05f, "Higher = sharper turn-in.");
        F("turn_assist", "Turn-in assist", () => TurnAssist, v => TurnAssist = v, 0, 40, 0.5f, "Yaw follows the lean's turn rate at once (sharper, no wrong-way kick). 0 = raw physics.");
        F("yaw_stability", "Yaw stability", () => YawStability, v => YawStability = v, 0, 30, 0.5f, "Anti spin-out. Lower for bigger powerslides.");
        F("lean_grip_margin", "Lean grip margin", () => LeanGripMargin, v => LeanGripMargin = v, 0.3f, 1.5f, 0.05f, ">1 lets you lean past the grip limit (front washes out).");

        F("ground_pitch_torque", "Weight shift torque", () => GroundPitchTorque, v => GroundPitchTorque = v, 0, 1500, 10);
        F("one_wheel_pitch_damp", "One-wheel pitch damping", () => OneWheelPitchDamp, v => OneWheelPitchDamp = v, 0, 20, 0.5f, "Soaks up bucking on crests/lips and steadies wheelies.");
        F("takeoff_absorb", "Takeoff absorb", () => TakeoffAbsorb, v => TakeoffAbsorb = v, 0, 1, 0.05f, "Share of the lip kick cancelled when leaving the ground.");
        F("air_pitch_assist", "Air pitch assist", () => AirPitchAssist, v => AirPitchAssist = v, 0, 1, 0.05f, "0 = raw physics, 1 = nose follows the jump arc (stick offsets it).");
        F("air_pitch_range_deg", "Air pitch range (deg)", () => AirPitchRangeDeg, v => AirPitchRangeDeg = v, 0, 90, 1, "Full stick = this much nose up/down relative to the arc.");
        F("air_pitch_kp", "Air pitch stiffness", () => AirPitchKp, v => AirPitchKp = v, 0, 100, 0.5f);
        F("air_pitch_kd", "Air pitch damping", () => AirPitchKd, v => AirPitchKd = v, 0, 40, 0.5f);
        F("air_stick_override", "Air stick override", () => AirStickOverride, v => AirStickOverride = v, 0, 1, 0.05f, "1 = stick fully overrides the assist (flips possible).");
        F("air_flip_rate", "Flip spin rate (deg/s)", () => AirFlipRateDeg, v => AirFlipRateDeg = v, 0, 900, 10, "Full stick spin rate. 0 = raw torque (Sim).");
        F("air_flip_finish", "Finish released flips", () => AirFlipFinish, v => AirFlipFinish = v, 0, 1, 0.05f, "Let go mid-flip and the spin carries round to the landing angle (at this × 80% of the flip rate). 0 = stops where you let go.");
        F("air_flip_steer_cut", "Flip steer lockout", () => AirFlipSteerCut, v => AirFlipSteerCut = v, 0, 2, 0.05f, "Stick forward/back mutes left/right in the air so flips stay straight. 0 = off.");
        F("air_flip_response", "Flip response", () => AirFlipResponse, v => AirFlipResponse = v, 0.5f, 30, 0.25f, "How fast the spin builds (lower = heavier).");
        F("drive_grip", "Drive grip", () => DriveGrip, v => DriveGrip = v, 0.5f, 3, 0.05f, "Rear tyre grip for acceleration (× grip). Side grip is unchanged.");
        F("mud_traction", "Mud traction", () => MudTraction, v => MudTraction = v, 0, 1, 0.05f, "Share of the mud grip loss skipped for drive and braking (sideways stays slippery).");
        F("soil_drag", "Soil drag", () => SoilDrag, v => SoilDrag = v, 0, 3, 0.05f, "Resistance from sinking into soft ground/mud.");
        F("rut_guide", "Rut guidance", () => RutGuide, v => RutGuide = v, 0, 5, 0.1f, "How strongly ruts hold the tyres.");
        F("air_hold_damp", "Air hold damping", () => AirHoldDamp, v => AirHoldDamp = v, 0, 20, 0.25f, "Stops rotation when the stick is released.");
        F("wheelie_assist", "Wheelie assist", () => WheelieAssist, v => WheelieAssist = v, 0, 1, 0.05f, "Pull back = wheelie, the harder you pull the higher.");
        F("wheelie_max_deg", "Wheelie max angle", () => WheelieMaxDeg, v => WheelieMaxDeg = v, 10, 89, 1);
        F("wheelie_loop_deg", "Wheelie loop-out angle", () => WheelieLoopDeg, v => WheelieLoopDeg = v, 30, 120, 1);
        F("wheelie_kp", "Wheelie stiffness", () => WheelieKp, v => WheelieKp = v, 0, 120, 1);
        F("wheelie_kd", "Wheelie damping", () => WheelieKd, v => WheelieKd = v, 0, 40, 0.5f);
        F("stoppie_assist", "Stoppie assist", () => StoppieAssist, v => StoppieAssist = v, 0, 1, 0.05f, "Push forward + brake = stoppie.");
        F("stoppie_max_deg", "Stoppie max angle", () => StoppieMaxDeg, v => StoppieMaxDeg = v, 5, 80, 1);
        F("stoppie_loop_deg", "Stoppie flip angle", () => StoppieLoopDeg, v => StoppieLoopDeg = v, 20, 120, 1);
        F("landing_absorb", "Landing absorb", () => LandingAbsorb, v => LandingAbsorb = v, 0, 1, 0.05f, "Cancels spin on touchdown (forgiving landings).");
        F("burnout_yaw_torque", "Donut pivot torque", () => BurnoutYawTorque, v => BurnoutYawTorque = v, 0, 2000, 10);
        F("burnout_push", "Burnout push", () => BurnoutPush, v => BurnoutPush = v, 0, 1, 0.05f, "Share of the spinning rear tyre's force that shoves the bike (higher = creeps forward).");
        Dbg.Bool("bike.burnout", "Burnouts / donuts", () => BurnoutEnabled, v => BurnoutEnabled = v, "Throttle + brake while stopped; steer to pivot.", owner, persist: true, category: "Bike tuning");
        F("wheel_reaction_scale", "Rev/brake pitch effect", () => WheelReactionScale, v => WheelReactionScale = v, 0, 5, 0.1f, "Revving lifts the nose, braking drops it (airborne).");
        F("air_pitch_torque", "Air pitch torque", () => AirPitchTorque, v => AirPitchTorque = v, 0, 2000, 10);
        F("air_yaw_torque", "Air yaw (whip) torque", () => AirYawTorque, v => AirYawTorque = v, 0, 1500, 10);
        F("air_roll_assist", "Air roll assist", () => AirRollAssist, v => AirRollAssist = v, 0, 1, 0.05f);

        Dbg.Bool("bike.crash", "Crashes enabled", () => CrashEnabled, v => CrashEnabled = v, "Off = god mode (never bail).", owner, persist: true, category: "Bike");
        F("crash_tilt_deg", "Crash tilt (deg)", () => CrashTiltDeg, v => CrashTiltDeg = v, 20, 180, 1);
        F("crash_impulse", "Crash impulse", () => CrashImpulse, v => CrashImpulse = v, 100, 50000, 100);
    }
}
