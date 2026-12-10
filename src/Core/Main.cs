using Godot;
using Moto.Audio;
using Moto.Bike;
using Moto.Build;
using Moto.CameraRig;
using Moto.DebugTools;
using Moto.Terrain;
using Moto.UI;

namespace Moto.Core;

/// <summary>Ride = on the bike, Build = in a machine or using the brush tools.</summary>
public enum GameMode { Ride, Build }
/// <summary>Where the player is: on the bike, in one of the machines, or using the free "god hand" brush tools.</summary>
public enum Seat { Bike, Excavator, Dozer, Brush }

/// <summary>
/// Bootstraps the sandbox world in code: environment, terrain plot, bike, cameras, HUD, and
/// the game-wide debug commands. Scenes will take over as content grows; for now building in
/// code keeps everything diff-able and easy to follow.
/// </summary>
public partial class Main : Node3D
{
    public DeformableTerrain Terrain { get; private set; }
    public DirtBike Bike { get; private set; }
    public ChaseCamera ChaseCam { get; private set; }
    public TerraformTool Build { get; private set; }
    public Excavator Excavator { get; private set; }
    public MachineCamera ExcavatorCam { get; private set; }
    public Bulldozer Dozer { get; private set; }
    public MachineCamera DozerCam { get; private set; }
    public GameHud Hud { get; private set; }
    public Seat Seat { get; private set; } = Seat.Bike;
    public GameMode Mode => Seat == Seat.Bike ? GameMode.Ride : GameMode.Build;
    /// <summary>The machine build mode goes back to, and the brush tools return to.</summary>
    public Seat LastMachine { get; private set; } = Seat.Excavator;

    /// <summary>Distance beyond which getting into a machine brings it over to you.</summary>
    public float CallDistance = 45f;
    /// <summary>Hold △ this long to go straight back to the bike.</summary>
    public float HoldToBike = 0.45f;

    private DirectionalLight3D _sun;
    private WorldEnvironment _env;

    public override void _EnterTree()
    {
        // Lets render.view show wireframes in debug builds.
        if (OS.IsDebugBuild()) RenderingServer.SetDebugGenerateWireframes(true);
    }

    public override void _Ready()
    {
        BuildEnvironment();

        Terrain = new DeformableTerrain { Name = "Terrain" };
        AddChild(Terrain);
        TerrainStamps.StarterLayout(Terrain);
        Terrain.AnchorProvider = StampAnchor;

        Bike = new DirtBike { Name = "Bike", Terrain = Terrain };
        AddChild(Bike);
        Bike.TeleportTo(new Vector3(0, 0, 4), Basis.Identity);
        Bike.GlobalPosition = new Vector3(0, Terrain.HeightAt(new Vector3(0, 0, 4)) + 1f, 4);

        ChaseCam = new ChaseCamera { Name = "ChaseCam", Target = Bike, Terrain = Terrain, Far = 2000f };
        AddChild(ChaseCam);
        ChaseCam.MakeCurrent();

        Build = new TerraformTool { Name = "Build", Terrain = Terrain };
        AddChild(Build);

        Excavator = new Excavator { Name = "Excavator", Terrain = Terrain, Store = Build };
        AddChild(Excavator);
        Excavator.Teleport(ExcavatorHome, 0f);   // parked beside the start pad
        ExcavatorCam = new MachineCamera { Name = "ExcavatorCam", Prefix = "excavator", Target = Excavator, Terrain = Terrain };
        AddChild(ExcavatorCam);

        Dozer = new Bulldozer { Name = "Bulldozer", Terrain = Terrain, Store = Build };
        AddChild(Dozer);
        Dozer.Teleport(DozerHome, 0f);
        DozerCam = new MachineCamera { Name = "DozerCam", Prefix = "dozer", Target = Dozer, Terrain = Terrain, Distance = 13f, PitchDeg = 30f, Side = 0f, FocusBlend = 0.45f };
        AddChild(DozerCam);

        Bike.AddChild(new BikeEngineSound { Name = "EngineSound", Bike = Bike, IsRunning = () => Seat == Seat.Bike, Position = new Vector3(0, 0.5f, 0) });

        Hud = new GameHud { Bike = Bike, Build = Build, Excavator = Excavator, Dozer = Dozer, CurrentSeat = () => Seat };
        AddChild(Hud);
        Bike.Landed += air => { if (air > 0.8f) Hud.Flash($"{air:0.00}s AIR", 1.2); };
        Bike.Bailed += () => Hud.Flash("BAIL!", 1.4);

        AddChild(new SelfTest { Name = "SelfTest", Game = this });

        RegisterDebug();
        Dbg.Log("Moto Club sandbox ready. Touchpad / ` opens the debug trainer. Type 'help' for commands.");
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public static readonly Vector3 ExcavatorHome = new(9, 0, 12), DozerHome = new(-9, 0, 12);

    private double _triangleHeld;
    private bool _triangleArmed;

    public override void _Process(double delta)
    {
        // △: tap to get into the next vehicle, hold to go straight back to the bike.
        if (GameInput.Pressed(GameInput.ModeToggle)) { _triangleArmed = true; _triangleHeld = 0; }
        else if (_triangleArmed && GameInput.Held(GameInput.ModeToggle))
        {
            _triangleHeld += delta;
            if (_triangleHeld >= HoldToBike)
            {
                _triangleArmed = false;
                if (Seat != Seat.Bike) { SetSeat(Seat.Bike); Hud.Flash("BIKE", 0.8); }
            }
        }
        else if (_triangleArmed)
        {
            _triangleArmed = false;
            var next = Seat switch { Seat.Bike => Seat.Excavator, Seat.Excavator => Seat.Dozer, _ => Seat.Bike };
            SetSeat(next);
            Hud.Flash(SeatName(next), 0.8);
        }

        if (GameInput.Pressed(GameInput.BuildToolToggle))
        {
            if (Seat is Seat.Excavator or Seat.Dozer) { SetSeat(Seat.Brush); Hud.Flash("BRUSH TOOLS", 0.8); }
            else if (Seat == Seat.Brush) { SetSeat(LastMachine); Hud.Flash(SeatName(LastMachine), 0.8); }
        }
    }

    public static string SeatName(Seat s) => s switch { Seat.Dozer => "BULLDOZER", Seat.Brush => "BRUSH TOOLS", _ => s.ToString().ToUpper() };

    public TrackedMachine MachineFor(Seat s) => s switch { Seat.Excavator => Excavator, Seat.Dozer => Dozer, _ => null };
    private MachineCamera CameraFor(Seat s) => s == Seat.Dozer ? DozerCam : ExcavatorCam;

    /// <summary>Where the player is now (the vehicle they're in, or the brush cursor), and which way they face.</summary>
    private (Vector3 pos, Vector3 fwd) PlayerSpot()
    {
        Transform3D xf = Seat switch
        {
            Seat.Excavator => Excavator.GlobalTransform,
            Seat.Dozer => Dozer.GlobalTransform,
            Seat.Brush => Build.AnchorTransform,
            _ => Bike.GlobalTransform,
        };
        var fwd = -xf.Basis.Z; fwd.Y = 0;
        return (xf.Origin, fwd.LengthSquared() < 1e-4f ? Vector3.Forward : fwd.Normalized());
    }

    /// <summary>Park a machine beside a spot, facing the same way (excavator on the right, dozer on the left).</summary>
    public void Park(TrackedMachine m, Vector3 pos, Vector3 fwd)
    {
        var right = new Vector3(-fwd.Z, 0, fwd.X);
        float side = m == Dozer ? -6.5f : 6.5f;
        m.Teleport(pos + right * side - fwd * 2f, Mathf.Atan2(-fwd.X, -fwd.Z));
    }

    /// <summary>Park a machine beside the bike.</summary>
    public void MachineToBike(TrackedMachine m)
    {
        var xf = Bike.GlobalTransform;
        var fwd = -xf.Basis.Z; fwd.Y = 0;
        Park(m, xf.Origin, fwd.LengthSquared() < 1e-4f ? Vector3.Forward : fwd.Normalized());
    }

    /// <summary>Kept for the excavator.to_bike command and older scripts.</summary>
    public void ExcavatorToBike() => MachineToBike(Excavator);

    /// <summary>Put the player on the bike, in a machine, or on the brush tools.</summary>
    public void SetSeat(Seat seat)
    {
        if (seat == Seat) return;
        var (spot, fwd) = PlayerSpot();
        var from = Seat;
        Seat = seat;
        Excavator.Active = seat == Seat.Excavator;
        Dozer.Active = seat == Seat.Dozer;
        if (seat != Seat.Brush) Build.SetActive(false);

        if (seat == Seat.Bike)
        {
            Bike.PlayerControlled = true;
            Bike.InBrake = 0f;
            ChaseCam.MakeCurrent();
            ChaseCam.Snap();
            return;
        }

        if (from == Seat.Bike)
        {
            Bike.PlayerControlled = false;
            Bike.InThrottle = Bike.InBrake = Bike.InRearBrake = Bike.InSteer = Bike.InLeanFwd = Bike.InLeanSide = 0;
            Bike.InBrake = 1f; // park it
        }

        if (seat == Seat.Brush)
        {
            var m = MachineFor(from);
            if (m != null) Build.SetActive(true, m.CameraFocus, m.CameraHeading);
            else Build.SetActive(true, spot + fwd * 8f, Mathf.Atan2(-fwd.X, -fwd.Z));
            return;
        }

        LastMachine = seat;
        var machine = MachineFor(seat);
        if (from != Seat.Brush && machine.GlobalPosition.DistanceTo(spot) > CallDistance) Park(machine, spot, fwd);
        var cam = CameraFor(seat);
        cam.MakeCurrent();
        cam.Snap();
    }

    /// <summary>Ride = the bike; Build = the last machine you used.</summary>
    public void SetMode(GameMode mode) => SetSeat(mode == GameMode.Ride ? Seat.Bike : LastMachine);

    /// <summary>Where debug stamps go: the machine's tool, the build cursor, or 6 m ahead of the bike.</summary>
    private Transform3D StampAnchor()
    {
        if (Seat == Seat.Excavator)
            return new Transform3D(Basis.FromEuler(new Vector3(0, Excavator.CabHeading, 0)), Terrain.Snap(Excavator.WorkPoint));
        if (Seat == Seat.Dozer)
            return new Transform3D(Basis.FromEuler(new Vector3(0, Dozer.Yaw, 0)), Terrain.Snap(Dozer.EdgePoint + Dozer.Forward * 3f));
        if (Seat == Seat.Brush) return Build.AnchorTransform;
        var xf = Bike.GlobalTransform;
        var fwd = -xf.Basis.Z; fwd.Y = 0; fwd = fwd.Normalized();
        return new Transform3D(Basis.LookingAt(fwd, Vector3.Up), xf.Origin + fwd * 6f);
    }

    private void BuildEnvironment()
    {
        var sky = new ProceduralSkyMaterial
        {
            SkyTopColor = new Color(0.30f, 0.50f, 0.80f),
            SkyHorizonColor = new Color(0.75f, 0.80f, 0.85f),
            GroundBottomColor = new Color(0.25f, 0.22f, 0.18f),
            GroundHorizonColor = new Color(0.70f, 0.68f, 0.62f),
            SunAngleMax = 30f,
        };
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = sky },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
            SsaoEnabled = true,
            FogEnabled = true,
            FogLightColor = new Color(0.75f, 0.80f, 0.85f),
            FogDensity = 0.0012f,
            FogSkyAffect = 0.2f,
        };
        _env = new WorldEnvironment { Environment = env };
        AddChild(_env);

        _sun = new DirectionalLight3D
        {
            ShadowEnabled = true,
            LightEnergy = 1.2f,
            DirectionalShadowMaxDistance = 180f,
            RotationDegrees = new Vector3(-50f, -35f, 0f),
        };
        AddChild(_sun);
    }

    private void RegisterDebug()
    {
        Dbg.Enum("game.seat", "Seat", System.Enum.GetNames<Seat>(), () => (int)Seat, v => SetSeat((Seat)v),
            "Bike, a machine, or the brush tools. △ / Tab cycles bike → excavator → bulldozer, hold △ for the bike; L3 / B toggles the brush tools.", this);
        Dbg.Enum("game.mode", "Mode", System.Enum.GetNames<GameMode>(), () => (int)Mode, v => SetMode((GameMode)v), "Ride = the bike, Build = the last machine.", this);
        Dbg.Float("game.call_distance", "Call machines beyond (m)", () => CallDistance, v => CallDistance = v, 5f, 1000f, 5f,
            "Getting into a machine further away than this brings it over to you.", this, persist: true);
        Dbg.Float("game.hold_to_bike", "Hold △ for the bike (s)", () => HoldToBike, v => HoldToBike = v, 0.15f, 2f, 0.05f, null, this, persist: true);
        Dbg.Action("excavator.to_bike", "Excavator → bike", ExcavatorToBike, "Park the excavator beside the bike.", this);
        Dbg.Action("dozer.to_bike", "Bulldozer → bike", () => MachineToBike(Dozer), "Park the bulldozer beside the bike.", this);
        Dbg.Action("game.machines_home", "Machines → start pad", () => { Excavator.Teleport(ExcavatorHome, 0f); Dozer.Teleport(DozerHome, 0f); }, "Park both machines beside the start pad.", this);

        Dbg.Bool("audio.engines", "Engine sounds", () => EngineSound.Enabled, v => EngineSound.Enabled = v, null, this, persist: true);
        Dbg.Float("audio.engine_volume", "Engine volume (dB)", () => EngineSound.MasterDb, v => EngineSound.MasterDb = v, -40f, 12f, 1f, "All engines (bike and machines).", this, persist: true);
        Dbg.Float("audio.master_volume", "Master volume (dB)", () => AudioServer.GetBusVolumeDb(0), v => AudioServer.SetBusVolumeDb(0, v), -60f, 6f, 1f, null, this, persist: true);
        Dbg.Bool("audio.mute", "Mute", () => AudioServer.IsBusMute(0), v => AudioServer.SetBusMute(0, v), null, this, persist: true);
        Dbg.Float("game.timescale", "Time scale", () => (float)Engine.TimeScale, v => Engine.TimeScale = v, 0.05f, 4f, 0.05f, "Slow-mo for inspecting jumps and crashes.", this);
        Dbg.Bool("game.pause", "Paused", () => GetTree().Paused, v => GetTree().Paused = v, null, this);
        Dbg.Action("game.step", "Step one physics frame", () =>
        {
            GetTree().Paused = false;
            GetTree().CreateTimer(1.0 / Engine.PhysicsTicksPerSecond, true, true).Timeout += () => GetTree().Paused = true;
        }, "Unpause for exactly one physics tick.", this);
        Dbg.Command("game.screenshot", "[name]", "Save a screenshot to user://screenshots.", a =>
        {
            DirAccess.MakeDirRecursiveAbsolute("user://screenshots");
            string name = a.Length > 0 ? a[0] : Time.GetDatetimeStringFromSystem().Replace(':', '-');
            string path = $"user://screenshots/{name}.png";
            GetViewport().GetTexture().GetImage().SavePng(path);
            Dbg.Log($"Saved {ProjectSettings.GlobalizePath(path)}");
        }, this, trainer: true, label: "Screenshot");
        Dbg.Action("game.quit", "Quit", () => GetTree().Quit(), null, this);

        Dbg.Action("bike.to_cursor", "Bike → build cursor", () =>
        {
            var a = Build.AnchorTransform;
            Bike.TeleportTo(a.Origin, a.Basis);
            SetMode(GameMode.Ride);
        }, "Drop the bike at the build cursor and switch to ride mode.", this);
        Dbg.Action("bike.to_spawn", "Bike → spawn", () => Bike.TeleportTo(new Vector3(0, 0, 4), Basis.Identity), null, this);

        Dbg.Enum("render.view", "Render view", new[] { "Normal", "Wireframe", "Unshaded", "Overdraw", "Lighting" }, () => GetViewport().DebugDraw switch
        {
            Viewport.DebugDrawEnum.Wireframe => 1,
            Viewport.DebugDrawEnum.Unshaded => 2,
            Viewport.DebugDrawEnum.Overdraw => 3,
            Viewport.DebugDrawEnum.Lighting => 4,
            _ => 0,
        }, v => GetViewport().DebugDraw = v switch
        {
            1 => Viewport.DebugDrawEnum.Wireframe,
            2 => Viewport.DebugDrawEnum.Unshaded,
            3 => Viewport.DebugDrawEnum.Overdraw,
            4 => Viewport.DebugDrawEnum.Lighting,
            _ => Viewport.DebugDrawEnum.Disabled,
        }, null, this);
        Dbg.Bool("render.shadows", "Sun shadows", () => _sun.ShadowEnabled, v => _sun.ShadowEnabled = v, null, this, persist: true);
        Dbg.Float("render.sun_pitch", "Sun pitch", () => _sun.RotationDegrees.X, v => _sun.RotationDegrees = new Vector3(v, _sun.RotationDegrees.Y, 0), -90, 0, 2, "Time-of-day stand-in.", this);
        Dbg.Bool("render.fog", "Fog", () => _env.Environment.FogEnabled, v => _env.Environment.FogEnabled = v, null, this, persist: true);
        Dbg.Bool("render.ssao", "SSAO", () => _env.Environment.SsaoEnabled, v => _env.Environment.SsaoEnabled = v, null, this, persist: true);
        Dbg.Bool("render.vsync", "V-Sync", () => DisplayServer.WindowGetVsyncMode() != DisplayServer.VSyncMode.Disabled,
            v => DisplayServer.WindowSetVsyncMode(v ? DisplayServer.VSyncMode.Enabled : DisplayServer.VSyncMode.Disabled), null, this, persist: true);
        Dbg.Int("render.max_fps", "FPS cap (0 = none)", () => Engine.MaxFps, v => Engine.MaxFps = v, 0, 360, 10, null, this, persist: true);
        Dbg.Bool("debug.collision_shapes", "Show collision shapes", () => GetTree().DebugCollisionsHint, v =>
        {
            GetTree().DebugCollisionsHint = v;
            Terrain.MarkAllDirty();
        }, "Godot's visible collision shapes (may need shapes to be rebuilt to appear).", this);

        Dbg.Watch("game.fps", () => $"{Engine.GetFramesPerSecond():0} fps  {Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000:0.0} ms cpu  {Performance.GetMonitor(Performance.Monitor.TimePhysicsProcess) * 1000:0.0} ms phys", this);
        Dbg.Watch("game.mode", () => $"{Seat}  x{Engine.TimeScale:0.##}" + (GetTree().Paused ? "  PAUSED" : ""), this);
    }
}
