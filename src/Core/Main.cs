using Godot;
using Moto.Bike;
using Moto.Build;
using Moto.CameraRig;
using Moto.DebugTools;
using Moto.Terrain;
using Moto.UI;

namespace Moto.Core;

public enum GameMode { Ride, Build }
/// <summary>What build mode puts in your hands: the excavator, or the free "god hand" brush tools.</summary>
public enum BuildTool { Excavator, Brush }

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
    public ExcavatorCamera ExcavatorCam { get; private set; }
    public BuildTool Tool { get; private set; } = BuildTool.Excavator;
    public GameHud Hud { get; private set; }
    public GameMode Mode { get; private set; } = GameMode.Ride;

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
        Excavator.Teleport(new Vector3(9, 0, 12), 0f);   // parked beside the start pad
        ExcavatorCam = new ExcavatorCamera { Name = "ExcavatorCam", Target = Excavator, Terrain = Terrain };
        AddChild(ExcavatorCam);

        Hud = new GameHud { Bike = Bike, Build = Build, Excavator = Excavator, IsBuildMode = () => Mode == GameMode.Build, IsExcavator = () => Tool == BuildTool.Excavator };
        AddChild(Hud);
        Bike.Landed += air => { if (air > 0.8f) Hud.Flash($"{air:0.00}s AIR", 1.2); };
        Bike.Bailed += () => Hud.Flash("BAIL!", 1.4);

        AddChild(new SelfTest { Name = "SelfTest", Game = this });

        RegisterDebug();
        Dbg.Log("Moto Club sandbox ready. Touchpad / ` opens the debug trainer. Type 'help' for commands.");
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public override void _Process(double delta)
    {
        if (GameInput.Pressed(GameInput.ModeToggle))
            SetMode(Mode == GameMode.Ride ? GameMode.Build : GameMode.Ride);
        else if (Mode == GameMode.Build && GameInput.Pressed(GameInput.BuildToolToggle))
            SetBuildTool(Tool == BuildTool.Excavator ? BuildTool.Brush : BuildTool.Excavator);
    }

    /// <summary>Distance beyond which entering build mode brings the excavator over to the bike.</summary>
    public float ExcavatorCallDistance = 45f;

    /// <summary>Park the excavator beside the bike, facing the same way.</summary>
    public void ExcavatorToBike()
    {
        var xf = Bike.GlobalTransform;
        var fwd = -xf.Basis.Z; fwd.Y = 0;
        fwd = fwd.LengthSquared() < 1e-4f ? Vector3.Forward : fwd.Normalized();
        var right = new Vector3(-fwd.Z, 0, fwd.X);
        Excavator.Teleport(xf.Origin + right * 6f - fwd * 2f, Mathf.Atan2(-fwd.X, -fwd.Z));
    }

    public void SetBuildTool(BuildTool tool)
    {
        if (Mode == GameMode.Build && tool != Tool)
        {
            Tool = tool;
            EnterBuildTool(fromRide: false);
        }
        else Tool = tool;
    }

    private void EnterBuildTool(bool fromRide)
    {
        if (Tool == BuildTool.Excavator)
        {
            Build.SetActive(false);
            if (fromRide && Excavator.GlobalPosition.DistanceTo(Bike.GlobalPosition) > ExcavatorCallDistance) ExcavatorToBike();
            Excavator.Active = true;
            ExcavatorCam.MakeCurrent();
            ExcavatorCam.Snap();
        }
        else
        {
            Excavator.Active = false;
            if (fromRide)
            {
                var fwd = -Bike.GlobalTransform.Basis.Z;
                Build.SetActive(true, Bike.GlobalPosition + new Vector3(fwd.X, 0, fwd.Z).Normalized() * 8f, Mathf.Atan2(-fwd.X, -fwd.Z));
            }
            else Build.SetActive(true, Excavator.WorkPoint, Excavator.CabHeading);
        }
    }

    public void SetMode(GameMode mode)
    {
        Mode = mode;
        if (mode == GameMode.Build)
        {
            Bike.PlayerControlled = false;
            Bike.InThrottle = Bike.InBrake = Bike.InRearBrake = Bike.InSteer = Bike.InLeanFwd = Bike.InLeanSide = 0;
            Bike.InBrake = 1f; // park it
            EnterBuildTool(fromRide: true);
        }
        else
        {
            Build.SetActive(false);
            Excavator.Active = false;
            Bike.PlayerControlled = true;
            ChaseCam.MakeCurrent();
            ChaseCam.Snap();
        }
    }

    /// <summary>Where debug stamps go: the build cursor or the excavator's bucket, or 6 m ahead of the bike.</summary>
    private Transform3D StampAnchor()
    {
        if (Mode == GameMode.Build && Tool == BuildTool.Excavator)
            return new Transform3D(Basis.FromEuler(new Vector3(0, Excavator.CabHeading, 0)), Terrain.Snap(Excavator.WorkPoint));
        if (Mode == GameMode.Build) return Build.AnchorTransform;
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
        Dbg.Enum("game.mode", "Mode", System.Enum.GetNames<GameMode>(), () => (int)Mode, v => SetMode((GameMode)v), "Ride / Build. Triangle or Tab switches.", this);
        Dbg.Enum("game.build_tool", "Build tool", System.Enum.GetNames<BuildTool>(), () => (int)Tool, v => SetBuildTool((BuildTool)v),
            "Excavator, or the free brush tools. L3 or B switches in build mode.", this);
        Dbg.Float("excavator.call_distance", "Call excavator beyond (m)", () => ExcavatorCallDistance, v => ExcavatorCallDistance = v, 5f, 1000f, 5f,
            "Entering build mode further than this from the excavator brings it over to the bike.", this, persist: true);
        Dbg.Action("excavator.to_bike", "Excavator → bike", ExcavatorToBike, "Park the excavator beside the bike.", this);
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
        Dbg.Watch("game.mode", () => $"{Mode}  x{Engine.TimeScale:0.##}" + (GetTree().Paused ? "  PAUSED" : ""), this);
    }
}
