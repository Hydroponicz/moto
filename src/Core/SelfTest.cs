using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using Moto.Bike;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Core;

/// <summary>
/// Scripted smoke test of the core systems. Run from the console ("selftest.run") or headless:
///   godot --headless --path . -- --selftest --no-cvars
/// Exits with code 0 on success, 1 on failure when started from the command line.
/// </summary>
public partial class SelfTest : Node
{
    public Main Game;
    private readonly List<string> _failures = new();
    private bool _running;

    public override void _Ready()
    {
        Dbg.Action("selftest.run", "Run self test", () => _ = Run(false), "Drives the bike and edits terrain automatically, then reports.", this);
        if (Array.IndexOf(OS.GetCmdlineUserArgs(), "--selftest") >= 0)
            _ = Run(true);
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    private async Task Wait(double seconds) => await ToSignal(GetTree().CreateTimer(seconds, false, true), SceneTreeTimer.SignalName.Timeout);

    private void Check(bool ok, string what)
    {
        if (ok) Dbg.Log($"  PASS  {what}");
        else { Dbg.Error($"  FAIL  {what}"); _failures.Add(what); }
    }

    private static void Trace(DirtBike b) =>
        Dbg.Log($"    t: v={b.SpeedMs * 3.6f:0.0} lean={b.LeanDeg:0.0}/{b.TargetLeanDeg:0.0} steer={Mathf.RadToDeg(b.SteerAngle):0.0} yaw={Mathf.RadToDeg(b.GlobalRotation.Y):0} G{b.Gear} rpm={b.Rpm:0} F[{b.Front.Grounded} {b.Front.Load:0} fy={b.Front.Fy:0}] R[{b.Rear.Grounded} {b.Rear.Load:0} fx={b.Rear.Fx:0} fy={b.Rear.Fy:0} sr={b.Rear.SlipRatio:0.00}]");

    private async Task Run(bool quitAfter)
    {
        if (_running) return;
        _running = true;
        _failures.Clear();
        DirtBike bike = Game.Bike;
        DeformableTerrain terrain = Game.Terrain;
        Dbg.Log("=== SELF TEST ===");

        try
        {
            Game.SetMode(GameMode.Ride);
            bike.PlayerControlled = false;
            bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanFwd = bike.InLeanSide = bike.InRearBrake = 0;
            bike.TeleportTo(new Vector3(18, 0, 55), Basis.Identity); // clear straight, facing -Z
            await Wait(1.5);

            float ground = terrain.HeightAt(bike.GlobalPosition);
            Dbg.Log($"  rest: y={bike.GlobalPosition.Y:0.00} ground={ground:0.00} F={bike.Front.Compression:0.000} R={bike.Rear.Compression:0.000} lean={bike.LeanDeg:0.0}");
            Check(bike.Front.Grounded && bike.Rear.Grounded, "bike rests on both wheels");
            Check(!bike.Crashed, "bike not crashed at rest");
            Check(bike.Front.Compression > 0.02f && bike.Rear.Compression < bike.T.Travel, "suspension sag within travel");
            Check(Mathf.Abs(bike.LeanDeg) < 5f, "bike stays upright when stopped");

            // Straight-line acceleration
            Vector3 start = bike.GlobalPosition;
            bike.InThrottle = 1f;
            await Wait(4.0);
            float speed4 = bike.SpeedMs;
            Dbg.Log($"  after 4s: {speed4 * 3.6f:0.0} km/h, rear load {bike.Rear.Load:0} N, front {bike.Front.Load:0} N");
            Check(speed4 > 10.5f, "accelerates (>38 km/h in 4 s on grass)");
            await Wait(3.0);
            float speed = bike.SpeedMs;
            float dist = (bike.GlobalPosition - start).Length();
            Dbg.Log($"  after 7s full throttle: {speed * 3.6f:0.0} km/h, {dist:0.0} m, gear {bike.Gear}, rpm {bike.Rpm:0}, pitch-up wheelie check F.grounded={bike.Front.Grounded}");
            Check(bike.Gear >= 2, "auto gearbox upshifts");
            Check(!bike.Crashed, "no crash under acceleration");

            // Braking
            bike.InThrottle = 0f; bike.InBrake = 1f;
            await Wait(2.5);
            Dbg.Log($"  after braking: {bike.SpeedMs * 3.6f:0.0} km/h");
            Check(Mathf.Abs(bike.SpeedMs) < 3f, "brakes to (near) stop");
            bike.InBrake = 0f;

            // Turn: steer right at speed, expect lean right and yaw right.
            bike.TeleportTo(new Vector3(-60, 0, 60), Basis.FromEuler(new Vector3(0, Mathf.Pi * 0.5f, 0)));
            await Wait(1.0);
            bike.InThrottle = 0.6f;
            for (int i = 0; i < 8; i++) { await Wait(0.25); Trace(bike); }
            float yaw0 = bike.GlobalRotation.Y;
            bike.InSteer = 0.5f; bike.InLeanSide = 0.5f;
            for (int i = 0; i < 6; i++) { await Wait(0.25); Trace(bike); }
            float yawDelta = Mathf.AngleDifference(yaw0, bike.GlobalRotation.Y);
            Dbg.Log($"  turning: speed {bike.SpeedMs * 3.6f:0.0} km/h lean {bike.LeanDeg:0.0}° (target {bike.TargetLeanDeg:0.0}°) yaw change {Mathf.RadToDeg(yawDelta):0}°");
            Check(bike.LeanDeg > 3f, "leans into a right turn");
            Check(yawDelta < -0.2f, "yaws right when steering right");
            Check(!bike.Crashed, "no crash while turning");
            bike.InSteer = bike.InLeanSide = 0; bike.InThrottle = 0; bike.InBrake = 1;
            await Wait(1.5);
            bike.InBrake = 0;

            // Terrain: dig then dump the same amount; total volume should match.
            Vector3 p = new(60, 0, -40);
            double v0 = terrain.Data.TotalVolume();
            float dug = 0;
            for (int i = 0; i < 60; i++) dug += terrain.Dig(p, 3f, 1f, 1f / 60f);
            double v1 = terrain.Data.TotalVolume();
            Dbg.Log($"  dug {dug:0.000} m³, volume delta {v0 - v1:0.000} m³");
            Check(dug > 0.5f && Math.Abs((v0 - v1) - dug) < 0.01 * dug + 1e-3, "dig volume accounting");
            float dumped = 0;
            for (int i = 0; i < 200 && dumped < dug - 1e-4f; i++) dumped += terrain.Dump(p, 3f, 1f, 1f / 60f, dug - dumped);
            await Wait(1.0); // let it slump
            double v2 = terrain.Data.TotalVolume();
            Dbg.Log($"  dumped {dumped:0.000} m³, net volume change {v2 - v0:0.0000} m³");
            Check(Math.Abs(dumped - dug) < 1e-3, "dump consumes exactly the stockpile");
            Check(Math.Abs(v2 - v0) < 0.01 * dug + 1e-3, "slumping conserves volume");

            // Build mode: a held dump builds height until the stockpile runs out, then says so.
            {
                var build = Game.Build;
                float stock0 = build.Stockpile; bool inf0 = build.InfiniteDirt;
                Game.SetMode(GameMode.Build);
                build.Cursor = terrain.Snap(new Vector3(60, 0, 20));
                float h0 = terrain.HeightAt(build.Cursor);
                build.InfiniteDirt = false;
                build.Stockpile = 60f;
                Dbg.Execute("build.hold dump 12");
                bool warned = false;
                for (int i = 0; i < 110; i++) { await Wait(0.1); warned |= build.StockWarning != ""; }
                float pile = terrain.HeightAt(build.Cursor) - h0;
                Dbg.Log($"  build pile: {pile:0.00} m from 60 m³, stockpile now {build.Stockpile:0.0} m³, warned={warned}");
                Check(pile > 1.5f && build.Stockpile < 0.01f, "held dump piles up the stockpile");
                Check(warned, "build mode warns when the stockpile runs out");
                build.Stockpile = stock0; build.InfiniteDirt = inf0;
                Game.SetMode(GameMode.Ride);
                bike.PlayerControlled = false;
                bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanFwd = bike.InLeanSide = bike.InRearBrake = 0;
            }

            // Ride over a stamped kicker -> should get airborne
            bike.TeleportTo(new Vector3(40, 0, 20), Basis.Identity);   // facing -Z
            await Wait(0.5);
            Dbg.Execute("terrain.stamp kicker 1.2");                  // 6 m ahead of the bike
            bike.TeleportTo(new Vector3(40, 0, 55), Basis.Identity);
            await Wait(1.0);
            bike.InThrottle = 1f;
            float maxAir = 0;
            float lipSpeed = 0;
            for (int i = 0; i < 160; i++)
            {
                await Wait(0.05);
                if (bike.AirTime > maxAir) { maxAir = bike.AirTime; if (lipSpeed == 0) lipSpeed = bike.SpeedMs; }
            }
            Dbg.Log($"  kicker: takeoff speed {lipSpeed * 3.6f:0} km/h, ended at z={bike.GlobalPosition.Z:0}");
            bike.InThrottle = 0;
            Dbg.Log($"  max air time on kicker run: {maxAir:0.00}s, crashed={bike.Crashed}");
            Check(maxAir > 0.3f, "gets airborne off a kicker");

            // Starter roller + tabletop at full throttle with hands off: nose must follow the arc,
            // no tumbling (regression for the "front dives after a jump" report).
            // 80% throttle: at full throttle the Arcade preset overshoots the first landing and cases
            // the tabletop face, which tests the track layout rather than the air assist.
            bike.TeleportTo(new Vector3(0, 0, 4), Basis.Identity);
            await Wait(1.0);
            bike.InThrottle = 0.8f;
            float worstPitchErr = 0, airSeen = 0;
            for (int i = 0; i < 140; i++)
            {
                await Wait(0.05);
                if (bike.AirTime > 0.15f) { worstPitchErr = Mathf.Max(worstPitchErr, Mathf.Abs(bike.PitchDeg - bike.VelPitchDeg)); airSeen = Mathf.Max(airSeen, bike.AirTime); }
                if (bike.GlobalPosition.Z < -58f) break;
            }
            bike.InThrottle = 0;
            Dbg.Log($"  starter jumps: max air {airSeen:0.00}s, worst |pitch - travel| {worstPitchErr:0}°, crashed={bike.Crashed}");
            Check(airSeen > 0.5f, "jumps the starter roller/tabletop");
            Check(worstPitchErr < 20f, "hands-off jump keeps the nose on the arc (<20°)");
            Check(!bike.Crashed, "no crash on starter jumps");

            // Full lock at ~35 km/h: must turn hard without spinning out.
            bike.TeleportTo(new Vector3(-60, 0, 60), Basis.FromEuler(new Vector3(0, Mathf.Pi * 0.5f, 0)));
            await Wait(1.0);
            bike.InThrottle = 0.45f;
            await Wait(2.5);
            bike.InSteer = bike.InLeanSide = 1f;
            float minSpeed = 99, yawSum = 0; int n = 0; float worstGap = 0;
            for (int i = 0; i < 40; i++)
            {
                await Wait(0.05);
                if (i >= 10) { minSpeed = Mathf.Min(minSpeed, bike.SpeedMs); yawSum += bike.YawRateDeg; n++; }
                if (i >= 10) worstGap = Mathf.Max(worstGap, Mathf.Max(Mathf.Abs(bike.Visual.TyreGap(true)), Mathf.Abs(bike.Visual.TyreGap(false))));
            }
            bike.InSteer = bike.InLeanSide = 0; bike.InThrottle = 0;
            Dbg.Log($"  full lock: avg yaw {yawSum / n:0}°/s, min speed {minSpeed * 3.6f:0} km/h, lean {bike.LeanDeg:0}°");
            Check(yawSum / n > 45f, "full-lock turn yaws > 45°/s at ~35 km/h");
            Dbg.Log($"  leaned tyres: worst gap to ground {worstGap * 100f:0.0} cm, drawn bike lowered {bike.Visual.WheelDrop * 100f:0.0} cm");
            Check(worstGap < 0.03f, "drawn tyres touch the ground when leaned");
            Check(minSpeed > 4f, "full-lock turn doesn't spin out");

            // Arcade tricks (only checked when the assists are on, i.e. the Arcade preset).
            if (bike.T.WheelieAssist > 0f)
            {
                // Wheelie: roll, then pull back + throttle -> front up and held, no loop-out.
                bike.TeleportTo(new Vector3(18, 0, 55), Basis.Identity);
                await Wait(1.0);
                bike.InThrottle = 0.5f;
                await Wait(1.2);
                bike.InThrottle = 1f; bike.InLeanFwd = -1f;
                float maxWheelie = 0, wheelieTime = 0;
                for (int i = 0; i < 40; i++)
                {
                    await Wait(0.05);
                    if (bike.Trick == "wheelie") { wheelieTime += 0.05f; maxWheelie = Mathf.Max(maxWheelie, bike.TrickAngleDeg); }
                }
                bike.InLeanFwd = 0; bike.InThrottle = 0;
                Dbg.Log($"  wheelie: {wheelieTime:0.0}s up, max {maxWheelie:0}°, crashed={bike.Crashed}");
                Check(wheelieTime > 1f && maxWheelie > 25f, "pull back + throttle holds a wheelie");
                Check(!bike.Crashed, "wheelie doesn't loop out at full pull");
            }

            if (bike.T.StoppieAssist > 0f)
            {
                // Stoppie: at ~45 km/h push forward + full brake -> rear up, held straight, no flip.
                bike.TeleportTo(new Vector3(18, 0, 55), Basis.Identity);
                await Wait(1.0);
                bike.InThrottle = 0.6f;
                await Wait(3.0);
                float stoppieYaw0 = bike.GlobalRotation.Y;
                bike.InThrottle = 0f; bike.InBrake = 1f; bike.InRearBrake = 0f; bike.InLeanFwd = 1f;
                float maxStoppie = 0;
                for (int i = 0; i < 50; i++)
                {
                    await Wait(0.05);
                    if (bike.Trick == "stoppie") maxStoppie = Mathf.Max(maxStoppie, bike.TrickAngleDeg);
                }
                float yawChange = Mathf.RadToDeg(Mathf.Abs(Mathf.AngleDifference(stoppieYaw0, bike.GlobalRotation.Y)));
                bike.InBrake = 0f; bike.InLeanFwd = 0f;
                Dbg.Log($"  stoppie: max {maxStoppie:0}°, heading change {yawChange:0}°, crashed={bike.Crashed}");
                Check(maxStoppie > 15f, "push forward + brake lifts the rear (stoppie)");
                Check(yawChange < 25f && !bike.Crashed, "stoppie stays straight without flipping");
            }

            if (bike.T.BurnoutEnabled)
            {
                // Donut: throttle + brake + full steer from a stop pivots on the front wheel.
                bike.TeleportTo(new Vector3(-60, 0, 60), Basis.Identity);
                await Wait(1.0);
                Vector3 donutStart = bike.GlobalPosition;
                bike.InThrottle = 1f; bike.InBrake = 1f; bike.InSteer = bike.InLeanSide = 1f;
                float yawTotal = 0, burnoutTime = 0;
                for (int i = 0; i < 50; i++)
                {
                    await Wait(0.05);
                    yawTotal += bike.YawRateDeg * 0.05f;
                    if (bike.Burnout) burnoutTime += 0.05f;
                }
                bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanSide = 0;
                float moved = (bike.GlobalPosition - donutStart).Length();
                Dbg.Log($"  donut: rotated {yawTotal:0}° in 2.5 s, moved {moved:0.0} m, burnout {burnoutTime:0.0}s, crashed={bike.Crashed}");
                Check(burnoutTime > 2f && Mathf.Abs(yawTotal) > 90f, "throttle + brake + steer spins a donut");
                Check(moved < 3f && !bike.Crashed, "donut stays in place without crashing");
            }

            if (bike.T.AirStickOverride > 0.5f)
            {
                // Manual backflip: launch, hold the stick back for one full turn, then let go.
                // Regression: past vertical the level frame used to flip and roll the bike sideways.
                bike.TeleportTo(new Vector3(18, 0, 55), Basis.Identity);
                await Wait(1.0);
                bike.InThrottle = 0.5f;
                await Wait(1.5);
                bike.InThrottle = 0f;
                float yawFlip0 = bike.GlobalRotation.Y;
                Dbg.Execute("bike.launch");
                await Wait(0.05);
                bike.ApplyCentralImpulse(Vector3.Up * bike.Mass * 2.5f); // a bit more air than a test launch
                float rotated = 0, worstLean = 0, lastPitch = bike.PitchDeg;
                for (int i = 0; i < 60; i++)
                {
                    await Wait(0.02);
                    // Count real rotation from the pitch angle (frame times vary, so rate × 0.02 drifts).
                    rotated += Mathf.RadToDeg(Mathf.AngleDifference(Mathf.DegToRad(lastPitch), Mathf.DegToRad(bike.PitchDeg)));
                    lastPitch = bike.PitchDeg;
                    if (!bike.Grounded)
                    {
                        bike.InLeanFwd = rotated < 330f ? -1f : 0f;
                        worstLean = Mathf.Max(worstLean, Mathf.Abs(bike.LeanDeg));
                    }
                    else if (i > 5) break;
                }
                bike.InLeanFwd = 0;
                // Heading measured right side up (after the flip), so Euler wrap while inverted doesn't matter.
                float flipYaw = Mathf.RadToDeg(Mathf.Abs(Mathf.AngleDifference(yawFlip0, bike.GlobalRotation.Y)));
                Dbg.Log($"  manual flip: rotated {rotated:0}° nose-up, worst lean {worstLean:0}°, heading change {flipYaw:0}°, crashed={bike.Crashed}");
                Check(rotated > 300f, "stick back in the air completes a backflip");
                Check(worstLean < 25f && flipYaw < 25f, "backflip stays in plane (no sideways roll or twist)");
                bike.ResetToSafe();
                await Wait(1.0);
            }

            // Tyre deformation: ride through the starter mud pit (centre -38, 42), then a burnout in it.
            if (terrain.DeformEnabled)
            {
                // Same run on firm ground first, for the speed comparison.
                bike.TeleportTo(new Vector3(-20, 0, 52), Basis.Identity);
                await Wait(1.0);
                bike.InThrottle = 0.5f;
                await Wait(2.5);
                float firmSpeed = bike.SpeedMs;
                bike.Spray.Evaluate();
                float firmRoost = bike.Spray.RearRoost, firmSplash = bike.Spray.RearSplash + bike.Spray.FrontSplash, firmDust = bike.Spray.RearDust;
                bike.InThrottle = 0f; bike.InBrake = 1f;
                await Wait(1.5);
                bike.InBrake = 0f;

                double vol0 = terrain.Data.TotalVolume();
                bike.TeleportTo(new Vector3(-38, 0, 52), Basis.Identity);
                await Wait(1.0);
                bike.InThrottle = 0.5f;
                float maxSink = 0, maxMud = 0;
                float mudSplash = 0f;
                for (int i = 0; i < 50; i++)
                {
                    await Wait(0.05);
                    maxSink = Mathf.Max(maxSink, bike.Rear.Sink);
                    maxMud = Mathf.Max(maxMud, bike.Rear.Mud);
                    bike.Spray.Evaluate();
                    mudSplash = Mathf.Max(mudSplash, bike.Spray.FrontSplash);
                }
                float mudSpeed = bike.SpeedMs;
                float rutAfterRide = terrain.DeepestRut();
                // Burnout in the mud: spinning digs.
                bike.InThrottle = 0f; bike.InBrake = 1f;
                await Wait(1.5);
                bike.InThrottle = 1f;
                bike.Spray.ResetClodStats();
                int maxClods = 0, maxLanded = 0;
                float burnRoost = 0f;
                for (int i = 0; i < 40; i++)
                {
                    await Wait(0.05);
                    bike.Spray.Evaluate();
                    burnRoost = Mathf.Max(burnRoost, bike.Spray.RearRoost);
                    maxClods = Math.Max(maxClods, bike.Spray.ClodCount);
                    maxLanded = Math.Max(maxLanded, bike.Spray.LandedClods);
                }
                bike.InThrottle = 0f; bike.InBrake = 0f;
                await Wait(0.5);
                double vol1 = terrain.Data.TotalVolume();
                float rutAfterBurnout = terrain.DeepestRut();
                Dbg.Log($"  mud: firm {firmSpeed * 3.6f:0} km/h vs mud {mudSpeed * 3.6f:0} km/h, max sink {maxSink * 100:0.0} cm, mud {maxMud:0.00}, " +
                        $"deepest rut {rutAfterRide * 100:0.0} cm → {rutAfterBurnout * 100:0.0} cm after burnout, volume change {(vol1 - vol0) * 1000:0.000} L, crashed={bike.Crashed}");
                Check(maxMud > 0.5f && rutAfterRide > 0.04f, "riding through mud leaves ruts");
                Check(mudSpeed < firmSpeed * 0.9f, "mud slows the bike down");
                Check(rutAfterBurnout > rutAfterRide + 0.02f, "wheelspin digs deeper");
                Check(Math.Abs(vol1 - vol0) < 1e-3, "tyre deformation conserves soil volume");

                // Spray and surface look.
                float puddle = terrain.MaxPuddle();
                Dbg.Log($"  spray: firm roost {firmRoost:0.00} splash {firmSplash:0.00} dust {firmDust:0.00}; mud splash {mudSplash:0.00}; burnout roost {burnRoost:0.00}; " +
                        $"bike mud coat {bike.Spray.MudCoatForTest:0.00}; max puddle {puddle:0.00}; surface {terrain.SurfaceMaterial?.GetType().Name}");
                Check(firmRoost < 0.15f && firmSplash < 0.05f, "no roost or splash when cruising on firm dry ground");
                Check(firmDust > 0.05f, "dry dirt raises dust");
                Check(mudSplash > 0.3f, "riding through mud splashes");
                Check(burnRoost > 0.6f, "wheelspin in mud throws roost");
                Check(bike.Spray.MudCoatForTest > 0.02f, "mud builds up on the bike");
                Check(puddle > 0.3f, "muddy ruts hold puddles");
                Dbg.Log($"  clods: {maxClods} alive, {maxLanded} landed, worst {bike.Spray.WorstClodBelowGround * 100f:0.00} cm below ground");
                Check(maxClods > 30 && maxLanded > 5, "roost throws clods that land");
                Check(bike.Spray.WorstClodBelowGround < 0.01f, "clods never sink into the ground");
                Check(!terrain.ShaderEnabled || terrain.SurfaceMaterial is ShaderMaterial, "terrain uses the mud shader");

                // Digging through ruts bakes them into the terrain without losing volume.
                double vRut0 = terrain.Data.TotalVolume();
                float dug2 = terrain.Dig(new Vector3(-38, 0, 42), 1.5f, 0.5f, 0.2f);
                double vRut1 = terrain.Data.TotalVolume();
                Check(Math.Abs((vRut0 - vRut1) - dug2) < 0.01 * dug2 + 1e-3, "dig through ruts: volume accounting");

                // Ruts on a berm face steeper than the soil's repose angle stay rut-shaped:
                // the steep base slope must not drive rut slumping downhill.
                var (rutSlopeDeep, rutSlopeHigh, rutSlopeVol) = TerrainStamps.RutFace(terrain, new Transform3D(Basis.Identity, new Vector3(88, 0, 102)), 55f, restore: true);
                Dbg.Log($"  ruts on a 55° muddy face: deepest {rutSlopeDeep * 100:0.0} cm, highest berm {rutSlopeHigh * 100:0.0} cm, volume change {rutSlopeVol * 1000:0.000} L");
                Check(rutSlopeDeep > 0.03f && rutSlopeDeep < terrain.RutMaxMud + 0.02f && rutSlopeHigh < terrain.RutMaxMud,
                      "ruts on a steep berm stay rut-shaped");
                Check(Math.Abs(rutSlopeVol) < 1e-3, "ruts on a steep berm conserve volume");
                Check(terrain.PuddleAt(1f, -0.1f, Mathf.Cos(Mathf.DegToRad(55f))) == 0f && terrain.PuddleAt(1f, -0.1f, 1f) > 0.99f,
                      "water pools in flat ruts but runs off steep faces");
                bike.ResetToSafe();
                await Wait(1.0);
            }

            // Console smoke
            float grip0 = bike.T.Grip;
            Dbg.Execute("bike.grip 1.1; bike.grip; cvars.diff bike.");
            Check(Mathf.IsEqualApprox(bike.T.Grip, 1.1f), "cvar set via console");
            // Reset goes back to the registered default (Arcade); restore the tested preset's value after.
            Dbg.Execute("cvars.reset bike.grip");
            Check(bike.T.Grip != 1.1f, "cvar reset via console");
            Dbg.Execute($"bike.grip {grip0.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        catch (Exception e)
        {
            _failures.Add("exception: " + e);
            Dbg.Error(e.ToString());
        }

        bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanSide = 0;
        bike.PlayerControlled = true;
        Dbg.Log(_failures.Count == 0 ? "=== SELF TEST PASSED ===" : $"=== SELF TEST FAILED ({_failures.Count}) ===\n  " + string.Join("\n  ", _failures));
        _running = false;
        if (quitAfter) GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
