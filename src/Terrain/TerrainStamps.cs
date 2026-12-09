using System;
using Godot;
using Moto.DebugTools;

namespace Moto.Terrain;

/// <summary>
/// Procedural track features, mostly for testing the bike. Stamps are "free" (they don't use
/// the dirt stockpile) — they are a debug/dev tool, and later the basis for blueprint pieces
/// the excavator can be guided to build.
///
/// Each stamp is placed at an anchor transform: origin = start of the feature on the ground,
/// -Z = direction of travel.
/// </summary>
public static class TerrainStamps
{
    public static readonly string[] Kinds = { "kicker", "tabletop", "stepup", "roller", "whoops", "berm_left", "berm_right", "pad", "mudpit" };

    public static void Stamp(DeformableTerrain t, string kind, Transform3D anchor, float scale)
    {
        Vector3 fwd = -anchor.Basis.Z; fwd.Y = 0;
        fwd = fwd.LengthSquared() < 1e-4f ? Vector3.Forward : fwd.Normalized();
        Vector3 start = t.Snap(anchor.Origin);
        float s = scale;

        switch (kind.ToLowerInvariant())
        {
            case "kicker":
                Linear(t, start, fwd, 4.5f * s, 10f * s, u =>
                {
                    float L = 7f * s, H = 1.8f * s;
                    if (u < L) return H * Mathf.Pow(u / L, 1.5f);
                    return H * (1f - Smooth((u - L) / (3f * s)));
                });
                break;
            case "tabletop":
                Linear(t, start, fwd, 6f * s, 26f * s, u =>
                {
                    float L1 = 7f * s, T = 8f * s, L2 = 11f * s, H = 2.2f * s;
                    if (u < L1) return H * Mathf.Pow(u / L1, 1.3f);
                    if (u < L1 + T) return H;
                    return H * (1f - Smooth((u - L1 - T) / L2));
                });
                break;
            case "stepup":
                Linear(t, start, fwd, 6f * s, 24f * s, u =>
                {
                    float L = 6f * s, P = 12f * s, D = 6f * s, H = 2.0f * s;
                    if (u < L) return H * Mathf.Pow(u / L, 1.4f);
                    if (u < L + P) return H;
                    return H * (1f - Smooth((u - L - P) / D));
                });
                break;
            case "roller":
                Linear(t, start, fwd, 6f * s, 7f * s, u => 1.1f * s * 0.5f * (1f - Mathf.Cos(Mathf.Tau * u / (7f * s))));
                break;
            case "whoops":
            {
                float period = 3.6f * s; int n = 8;
                Linear(t, start, fwd, 5f * s, period * n, u => 0.6f * s * 0.5f * (1f - Mathf.Cos(Mathf.Tau * u / period)));
                break;
            }
            case "berm_left": Berm(t, start, fwd, -1, s); break;
            case "berm_right": Berm(t, start, fwd, +1, s); break;
            case "pad": Pad(t, start, fwd, 10f * s, 10f * s); break;
            case "mudpit": MudPit(t, start + fwd * 7f * s, 7f * s); break;
            default: throw new ArgumentException($"Unknown stamp '{kind}'. Kinds: {string.Join(", ", Kinds)}");
        }
        Dbg.Log($"Stamped {kind} at {start.X:0.0},{start.Z:0.0}");
    }

    private static float Smooth(float t) { t = Mathf.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

    /// <summary>A straight feature: height = profile(u) along travel, full across width, with soft shoulders.</summary>
    private static void Linear(DeformableTerrain t, Vector3 start, Vector3 fwd, float width, float length, Func<float, float> profile)
    {
        var d = t.Data;
        Vector3 right = fwd.Cross(Vector3.Up).Normalized();
        const float shoulder = 2.5f;
        float half = width * 0.5f;
        float baseH = start.Y;
        float reach = length + half + shoulder;
        if (!Bounds(t, start + fwd * length * 0.5f, reach, out int x0, out int z0, out int x1, out int z1)) return;

        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = d.VertexWorld(x, z);
            Vector3 rel = p - start; rel.Y = 0;
            float u = rel.Dot(fwd);
            float side = Mathf.Abs(rel.Dot(right));
            if (u < 0 || u > length || side > half + shoulder) continue;
            float sideF = side <= half ? 1f : 1f - Smooth((side - half) / shoulder);
            float h = profile(u) * sideF;
            Apply(d, x, z, baseH + h, h > 0.02f);
        }
        t.MarkDirty(x0, z0, x1, z1, true);
    }

    /// <summary>A 180° banked turn. dir = -1 turns left, +1 turns right.</summary>
    private static void Berm(DeformableTerrain t, Vector3 start, Vector3 fwd, int dir, float s)
    {
        var d = t.Data;
        Vector3 right = fwd.Cross(Vector3.Up).Normalized() * dir;
        float R = 11f * s, w = 5f * s, H = 2.0f * s, shoulder = 2.5f;
        Vector3 centre = start + right * R;
        float baseH = start.Y;
        Vector3 a0 = (start - centre).Normalized(); // angle 0 direction
        float rOut = R + w * 0.5f + shoulder;
        if (!Bounds(t, centre, rOut, out int x0, out int z0, out int x1, out int z1)) return;

        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = d.VertexWorld(x, z);
            Vector3 rel = p - centre; rel.Y = 0;
            float r = rel.Length();
            if (r < 0.01f || r > rOut) continue;
            Vector3 n = rel / r;
            // angle swept from start, in the turning direction, 0..PI
            float ang = Mathf.Atan2(a0.Cross(n).Y * -dir, a0.Dot(n));
            if (ang < -0.05f || ang > Mathf.Pi + 0.05f) continue;
            float endTaper = Smooth(Mathf.Min(ang, Mathf.Pi - ang) / 0.35f);
            float inner = R - w * 0.5f;
            float h;
            if (r < inner) continue;
            if (r <= R + w * 0.5f) h = H * Mathf.Pow((r - inner) / w, 1.6f);
            else h = H * (1f - Smooth((r - R - w * 0.5f) / shoulder));
            h *= endTaper;
            Apply(d, x, z, baseH + h, h > 0.02f);
        }
        t.MarkDirty(x0, z0, x1, z1, true);
    }

    /// <summary>Flat rectangle at the anchor height (start gate area etc).</summary>
    private static void Pad(DeformableTerrain t, Vector3 start, Vector3 fwd, float width, float length)
    {
        var d = t.Data;
        Vector3 right = fwd.Cross(Vector3.Up).Normalized();
        if (!Bounds(t, start + fwd * length * 0.5f, length + width, out int x0, out int z0, out int x1, out int z1)) return;
        const float shoulder = 3f;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = d.VertexWorld(x, z);
            Vector3 rel = p - start; rel.Y = 0;
            float u = rel.Dot(fwd), side = Mathf.Abs(rel.Dot(right));
            float du = Mathf.Max(0, Mathf.Max(-u, u - length)), ds = Mathf.Max(0, side - width * 0.5f);
            float dist = Mathf.Sqrt(du * du + ds * ds);
            if (dist > shoulder) continue;
            int i = d.Index(x, z);
            float k = 1f - Smooth(dist / shoulder);
            d.Height[i] = Mathf.Lerp(d.Height[i], start.Y, k);
            if (k > 0.5f) { d.Compaction[i] = 230; d.Grass[i] = 0; }
        }
        t.MarkDirty(x0, z0, x1, z1, true);
    }

    /// <summary>A shallow soaked bowl: loose, saturated soil for testing ruts, roost and mud handling.</summary>
    private static void MudPit(DeformableTerrain t, Vector3 centre, float radius)
    {
        var d = t.Data;
        if (!Bounds(t, centre, radius + 1f, out int x0, out int z0, out int x1, out int z1)) return;
        t.BakeDetail(x0, z0, x1, z1);
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = d.VertexWorld(x, z);
            float r = new Vector2(p.X - centre.X, p.Z - centre.Z).Length() / radius;
            if (r >= 1.1f) continue;
            int i = d.Index(x, z);
            float k = 1f - Smooth(r);
            d.Height[i] = Mathf.Lerp(d.Height[i], centre.Y - 0.35f, k * 0.9f);
            d.Moisture[i] = (byte)Math.Max(d.Moisture[i], (int)(255 * (1f - Smooth((r - 0.6f) / 0.5f))));
            if (r < 1f) { d.Compaction[i] = (byte)Math.Min(d.Compaction[i], (byte)60); d.Grass[i] = 0; }
        }
        t.MarkDirty(x0, z0, x1, z1, true);
    }

    private static void Apply(TerrainData d, int x, int z, float h, bool shaped)
    {
        int i = d.Index(x, z);
        if (h <= d.Height[i]) return;
        d.Height[i] = h;
        if (shaped) { d.Compaction[i] = 235; d.Grass[i] = 0; }
    }

    private static bool Bounds(DeformableTerrain t, Vector3 c, float r, out int x0, out int z0, out int x1, out int z1)
    {
        var d = t.Data;
        var g = d.ToGrid(c);
        float rc = r / d.CellSize;
        x0 = Math.Max(0, Mathf.FloorToInt(g.X - rc)); z0 = Math.Max(0, Mathf.FloorToInt(g.Y - rc));
        x1 = Math.Min(d.CellsX, Mathf.CeilToInt(g.X + rc)); z1 = Math.Min(d.CellsZ, Mathf.CeilToInt(g.Y + rc));
        return x0 <= x1 && z0 <= z1;
    }

    /// <summary>A small test loop near spawn so there's something to ride immediately.</summary>
    public static void StarterLayout(DeformableTerrain t)
    {
        Transform3D At(float x, float z, float yawDeg) =>
            new(Basis.FromEuler(new Vector3(0, Mathf.DegToRad(yawDeg), 0)), new Vector3(x, 0, z));

        Stamp(t, "pad", At(0, 6, 0), 1f);              // start area around spawn
        Stamp(t, "roller", At(0, -14, 0), 1f);
        Stamp(t, "tabletop", At(0, -32, 0), 1f);
        Stamp(t, "berm_left", At(0, -66, 0), 1f);       // turns back toward +Z, 22 m to the left
        Stamp(t, "whoops", At(-22, -60, 180), 1f);
        Stamp(t, "kicker", At(-22, -24, 180), 1f);
        Stamp(t, "berm_left", At(-22, 10, 180), 1f);    // back toward the start
        Stamp(t, "stepup", At(30, -10, 0), 1f);         // off to the side
        Stamp(t, "kicker", At(-55, 20, 90), 1.4f);     // big one, pointing -X
        Stamp(t, "mudpit", At(-38, 49, 0), 1f);         // mud bowl centred at (-38, 42)
    }
}
