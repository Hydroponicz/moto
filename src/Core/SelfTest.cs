using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using Moto.Bike;
using Moto.Build;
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
        Dbg.Action("selftest.machines", "Run machine tests only", () => _ = RunMachines(false), "Excavator, bulldozer, track marks and getting in and out.", this);
        if (Array.IndexOf(OS.GetCmdlineUserArgs(), "--selftest") >= 0)
            _ = Run(true);
        else if (Array.IndexOf(OS.GetCmdlineUserArgs(), "--selftest-machines") >= 0)
            _ = RunMachines(true);
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    private async Task Wait(double seconds) => await ToSignal(GetTree().CreateTimer(seconds, false, true), SceneTreeTimer.SignalName.Timeout);

    /// <summary>Drive, dig, dump, level and tamp with the excavator through its console commands.</summary>
    private async Task ExcavatorTests(DeformableTerrain terrain)
    {
        var ex = Game.Excavator;
        var build = Game.Build;
        float stock0 = build.Stockpile; bool inf0 = build.InfiniteDirt, use0 = ex.UseStockpile;
        build.InfiniteDirt = false;
        build.Stockpile = 100f;
        ex.UseStockpile = true;
        ex.Load = 0f;
        // Dirt in the excavator = bucket + stockpile; with the terrain it must always add up.
        double Soil() => terrain.Data.TotalVolume() + ex.Load + build.Stockpile;

        // Drive on flat ground, facing -Z.
        ex.Teleport(new Vector3(60, 0, -50), 0f);
        await Wait(0.5);
        Vector3 p0 = ex.GlobalPosition;
        Dbg.Execute("excavator.input 1 0");
        await Wait(3.0);
        float driveSpeed = ex.SpeedMs;
        Dbg.Execute("excavator.input 0 0.6");
        await Wait(1.5);
        Dbg.Execute("excavator.input 0 0");
        await Wait(1.0);
        float moved = (ex.GlobalPosition - p0).Length();
        float turned = Mathf.RadToDeg(Mathf.Abs(Mathf.AngleDifference(0f, ex.Yaw)));
        float contact = ex.TrackContact();
        Dbg.Log($"  excavator: {driveSpeed * 3.6f:0.0} km/h, moved {moved:0.0} m, turned {turned:0}°, track contact {contact * 100:0.0} cm");
        Check(moved > 7f && turned > 30f, "excavator drives and turns on its tracks");
        Check(Mathf.Abs(contact) < 0.04f, "excavator tracks rest on the ground");

        // The arm puts the bucket where it's aimed.
        ex.Teleport(new Vector3(60, 0, -50), 0f);
        Dbg.Execute("excavator.aim 5 0 0");
        await Wait(1.5);
        var cab = ex.GlobalTransform;
        Vector3 rel = ex.WorkPoint - cab.Origin;
        float reachGot = new Vector2(rel.X, rel.Z).Length();
        float heightGot = ex.WorkPoint.Y - terrain.HeightAt(ex.WorkPoint);
        Dbg.Execute("excavator.aim 7.6 0 5");      // out of reach: the arm stretches as far as it can
        await Wait(1.5);
        bool finite = float.IsFinite(ex.WorkPoint.X) && float.IsFinite(ex.WorkPoint.Y) && float.IsFinite(ex.BoomAngle);
        Dbg.Log($"  arm: aimed 5 m out at {ex.Clearance:0.0} m up, got {reachGot:0.00} m out (incl. 0.3 m offset) at {heightGot:0.00} m; stretched off-target {ex.ArmError:0.00} m");
        Check(Mathf.Abs(reachGot - new Vector2(0.3f, 5f).Length()) < 0.15f && Mathf.Abs(heightGot - ex.Clearance) < 0.1f, "the arm puts the bucket where it's aimed");
        Check(finite && ex.ArmError > 0.1f, "out-of-reach aims stretch the arm without breaking it");

        // Hold R2: scoop after scoop, deeper each time, soil conserved.
        Dbg.Execute("excavator.aim 5 0 0");
        await Wait(1.5);
        Vector3 aim = ex.WorkPoint;
        float g0 = terrain.HeightAt(aim);
        double s0 = Soil();
        float stockBefore = build.Stockpile;
        Dbg.Execute("excavator.hold dig 6");
        bool sawBucketFull = false;
        for (int i = 0; i < 70; i++) { await Wait(0.1); sawBucketFull |= ex.Load > ex.BucketCapacity - 0.01f; }
        float holeDepth = 0f;
        for (float back = 0f; back <= 1f; back += 0.25f)
            holeDepth = Mathf.Max(holeDepth, g0 - terrain.HeightAt(aim + new Vector3(0, 0, back)));
        double s1 = Soil();
        float dug = ex.Load + build.Stockpile - stockBefore;
        Dbg.Log($"  dig 6 s: {dug:0.00} m³ (bucket {ex.Load:0.00}, stockpile +{build.Stockpile - stockBefore:0.00}), hole {holeDepth:0.00} m deep, soil change {(s1 - s0) * 1000:0.0} L");
        Check(dug > 4f && sawBucketFull && build.Stockpile > stockBefore, "holding R2 keeps scooping and overflows into the stockpile");
        Check(holeDepth > 0.7f, "repeated scoops dig deeper");
        Check(Math.Abs(s1 - s0) < 0.002 * Math.Max(1.0, dug), "excavator digging conserves soil");

        // Swing 90° and dump: pours the bucket, then keeps going from the stockpile.
        Dbg.Execute("excavator.aim 5.5 90 0");
        await Wait(2.0);
        Vector3 pileAt = ex.WorkPoint;
        float base0 = terrain.HeightAt(pileAt);
        s0 = Soil();
        Dbg.Execute("excavator.hold dump 5");
        await Wait(6.0);
        float pile = terrain.HeightAt(pileAt) - base0;
        s1 = Soil();
        Dbg.Log($"  dump 5 s: pile {pile:0.00} m, bucket {ex.Load:0.00} m³, dumped {ex.TotalDumped:0.0} m³ total, soil change {(s1 - s0) * 1000:0.0} L, bucket rode at {ex.WorkPoint.Y - terrain.HeightAt(ex.WorkPoint):0.00} m over the pile");
        Check(pile > 1f && ex.Load < 0.01f, "dumping empties the bucket, then pours from the stockpile");
        Check(ex.WorkPoint.Y > terrain.HeightAt(ex.WorkPoint) + 0.2f, "the bucket rides up over the growing pile");
        Check(Math.Abs(s1 - s0) < 0.01, "excavator dumping conserves soil");

        // Level from the ground beside the pile across it: the pile gets cut down to that height.
        Dbg.Execute("excavator.aim 3.6 90 0");
        await Wait(1.5);
        Dbg.Execute("excavator.hold level 6");
        await Wait(0.3);
        float levelY = ex.LevelHeight;
        Dbg.Execute("excavator.aim 5.5 90 0");
        await Wait(6.0);
        float pileAfter = terrain.HeightAt(pileAt) - levelY;
        double s2 = Soil();
        Dbg.Log($"  level: pile top {pile:0.00} m → {pileAfter:0.00} m above the level height, soil change {(s2 - s1) * 1000:0.0} L");
        Check(pileAfter < pile * 0.5f, "levelling cuts a pile down to the starting height");
        Check(Math.Abs(s2 - s1) < 0.01, "levelling conserves soil");

        // Tamp freshly levelled (loose) dirt.
        float c0 = terrain.Data.SampleLayer(terrain.Data.Compaction, ex.WorkPoint);
        Dbg.Execute("excavator.hold tamp 2.5");
        await Wait(3.0);
        float c1 = terrain.Data.SampleLayer(terrain.Data.Compaction, ex.WorkPoint);
        Dbg.Log($"  tamp: compaction {c0:0.00} → {c1:0.00}");
        Check(c1 > c0 + 0.2f, "tamping packs the dirt");

        // Realistic mode: only what fits in the bucket.
        ex.UseStockpile = false;
        Dbg.Execute("excavator.aim 5 0 0");
        await Wait(1.5);
        ex.Load = 0f;
        float stockNow = build.Stockpile;
        Dbg.Execute("excavator.hold dig 5");
        bool warned = false;
        for (int i = 0; i < 55; i++) { await Wait(0.1); warned |= build.StockWarning != ""; }
        Dbg.Log($"  bucket-only mode: load {ex.Load:0.00} / {ex.BucketCapacity:0.0} m³, stockpile change {build.Stockpile - stockNow:0.00}, warned={warned}");
        Check(ex.Load <= ex.BucketCapacity + 1e-3f && ex.Load > ex.BucketCapacity * 0.9f && Mathf.Abs(build.Stockpile - stockNow) < 1e-3f && warned,
              "without the stockpile assist the bucket fills up and says so");
        ex.UseStockpile = true;

        // Climb limit: a 40° wall stops the tracks, a 20° ramp doesn't.
        foreach (float deg in new[] { 40f, 20f })
        {
            var d = terrain.Data;
            var ga = d.ToGrid(new Vector3(52, 0, -86)); var gb = d.ToGrid(new Vector3(68, 0, -68));
            int x0 = (int)ga.X, z0 = (int)ga.Y, x1 = (int)gb.X + 1, z1 = (int)gb.Y + 1;
            terrain.BakeDetail(x0, z0, x1, z1);
            var save = new float[(x1 - x0 + 1) * (z1 - z0 + 1)];
            float floor = terrain.HeightAt(new Vector3(60, 0, -66));
            for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                int i = d.Index(x, z);
                save[(z - z0) * (x1 - x0 + 1) + (x - x0)] = d.Height[i];
                float wz = d.VertexWorld(x, z).Z;
                d.Height[i] = floor + Mathf.Clamp(-72f - wz, 0f, 8f) * Mathf.Tan(Mathf.DegToRad(deg));
            }
            terrain.MarkDirty(x0 - 1, z0 - 1, x1 + 1, z1 + 1, true);
            ex.Teleport(new Vector3(60, 0, -64), 0f);
            Dbg.Execute("excavator.aim 4 180 2");   // arm over the back, out of the way
            Dbg.Execute("excavator.input 1 0");
            bool blocked = false;
            for (int i = 0; i < 40; i++) { await Wait(0.1); blocked |= ex.ClimbBlocked; }
            Dbg.Execute("excavator.input 0 0");
            float exZ = ex.GlobalPosition.Z, climb = ex.GlobalPosition.Y - floor;
            Dbg.Log($"  {deg:0}° slope: excavator at z {exZ:0.0}, {climb:0.00} m up, pitch {ex.PitchDeg:0}°, blocked={blocked}");
            if (deg > ex.ClimbLimitDeg) Check(blocked && climb < 1f, "tracks won't climb a slope steeper than the climb limit");
            else Check(!blocked && climb > 1.5f, "tracks climb a moderate slope");
            for (int zz = z0; zz <= z1; zz++)
            for (int x = x0; x <= x1; x++)
                d.Height[d.Index(x, zz)] = save[(zz - z0) * (x1 - x0 + 1) + (x - x0)];
            terrain.MarkDirty(x0 - 1, z0 - 1, x1 + 1, z1 + 1, true);
        }

        Dbg.Execute("excavator.player_control");
        Dbg.Execute("excavator.aim 5 0 0");
        ex.Load = 0f;
        ex.UseStockpile = use0;
        build.Stockpile = stock0; build.InfiniteDirt = inf0;
        ex.Teleport(Main.ExcavatorHome, 0f);
    }

    /// <summary>Track marks, pushing a pile, an R2 cut and grade lock, in a flat loose yard that's restored afterwards.</summary>
    private async Task DozerTests(DeformableTerrain terrain)
    {
        var dz = Game.Dozer;
        var build = Game.Build;
        var d = terrain.Data;
        float stock0 = build.Stockpile; bool inf0 = build.InfiniteDirt;
        build.InfiniteDirt = false;
        build.Stockpile = 100f;

        // Flat, freshly worked (loose, bare, dry) yard.
        var ga = d.ToGrid(new Vector3(74, 0, -64)); var gb = d.ToGrid(new Vector3(120, 0, 8));
        int x0 = (int)ga.X, z0 = (int)ga.Y, x1 = (int)gb.X + 1, z1 = (int)gb.Y + 1, w = x1 - x0 + 1;
        terrain.BakeDetail(x0, z0, x1, z1);
        int n = w * (z1 - z0 + 1);
        var sh = new float[n]; var sc = new byte[n]; var sg = new byte[n]; var sm = new byte[n];
        float yard = terrain.HeightAt(new Vector3(97, 0, -28));
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            int i = d.Index(x, z), k = (z - z0) * w + (x - x0);
            sh[k] = d.Height[i]; sc[k] = d.Compaction[i]; sg[k] = d.Grass[i]; sm[k] = d.Moisture[i];
            d.Height[i] = yard; d.Compaction[i] = terrain.FreshCompaction; d.Grass[i] = 0; d.Moisture[i] = 0;
        }
        terrain.MarkDirty(x0 - 1, z0 - 1, x1 + 1, z1 + 1, true);
        double Soil() => d.TotalVolume() + build.Stockpile;
        void Pile(Vector3 at, float m3, float radius)
        {
            for (float used = 0f; used < m3 - 1e-3f;)
            {
                float u = terrain.Dump(at, radius, 2f, 0.1f, m3 - used);
                if (u <= 0f) break;
                build.AddStock(-u);
                used += u;
            }
        }

        // 1. Track marks: drive 8 m over loose dirt with the blade up.
        dz.BladeHeight = 1.2f; dz.TiltDeg = 0f; dz.GradeLock = false;
        dz.Teleport(new Vector3(82, 0, 0), 0f);
        await Wait(1.5);
        double v0 = d.TotalVolume();
        int presses0 = dz.TrackPresses;
        Dbg.Execute("dozer.input 1 0");
        await Wait(3.5);
        Dbg.Execute("dozer.input 0 0");
        await Wait(1.0);
        double v1 = d.TotalVolume();
        float deepest = 0f, shallowest = 1f, berm = 0f;
        for (float z = -2f; z >= -7f; z -= 0.05f)
        {
            float depth = yard - terrain.HeightAt(new Vector3(81f, 0, z));        // left track centre
            deepest = Mathf.Max(deepest, depth);
            shallowest = Mathf.Min(shallowest, depth);
            berm = Mathf.Max(berm, terrain.HeightAt(new Vector3(81f - 0.3f - 0.12f, 0, z)) - yard);
        }
        Dbg.Log($"  dozer tracks: {dz.TrackPresses - presses0} presses, mark {shallowest * 100:0.0}–{deepest * 100:0.0} cm deep (grousers), berm {berm * 100:0.0} cm, soil change {(v1 - v0) * 1000:0.000} L");
        Check(deepest > 0.03f && deepest < 0.15f, "machine tracks press marks into loose dirt");
        Check(deepest - shallowest > 0.008f, "grouser bars show in the track marks");
        Check(berm > 0.004f, "soil squeezed out by the tracks piles up beside them");
        Check(Math.Abs(v1 - v0) < 0.002, "track marks conserve soil");

        // 2. Push an 8 m³ pile with the blade on the ground.
        dz.ResetBlade();
        dz.Teleport(new Vector3(102, 0, 0), 0f);
        Vector3 pileAt = new(102, 0, -8);
        Pile(pileAt, 8f, 2f);
        await Wait(1.5);
        float pileTop = terrain.HeightAt(pileAt) - yard;
        float Centroid()
        {
            double m = 0, mz = 0;
            for (float z = -2f; z >= -40f; z -= 0.5f)
            for (float x = 98f; x <= 106f; x += 0.5f)
            {
                float h = Mathf.Max(0f, terrain.HeightAt(new Vector3(x, 0, z)) - yard - 0.02f);
                m += h; mz += h * -z;
            }
            return m > 0 ? (float)(mz / m) : 0f;
        }
        float c0 = Centroid();
        double s0 = Soil();
        Dbg.Execute("dozer.input 1 0");
        float minSpeed = 99f, maxHeap = 0f;
        for (int i = 0; i < 70; i++)
        {
            await Wait(0.1);
            maxHeap = Mathf.Max(maxHeap, dz.Heap);
            if (i > 15 && dz.Heap > 2f) minSpeed = Mathf.Min(minSpeed, dz.SpeedMs);
        }
        Dbg.Execute("dozer.input -1 0");
        await Wait(1.0);
        Dbg.Execute("dozer.input 0 0");
        await Wait(1.0);
        float c1 = Centroid();
        double s1 = Soil();
        Dbg.Log($"  dozer push: pile {pileTop:0.00} m high moved from {c0:0.0} to {c1:0.0} m, heap up to {maxHeap:0.0} m³, slowest {minSpeed * 3.6f:0.0} km/h, {dz.TotalMoved:0.0} m³ moved, soil change {(s1 - s0) * 1000:0.0} L");
        Check(c1 - c0 > 3f && terrain.HeightAt(pileAt) - yard < pileTop * 0.5f, "the blade pushes a pile along");
        Check(maxHeap > 2f && minSpeed < 0.8f * dz.DriveSpeed, "a loaded blade slows the dozer down");
        Check(Math.Abs(s1 - s0) < 0.01, "pushing conserves soil");

        // 3. Hold R2: a flat floor CutDepth below where it started.
        dz.ResetBlade();
        dz.Teleport(new Vector3(113, 0, 0), 0f);
        await Wait(1.0);
        s0 = Soil();
        Dbg.Execute("dozer.hold cut 7");
        Dbg.Execute("dozer.input 0.6 0");
        await Wait(6.5);
        Dbg.Execute("dozer.input 0 0");
        await Wait(1.0);
        float edgeZ = dz.EdgePoint.Z + 1.0f;
        float floorWant = yard - dz.CutDepth, sum = 0f, worst = 0f; int cnt = 0;
        for (float z = -4.5f; z >= edgeZ; z -= 0.5f)
        {
            float h = d.SampleHeight(113f, z);
            sum += h; cnt++;
            worst = Mathf.Max(worst, Mathf.Abs(h - floorWant));
        }
        float mean = cnt > 0 ? sum / cnt : yard;
        s1 = Soil();
        Dbg.Log($"  dozer cut: floor {(yard - mean) * 100:0} cm down over {cnt * 0.5f:0.0} m (want {dz.CutDepth * 100:0}), worst {worst * 100:0.0} cm off, soil change {(s1 - s0) * 1000:0.0} L");
        Check(cnt >= 3 && Mathf.Abs(mean - floorWant) < 0.06f && worst < 0.12f, "R2 cuts a flat floor at the cut depth");
        Check(Math.Abs(s1 - s0) < 0.01, "cutting conserves soil");

        // 4. Grade lock across a mound: shaved off flat at the locked height.
        dz.ResetBlade();
        dz.Teleport(new Vector3(92, 0, -10), 0f);
        Pile(new Vector3(92, 0, -22), 4f, 1.8f);
        await Wait(1.5);
        float mound = terrain.HeightAt(new Vector3(92, 0, -22)) - yard;
        Dbg.Execute($"dozer.grade {yard.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        Dbg.Execute("dozer.input 1 0");
        await Wait(7.0);
        Dbg.Execute("dozer.input 0 0");
        await Wait(0.5);
        float worstGrade = 0f;
        for (float z = -19f; z >= -25f; z -= 0.5f)
            worstGrade = Mathf.Max(worstGrade, Mathf.Abs(d.SampleHeight(92f, z) - yard));
        Dbg.Log($"  dozer grade lock: {mound:0.00} m mound → worst {worstGrade * 100:0.0} cm off grade, blade at z {dz.EdgePoint.Z:0.0}");
        Check(mound > 0.4f && worstGrade < 0.08f && dz.EdgePoint.Z < -27f, "grade lock shaves a mound off flat");

        // Put the yard back.
        Dbg.Execute("dozer.player_control");
        dz.ResetBlade();
        terrain.BakeDetail(x0, z0, x1, z1);
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            int i = d.Index(x, z), k = (z - z0) * w + (x - x0);
            d.Height[i] = sh[k]; d.Compaction[i] = sc[k]; d.Grass[i] = sg[k]; d.Moisture[i] = sm[k];
        }
        terrain.MarkDirty(x0 - 1, z0 - 1, x1 + 1, z1 + 1, true);
        build.Stockpile = stock0; build.InfiniteDirt = inf0;
        dz.Teleport(Main.DozerHome, 0f);
    }

    /// <summary>Getting in and out: △ cycling, machines coming over, cameras and engines.</summary>
    private async Task SeatTests()
    {
        var bike = Game.Bike;
        var ex = Game.Excavator; var dz = Game.Dozer;
        // Out of the way: a parked bike settles little ruts, which other tests' spots shouldn't have.
        bike.TeleportTo(new Vector3(-80, 0, -80), Basis.Identity);
        await Wait(0.5);
        ex.Teleport(Main.ExcavatorHome, 0f);
        dz.Teleport(new Vector3(100, 0, -100), 0f);       // far away
        Game.SetSeat(Seat.Excavator);
        await Wait(0.2);
        bool exOk = ex.Active && !dz.Active && Game.ExcavatorCam.Current && ex.GlobalPosition.DistanceTo(bike.GlobalPosition) < 12f;
        Game.SetSeat(Seat.Dozer);
        await Wait(0.2);    // a teleported body reports its new position from the next physics tick
        float dzDist = dz.GlobalPosition.DistanceTo(bike.GlobalPosition);
        await Wait(1.3);
        float level = dz.EngineAudio.Level, exLevel = ex.EngineAudio.Level;
        bool dzOk = dz.Active && !ex.Active && Game.DozerCam.Current && dzDist < 14f;
        Dbg.Log($"  seats: excavator called over={exOk}, dozer {dzDist:0.0} m from the bike, dozer engine {level:0.00}, excavator engine {exLevel:0.00}, sounds loaded {ex.EngineAudio.HasSound}/{dz.EngineAudio.HasSound}");
        Check(exOk && dzOk, "getting into a far-off machine brings it over, with its camera");
        Check(ex.EngineAudio.HasSound && dz.EngineAudio.HasSound && level > 0.9f && exLevel < 0.5f, "only the machine you're in has its engine running");
        Game.SetSeat(Seat.Brush);
        bool brushOk = Game.Build.Active && !dz.Active;
        Game.SetSeat(Game.LastMachine);
        brushOk &= dz.Active && Game.LastMachine == Seat.Dozer;
        Check(brushOk, "L3 brush tools and back to the same machine");
        Game.SetSeat(Seat.Bike);
        Check(!ex.Active && !dz.Active && Game.ChaseCam.Current && bike.PlayerControlled, "back on the bike");
        bike.PlayerControlled = false;
        bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanFwd = bike.InLeanSide = bike.InRearBrake = 0;
        ex.Teleport(Main.ExcavatorHome, 0f);
        dz.Teleport(Main.DozerHome, 0f);
    }

    private void Check(bool ok, string what)
    {
        if (ok) Dbg.Log($"  PASS  {what}");
        else { Dbg.Error($"  FAIL  {what}"); _failures.Add(what); }
    }

    private static void Trace(DirtBike b) =>
        Dbg.Log($"    t: v={b.SpeedMs * 3.6f:0.0} lean={b.LeanDeg:0.0}/{b.TargetLeanDeg:0.0} steer={Mathf.RadToDeg(b.SteerAngle):0.0} yaw={Mathf.RadToDeg(b.GlobalRotation.Y):0} G{b.Gear} rpm={b.Rpm:0} F[{b.Front.Grounded} {b.Front.Load:0} fy={b.Front.Fy:0}] R[{b.Rear.Grounded} {b.Rear.Load:0} fx={b.Rear.Fx:0} fy={b.Rear.Fy:0} sr={b.Rear.SlipRatio:0.00}]");

    /// <summary>Just the machine checks (quicker while working on them): --selftest-machines.</summary>
    private async Task RunMachines(bool quitAfter)
    {
        if (_running) return;
        _running = true;
        _failures.Clear();
        Dbg.Log("=== MACHINE TESTS ===");
        try
        {
            Game.Bike.PlayerControlled = false;
            var only = System.Linq.Enumerable.FirstOrDefault(OS.GetCmdlineUserArgs(), a => a.StartsWith("--only="))?[7..];
            if (only is null or "excavator") await ExcavatorTests(Game.Terrain);
            if (only is null or "dozer") await DozerTests(Game.Terrain);
            if (only is null or "seats") await SeatTests();
        }
        catch (Exception e)
        {
            Dbg.Error($"machine tests crashed: {e}");
            _failures.Add("exception");
        }
        Game.Bike.PlayerControlled = true;
        Dbg.Log(_failures.Count == 0 ? "=== MACHINE TESTS PASSED ===" : $"=== MACHINE TESTS FAILED ({_failures.Count}) ===\n  " + string.Join("\n  ", _failures));
        _running = false;
        if (quitAfter) GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }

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
            var bikeSound = bike.GetNode<Moto.Audio.BikeEngineSound>("EngineSound");
            float idlePitch = bikeSound.Pitch, idleBlend = bikeSound.Blend;

            // Straight-line acceleration
            Vector3 start = bike.GlobalPosition;
            bike.InThrottle = 1f;
            await Wait(4.0);
            float speed4 = bike.SpeedMs;
            Dbg.Log($"  after 4s: {speed4 * 3.6f:0.0} km/h, rear load {bike.Rear.Load:0} N, front {bike.Front.Load:0} N");
            Check(speed4 > 10.5f, "accelerates (>38 km/h in 4 s on grass)");
            Dbg.Log($"  bike engine sound: idle pitch {idlePitch:0.00} blend {idleBlend:0.00} → {bikeSound.Pitch:0.00} / {bikeSound.HighPitch:0.00} blend {bikeSound.Blend:0.00} at {bike.Rpm:0} rpm, level {bikeSound.Level:0.00}");
            Check(bikeSound.HasSound && bikeSound.Level > 0.9f, "the bike's engine loops load and play while riding");
            Check(bikeSound.Pitch > idlePitch * 1.5f && bikeSound.Blend > idleBlend + 0.5f, "the bike's engine pitch and rev layer follow the rpm");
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
                Game.SetSeat(Seat.Brush);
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
                Game.SetSeat(Seat.Bike);
                bike.PlayerControlled = false;
                bike.InThrottle = bike.InBrake = bike.InSteer = bike.InLeanFwd = bike.InLeanSide = bike.InRearBrake = 0;
            }

            await ExcavatorTests(terrain);
            await DozerTests(terrain);
            await SeatTests();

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
