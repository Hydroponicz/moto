using System.Collections.Generic;
using Godot;

namespace Moto.DebugTools;

/// <summary>
/// Autoload. Immediate-mode debug lines in 3D, callable from anywhere including _IntegrateForces.
///
/// Lines added during a physics tick live until the next physics tick (so they don't flicker
/// when render and physics rates differ). Lines added from _Process live for one frame,
/// or for <c>duration</c> seconds if given.
/// </summary>
public partial class DebugDraw : Node3D
{
    private struct Seg { public Vector3 A, B; public Color C; public double Until; }

    private static DebugDraw _instance;
    private static readonly List<Seg> _physicsLines = new();
    private static readonly List<Seg> _frameLines = new();
    private static readonly List<Seg> _timedLines = new();

    public static bool Enabled = true;

    private ImmediateMesh _mesh;
    private StandardMaterial3D _mat;

    public override void _EnterTree()
    {
        _instance = this;
        ProcessMode = ProcessModeEnum.Always;
        // Run our physics process before everyone else so we clear last tick's lines first.
        ProcessPhysicsPriority = int.MinValue;
        ProcessPriority = int.MaxValue; // draw after everyone queued their lines
    }

    public override void _Ready()
    {
        _mesh = new ImmediateMesh();
        _mat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            NoDepthTest = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        };
        AddChild(new MeshInstance3D
        {
            Mesh = _mesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            // Never cull: lines can be anywhere
            ExtraCullMargin = 16384f,
        });

        Dbg.Bool("debug.draw", "Debug lines", () => Enabled, v => Enabled = v, "Master switch for all 3D debug drawing.", this, persist: true);
        Dbg.Action("debug.draw_clear", "Clear timed lines", () => _timedLines.Clear(), null, this);
    }

    public override void _PhysicsProcess(double delta) => _physicsLines.Clear();

    public override void _Process(double delta)
    {
        _mesh.ClearSurfaces();
        double now = Time.GetTicksMsec() / 1000.0;
        _timedLines.RemoveAll(l => l.Until < now);

        if (Enabled && (_physicsLines.Count + _frameLines.Count + _timedLines.Count) > 0)
        {
            _mesh.SurfaceBegin(Mesh.PrimitiveType.Lines, _mat);
            Emit(_physicsLines); Emit(_frameLines); Emit(_timedLines);
            _mesh.SurfaceEnd();
        }
        _frameLines.Clear();
    }

    private void Emit(List<Seg> lines)
    {
        foreach (var l in lines)
        {
            _mesh.SurfaceSetColor(l.C); _mesh.SurfaceAddVertex(l.A);
            _mesh.SurfaceSetColor(l.C); _mesh.SurfaceAddVertex(l.B);
        }
    }

    // ------------------------------------------------------------------ API

    public static void Line(Vector3 a, Vector3 b, Color c, float duration = 0f)
    {
        if (!Enabled || _instance == null) return;
        var l = new Seg { A = a, B = b, C = c };
        if (duration > 0f) { l.Until = Time.GetTicksMsec() / 1000.0 + duration; _timedLines.Add(l); }
        else if (Engine.IsInPhysicsFrame()) _physicsLines.Add(l);
        else _frameLines.Add(l);
    }

    public static void Ray(Vector3 from, Vector3 dir, Color c, float duration = 0f) => Line(from, from + dir, c, duration);

    public static void Arrow(Vector3 from, Vector3 to, Color c, float duration = 0f)
    {
        Line(from, to, c, duration);
        Vector3 d = to - from;
        float len = d.Length();
        if (len < 1e-4f) return;
        d /= len;
        Vector3 side = Mathf.Abs(d.Dot(Vector3.Up)) > 0.9f ? Vector3.Right : d.Cross(Vector3.Up).Normalized();
        float head = Mathf.Min(0.25f, len * 0.3f);
        Line(to, to - d * head + side * head * 0.5f, c, duration);
        Line(to, to - d * head - side * head * 0.5f, c, duration);
    }

    public static void Cross(Vector3 p, float size, Color c, float duration = 0f)
    {
        Line(p - Vector3.Right * size, p + Vector3.Right * size, c, duration);
        Line(p - Vector3.Up * size, p + Vector3.Up * size, c, duration);
        Line(p - Vector3.Forward * size, p + Vector3.Forward * size, c, duration);
    }

    public static void Circle(Vector3 center, Vector3 normal, float radius, Color c, int segments = 24, float duration = 0f)
    {
        normal = normal.Normalized();
        Vector3 t = Mathf.Abs(normal.Dot(Vector3.Up)) > 0.9f ? Vector3.Right : normal.Cross(Vector3.Up).Normalized();
        Vector3 b = normal.Cross(t);
        Vector3 prev = center + t * radius;
        for (int i = 1; i <= segments; i++)
        {
            float a = Mathf.Tau * i / segments;
            Vector3 p = center + (t * Mathf.Cos(a) + b * Mathf.Sin(a)) * radius;
            Line(prev, p, c, duration);
            prev = p;
        }
    }

    public static void Box(Transform3D xf, Vector3 halfExtents, Color c, float duration = 0f)
    {
        Vector3 h = halfExtents;
        Vector3[] p = new Vector3[8];
        for (int i = 0; i < 8; i++)
            p[i] = xf * new Vector3((i & 1) == 0 ? -h.X : h.X, (i & 2) == 0 ? -h.Y : h.Y, (i & 4) == 0 ? -h.Z : h.Z);
        int[] e = { 0,1, 2,3, 4,5, 6,7, 0,2, 1,3, 4,6, 5,7, 0,4, 1,5, 2,6, 3,7 };
        for (int i = 0; i < e.Length; i += 2) Line(p[e[i]], p[e[i + 1]], c, duration);
    }
}
