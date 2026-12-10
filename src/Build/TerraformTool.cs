using System;
using Godot;
using Moto.Core;
using Moto.DebugTools;
using Moto.Terrain;

namespace Moto.Build;

public enum TerraformOp { None, Dig, Dump, Smooth, Flatten, Pack, Water }

/// <summary>
/// Build mode: a top-down brush cursor that shapes the terrain.
///
/// This is deliberately the "god hand" version of earth moving. It exercises the same
/// terrain API (Dig/Dump/Flatten with volume accounting via the stockpile) that the
/// excavator will use next — the excavator just drives those calls from its bucket
/// instead of from a cursor.
///
/// Pad:   left stick move · right stick orbit · L1/R1 zoom · R2 dig · L2 dump ·
///        □ smooth · ✕ flatten · ○ pack · D-pad ←→ size, ↑↓ strength
/// Mouse: move to aim · LMB dig · RMB dump · wheel zoom · MMB drag orbit · 1/2/3 smooth/flatten/pack
/// </summary>
public partial class TerraformTool : Node3D
{
    public DeformableTerrain Terrain;
    public Camera3D Camera { get; private set; }
    public bool Active { get; private set; }

    public Vector3 Cursor;
    public float Radius = 2.5f;
    public float Strength = 1f;
    public float DigRate = 0.9f;        // m/s at brush centre, full trigger
    public float DumpRate = 0.9f;
    public float FlattenRate = 1.2f;
    public float SmoothRate = 5f;
    public float PackRate = 1.5f;
    public float WaterRate = 0.8f;   // moisture per second at the brush centre (Create / 4)

    public float Stockpile = 200f;       // m³ of loose dirt on hand (dig to collect more)
    public float StockpileCapacity = 400f;
    public bool InfiniteDirt;

    public TerraformOp CurrentOp { get; private set; }

    /// <summary>Set while you're trying to dump/fill with an empty stockpile, or dig with a full one (HUD warning, red ring).</summary>
    public string StockWarning { get; private set; } = "";
    private float _warnTime;

    /// <summary>Show a stockpile warning (HUD + red ring) for a moment, with a rumble when it first appears.</summary>
    public void Warn(string msg)
    {
        if (_warnTime <= 0f) GameInput.Rumble(0.15f, 0.25f, 0.12f);
        StockWarning = msg;
        _warnTime = 0.6f;
    }
    public float FlattenTarget { get; private set; }

    private float _yaw = 0f, _pitch = Mathf.DegToRad(50f), _dist = 28f;
    private bool _mouseAim;
    private bool _mmbDrag;
    private ImmediateMesh _ring;
    private StandardMaterial3D _ringMat;
    private bool _flattenLatched;

    public override void _Ready()
    {
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
        Camera = new Camera3D { Fov = 60f, Far = 2000f };
        AddChild(Camera);

        _ring = new ImmediateMesh();
        _ringMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true };
        AddChild(new MeshInstance3D { Mesh = _ring, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 10000f });
        SetActive(false);
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    public void SetActive(bool on, Vector3? focus = null, float? yaw = null)
    {
        Active = on;
        Visible = on;
        if (on)
        {
            if (focus.HasValue) Cursor = Terrain?.Snap(focus.Value) ?? focus.Value;
            if (yaw.HasValue) _yaw = yaw.Value;
            if (Terrain != null) PlaceCamera(); // avoid one frame at the origin
            Camera.MakeCurrent();
        }
        _ring.ClearSurfaces();
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (!Active || GameInput.Blocked) return;
        if (e is InputEventMouseMotion mm)
        {
            if (_mmbDrag)
            {
                _yaw -= mm.Relative.X * 0.005f;
                _pitch = Mathf.Clamp(_pitch + mm.Relative.Y * 0.005f, Mathf.DegToRad(10), Mathf.DegToRad(88));
            }
            else _mouseAim = true;
        }
        else if (e is InputEventMouseButton { ButtonIndex: MouseButton.Middle } mb) _mmbDrag = mb.Pressed;
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        // The excavator shares the stockpile and its warnings, so they time out even while this tool is idle.
        _warnTime -= dt;
        if (_warnTime <= 0f) StockWarning = "";
        if (!Active || Terrain == null) return;

        // ---- camera orbit / zoom
        Vector2 look = GameInput.Vector(GameInput.LookLeft, GameInput.LookRight, GameInput.LookUp, GameInput.LookDown);
        _yaw -= look.X * 2.2f * dt;
        _pitch = Mathf.Clamp(_pitch + look.Y * 1.5f * dt, Mathf.DegToRad(10), Mathf.DegToRad(88));
        float zoom = 0;
        if (GameInput.Held(GameInput.ZoomIn)) zoom -= 1;
        if (GameInput.Held(GameInput.ZoomOut)) zoom += 1;
        _dist = Mathf.Clamp(_dist * (1f + zoom * 1.5f * dt), 4f, 160f);
        if (!GameInput.Blocked && !GameInput.UsingGamepad)
        {
            if (Input.IsPhysicalKeyPressed(Key.Q)) _yaw += 1.5f * dt;
            if (Input.IsPhysicalKeyPressed(Key.E)) _yaw -= 1.5f * dt;
        }

        // ---- cursor movement (camera-relative)
        Vector2 move = GameInput.Vector(GameInput.SteerLeft, GameInput.SteerRight, GameInput.LeanForward, GameInput.LeanBack);
        if (!GameInput.Blocked && !GameInput.UsingGamepad)
        {
            if (Input.IsPhysicalKeyPressed(Key.W)) move.Y -= 1;
            if (Input.IsPhysicalKeyPressed(Key.S)) move.Y += 1;
            if (Input.IsPhysicalKeyPressed(Key.A)) move.X -= 1;
            if (Input.IsPhysicalKeyPressed(Key.D)) move.X += 1;
        }
        if (move.LengthSquared() > 0.001f)
        {
            _mouseAim = false;
            Vector3 fwd = new Vector3(-Mathf.Sin(_yaw), 0, -Mathf.Cos(_yaw));
            Vector3 right = new Vector3(Mathf.Cos(_yaw), 0, -Mathf.Sin(_yaw));
            float speed = Mathf.Clamp(_dist * 0.6f, 4f, 60f);
            Cursor += (right * move.X - fwd * move.Y) * speed * dt;
        }
        else if (_mouseAim)
        {
            Vector2 mp = GetViewport().GetMousePosition();
            if (Terrain.Raycast(Camera.ProjectRayOrigin(mp), Camera.ProjectRayNormal(mp), 1000f, out Vector3 hit)) Cursor = hit;
        }
        var d = Terrain.Data;
        Cursor.X = Mathf.Clamp(Cursor.X, d.Origin.X, d.Origin.X + d.SizeX);
        Cursor.Z = Mathf.Clamp(Cursor.Z, d.Origin.Z, d.Origin.Z + d.SizeZ);
        Cursor = Terrain.Snap(Cursor);

        // ---- brush size / strength (D-pad held = continuous)
        if (GameInput.Held(GameInput.BrushBigger)) Radius = Mathf.Min(15f, Radius * (1f + 1.2f * dt));
        if (GameInput.Held(GameInput.BrushSmaller)) Radius = Mathf.Max(0.5f, Radius * (1f - 1.2f * dt));
        if (GameInput.Held(GameInput.BrushStronger)) Strength = Mathf.Min(4f, Strength + 1.2f * dt);
        if (GameInput.Held(GameInput.BrushWeaker)) Strength = Mathf.Max(0.1f, Strength - 1.2f * dt);

        // ---- tools
        ApplyTools(dt);

        PlaceCamera();
        DrawRing();
    }

    private void PlaceCamera()
    {
        Vector3 offset = new Vector3(Mathf.Sin(_yaw) * Mathf.Cos(_pitch), Mathf.Sin(_pitch), Mathf.Cos(_yaw) * Mathf.Cos(_pitch)) * _dist;
        Vector3 camPos = Cursor + offset;
        camPos.Y = Mathf.Max(camPos.Y, Terrain.HeightAt(camPos) + 1f);
        Camera.GlobalTransform = new Transform3D(Basis.LookingAt(Cursor - camPos, Vector3.Up), camPos);
    }

    // build.hold: hold a tool at the cursor for a while without touching the pad (tests, repeatable piles).
    private TerraformOp _holdOp;
    private float _holdTime, _holdAmount = 1f;

    private bool Holding(TerraformOp op, string action) => _holdTime > 0f ? _holdOp == op : GameInput.Held(action);

    private void ApplyTools(float dt)
    {
        float dig = GameInput.Strength(GameInput.ToolDig);
        float dump = GameInput.Strength(GameInput.ToolDump);
        if (_holdTime > 0f)
        {
            _holdTime -= dt;
            dig = _holdOp == TerraformOp.Dig ? _holdAmount : 0f;
            dump = _holdOp == TerraformOp.Dump ? _holdAmount : 0f;
        }
        CurrentOp = TerraformOp.None;

        if (Holding(TerraformOp.Flatten, GameInput.ToolFlatten))
        {
            if (!_flattenLatched) { FlattenTarget = Cursor.Y; _flattenLatched = true; }
            float net = Terrain.Flatten(Cursor, Radius, FlattenTarget, FlattenRate * Strength, dt, InfiniteDirt ? 1e9f : Stockpile);
            AddStock(net);
            if (!InfiniteDirt && Stockpile < 0.01f && Terrain.HeightAt(Cursor) < FlattenTarget - 0.05f) Warn("OUT OF DIRT: can't fill. Dig somewhere to refill the stockpile.");
            CurrentOp = TerraformOp.Flatten;
            return;
        }
        _flattenLatched = false;

        if (Holding(TerraformOp.Smooth, GameInput.ToolSmooth)) { Terrain.Smooth(Cursor, Radius, SmoothRate * Strength, dt); CurrentOp = TerraformOp.Smooth; return; }
        if (Holding(TerraformOp.Pack, GameInput.ToolPack)) { Terrain.Pack(Cursor, Radius, PackRate * Strength, dt); CurrentOp = TerraformOp.Pack; return; }
        if (Holding(TerraformOp.Water, GameInput.ToolWater)) { Terrain.Wet(Cursor, Radius, WaterRate * Strength, dt); CurrentOp = TerraformOp.Water; return; }

        if (dig > 0.01f)
        {
            float room = InfiniteDirt ? float.MaxValue : StockpileCapacity - Stockpile;
            if (room > 0.001f)
            {
                float v = Terrain.Dig(Cursor, Radius, DigRate * Strength * dig, dt);
                AddStock(Mathf.Min(v, room));
            }
            else Warn("STOCKPILE FULL: dump some dirt first.");
            CurrentOp = TerraformOp.Dig;
        }
        else if (dump > 0.01f)
        {
            float used = Terrain.Dump(Cursor, Radius, DumpRate * Strength * dump, dt, InfiniteDirt ? 1e9f : Stockpile);
            AddStock(-used);
            if (!InfiniteDirt && Stockpile < 0.01f) Warn("OUT OF DIRT: dig somewhere to refill the stockpile.");
            CurrentOp = TerraformOp.Dump;
        }
    }

    /// <summary>m³ the stockpile can still take.</summary>
    public float StockRoom => InfiniteDirt ? float.MaxValue : Mathf.Max(0f, StockpileCapacity - Stockpile);
    /// <summary>m³ on hand.</summary>
    public float StockAvailable => InfiniteDirt ? 1e9f : Stockpile;

    public void AddStock(float v)
    {
        if (InfiniteDirt) return;
        Stockpile = Mathf.Clamp(Stockpile + v, 0, StockpileCapacity);
    }

    private void DrawRing()
    {
        _ring.ClearSurfaces();
        Color c = CurrentOp switch
        {
            TerraformOp.Dig => new Color(1f, 0.4f, 0.2f),
            TerraformOp.Dump => new Color(0.3f, 0.8f, 1f),
            TerraformOp.Flatten => new Color(1f, 1f, 0.3f),
            TerraformOp.Smooth => new Color(0.6f, 1f, 0.6f),
            TerraformOp.Pack => new Color(0.9f, 0.6f, 1f),
            TerraformOp.Water => new Color(0.2f, 0.45f, 1f),
            _ => new Color(1, 1, 1, 0.9f),
        };
        if (StockWarning != "") c = new Color(1f, 0.15f, 0.15f);
        _ring.SurfaceBegin(Mesh.PrimitiveType.Lines, _ringMat);
        void Circle(float r, Color col)
        {
            const int seg = 48;
            Vector3 prev = default;
            for (int i = 0; i <= seg; i++)
            {
                float a = Mathf.Tau * i / seg;
                Vector3 p = Cursor + new Vector3(Mathf.Cos(a) * r, 0, Mathf.Sin(a) * r);
                p.Y = Terrain.HeightAt(p) + 0.05f;
                if (i > 0) { _ring.SurfaceSetColor(col); _ring.SurfaceAddVertex(prev); _ring.SurfaceSetColor(col); _ring.SurfaceAddVertex(p); }
                prev = p;
            }
        }
        Circle(Radius, c);
        Circle(Radius * 0.35f, c * new Color(1, 1, 1, 0.6f));
        _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(Cursor);
        _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(Cursor + Vector3.Up * 1.5f);
        if (CurrentOp == TerraformOp.Flatten)
        {
            Vector3 t = new(Cursor.X, FlattenTarget, Cursor.Z);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t - Vector3.Right * Radius);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t + Vector3.Right * Radius);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t - Vector3.Forward * Radius);
            _ring.SurfaceSetColor(c); _ring.SurfaceAddVertex(t + Vector3.Forward * Radius);
        }
        _ring.SurfaceEnd();
    }

    public Transform3D AnchorTransform => new(Basis.FromEuler(new Vector3(0, _yaw, 0)), Cursor);

    private void RegisterDebug()
    {
        Dbg.Bool("build.infinite_dirt", "Infinite dirt", () => InfiniteDirt, v => InfiniteDirt = v, "Dig and dump without stockpile limits.", this, persist: true);
        Dbg.Float("build.stockpile", "Stockpile (m³)", () => Stockpile, v => Stockpile = v, 0, 100000, 10, "Loose dirt on hand.", this);
        Dbg.Float("build.capacity", "Stockpile capacity", () => StockpileCapacity, v => StockpileCapacity = v, 1, 100000, 50, null, this, persist: true);
        Dbg.Float("build.radius", "Brush radius", () => Radius, v => Radius = v, 0.5f, 15f, 0.25f, null, this);
        Dbg.Float("build.strength", "Brush strength", () => Strength, v => Strength = v, 0.1f, 4f, 0.1f, null, this);
        Dbg.Float("build.dig_rate", "Dig rate (m/s)", () => DigRate, v => DigRate = v, 0.05f, 10f, 0.05f, null, this, persist: true);
        Dbg.Float("build.dump_rate", "Dump rate (m/s)", () => DumpRate, v => DumpRate = v, 0.05f, 10f, 0.05f, null, this, persist: true);
        Dbg.Float("build.flatten_rate", "Flatten rate (m/s)", () => FlattenRate, v => FlattenRate = v, 0.05f, 10f, 0.05f, null, this, persist: true);
        Dbg.Float("build.smooth_rate", "Smooth rate", () => SmoothRate, v => SmoothRate = v, 0.1f, 30f, 0.25f, null, this, persist: true);
        Dbg.Float("build.pack_rate", "Pack rate", () => PackRate, v => PackRate = v, 0.1f, 10f, 0.1f, null, this, persist: true);
        Dbg.Float("build.water_rate", "Water rate", () => WaterRate, v => WaterRate = v, 0.05f, 5f, 0.05f, "Hold Create (4) to soak the ground into mud.", this, persist: true);
        Dbg.Command("build.hold", "<dig|dump|flatten|smooth|pack|water> <seconds> [amount 0..1]", "Hold a tool at the build cursor for a while (build mode).", a =>
        {
            if (a.Length < 2 || !Enum.TryParse(a[0], true, out TerraformOp op)) { Dbg.Error("usage: build.hold <op> <seconds> [amount]"); return; }
            _holdOp = op; _holdTime = Dbg.ParseFloat(a[1]); _holdAmount = a.Length > 2 ? Mathf.Clamp(Dbg.ParseFloat(a[2]), 0f, 1f) : 1f;
        }, this);
        Dbg.Watch("build.pile", () => Active ? $"height here {Terrain.HeightAt(Cursor):0.00} m  slope {Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(Terrain.Data.VertexNormal(Mathf.RoundToInt(Terrain.Data.ToGrid(Cursor).X), Mathf.RoundToInt(Terrain.Data.ToGrid(Cursor).Y)).Y, -1, 1))):0}°" : "-", this);
        Dbg.Command("build.flatten_target", "<height>", "Set the flatten target height manually.", a => { FlattenTarget = Dbg.ParseFloat(a[0]); _flattenLatched = true; }, this);
        Dbg.Watch("build.cursor", () => Active ? $"{Cursor.X:0.0}, {Cursor.Y:0.00}, {Cursor.Z:0.0}" : "-", this);
        Dbg.Watch("build.surface", () =>
        {
            if (!Active) return "-";
            var d = Terrain.Data;
            return $"comp {d.SampleLayer(d.Compaction, Cursor):0.00} grass {d.SampleLayer(d.Grass, Cursor):0.00} grip {Terrain.GripAt(Cursor):0.00}";
        }, this);
        Dbg.Watch("build.stock", () => InfiniteDirt ? "∞" : $"{Stockpile:0.0} / {StockpileCapacity:0} m³", this);
    }
}
