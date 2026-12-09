using System;
using Godot;

namespace Moto.Terrain;

/// <summary>
/// Pure data for the deformable heightfield: no nodes, no rendering. Safe to unit-test,
/// serialize, or hand to a worker thread later.
///
/// Per vertex layers:
///   Height      metres (world Y)
///   Compaction  0..255  0 = loose fresh dirt, 255 = hard-packed. Affects grip, colour and how
///               steep a face can stand before it slumps.
///   Grass       0..255  255 = untouched grass. Any digging/dumping removes it; tyres wear it away.
/// </summary>
public sealed class TerrainData
{
    public readonly int CellsX, CellsZ;
    public readonly float CellSize;
    /// <summary>World position of vertex (0,0). Y is ignored.</summary>
    public Vector3 Origin;
    /// <summary>Nothing can be dug below this height (bedrock / hardpan).</summary>
    public float Bedrock;

    public readonly float[] Height;
    public readonly byte[] Compaction;
    public readonly byte[] Grass;

    public int VertsX => CellsX + 1;
    public int VertsZ => CellsZ + 1;
    public float SizeX => CellsX * CellSize;
    public float SizeZ => CellsZ * CellSize;
    public float CellArea => CellSize * CellSize;

    public TerrainData(int cellsX, int cellsZ, float cellSize, Vector3 origin, float bedrock = 0f)
    {
        CellsX = cellsX; CellsZ = cellsZ; CellSize = cellSize; Origin = origin; Bedrock = bedrock;
        int n = (cellsX + 1) * (cellsZ + 1);
        Height = new float[n];
        Compaction = new byte[n];
        Grass = new byte[n];
    }

    public int Index(int x, int z) => z * VertsX + x;
    public bool InBounds(int x, int z) => x >= 0 && z >= 0 && x < VertsX && z < VertsZ;

    public float H(int x, int z)
    {
        x = Math.Clamp(x, 0, CellsX); z = Math.Clamp(z, 0, CellsZ);
        return Height[z * VertsX + x];
    }

    public Vector3 VertexWorld(int x, int z) => new(Origin.X + x * CellSize, H(x, z), Origin.Z + z * CellSize);

    /// <summary>World XZ → continuous grid coordinates.</summary>
    public Vector2 ToGrid(Vector3 world) => new((world.X - Origin.X) / CellSize, (world.Z - Origin.Z) / CellSize);

    public bool Contains(Vector3 world)
    {
        var g = ToGrid(world);
        return g.X >= 0 && g.Y >= 0 && g.X <= CellsX && g.Y <= CellsZ;
    }

    /// <summary>
    /// Height at a world position, interpolated over the same two triangles per cell that the
    /// render mesh and collision use, so it matches exactly what the bike drives on.
    /// </summary>
    public float SampleHeight(float worldX, float worldZ)
    {
        float gx = Mathf.Clamp((worldX - Origin.X) / CellSize, 0f, CellsX - 1e-4f);
        float gz = Mathf.Clamp((worldZ - Origin.Z) / CellSize, 0f, CellsZ - 1e-4f);
        int x = (int)gx, z = (int)gz;
        float fx = gx - x, fz = gz - z;
        float h00 = H(x, z), h10 = H(x + 1, z), h01 = H(x, z + 1), h11 = H(x + 1, z + 1);
        // Diagonal runs from (x+1,z) to (x,z+1) — see TerrainChunk triangle order.
        if (fx + fz <= 1f) return h00 + (h10 - h00) * fx + (h01 - h00) * fz;
        return h11 + (h01 - h11) * (1f - fx) + (h10 - h11) * (1f - fz);
    }

    public float SampleHeight(Vector3 world) => SampleHeight(world.X, world.Z);

    /// <summary>Smooth normal from central differences (used for rendering and gameplay).</summary>
    public Vector3 VertexNormal(int x, int z)
    {
        float hl = H(x - 1, z), hr = H(x + 1, z), hd = H(x, z - 1), hu = H(x, z + 1);
        return new Vector3(hl - hr, 2f * CellSize, hd - hu).Normalized();
    }

    public Vector3 SampleNormal(Vector3 world)
    {
        float e = CellSize * 0.5f;
        float hl = SampleHeight(world.X - e, world.Z), hr = SampleHeight(world.X + e, world.Z);
        float hd = SampleHeight(world.X, world.Z - e), hu = SampleHeight(world.X, world.Z + e);
        return new Vector3(hl - hr, 2f * e, hd - hu).Normalized();
    }

    /// <summary>Bilinear sample of a byte layer at a world position, 0..1.</summary>
    public float SampleLayer(byte[] layer, Vector3 world)
    {
        var g = ToGrid(world);
        float gx = Mathf.Clamp(g.X, 0, CellsX - 1e-4f), gz = Mathf.Clamp(g.Y, 0, CellsZ - 1e-4f);
        int x = (int)gx, z = (int)gz;
        float fx = gx - x, fz = gz - z;
        float a = Mathf.Lerp(layer[Index(x, z)], layer[Index(x + 1, z)], fx);
        float b = Mathf.Lerp(layer[Index(x, z + 1)], layer[Index(x + 1, z + 1)], fx);
        return Mathf.Lerp(a, b, fz) / 255f;
    }

    /// <summary>Total soil volume above bedrock in m³ (for conservation checks).</summary>
    public double TotalVolume()
    {
        double v = 0;
        foreach (float h in Height) v += Math.Max(0f, h - Bedrock);
        return v * CellArea;
    }

    // ------------------------------------------------------------------ serialization

    private const string Magic = "MOTOTRK1";
    private const int Version = 1;

    public void Save(string path)
    {
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Write);
        if (f == null) throw new Exception($"Cannot write {path}: {FileAccess.GetOpenError()}");
        f.StoreBuffer(System.Text.Encoding.ASCII.GetBytes(Magic));
        f.Store32(Version);
        f.Store32((uint)CellsX); f.Store32((uint)CellsZ);
        f.StoreFloat(CellSize); f.StoreFloat(Origin.X); f.StoreFloat(Origin.Z); f.StoreFloat(Bedrock);
        var bytes = new byte[Height.Length * 4];
        Buffer.BlockCopy(Height, 0, bytes, 0, bytes.Length);
        f.StoreBuffer(bytes);
        f.StoreBuffer(Compaction);
        f.StoreBuffer(Grass);
    }

    public static TerrainData Load(string path)
    {
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f == null) throw new Exception($"Cannot read {path}: {FileAccess.GetOpenError()}");
        string magic = System.Text.Encoding.ASCII.GetString(f.GetBuffer(Magic.Length));
        if (magic != Magic) throw new Exception($"{path} is not a track file");
        uint version = f.Get32();
        if (version != Version) throw new Exception($"Unsupported track version {version}");
        int cx = (int)f.Get32(), cz = (int)f.Get32();
        float cs = f.GetFloat(); float ox = f.GetFloat(); float oz = f.GetFloat(); float bedrock = f.GetFloat();
        var d = new TerrainData(cx, cz, cs, new Vector3(ox, 0, oz), bedrock);
        var bytes = f.GetBuffer(d.Height.Length * 4);
        Buffer.BlockCopy(bytes, 0, d.Height, 0, bytes.Length);
        Array.Copy(f.GetBuffer(d.Compaction.Length), d.Compaction, d.Compaction.Length);
        Array.Copy(f.GetBuffer(d.Grass.Length), d.Grass, d.Grass.Length);
        return d;
    }
}
