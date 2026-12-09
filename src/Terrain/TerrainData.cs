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
///   Moisture    0..255  0 = dry, 255 = saturated mud. Softer soil, deeper ruts, less grip.
///
/// Plus a fine "rut" detail layer: height offsets on a grid <see cref="DetailSub"/>× finer than
/// the base grid (10 cm with 0.5 m cells), stored in sparse tiles that only exist where tyres
/// have deformed the ground. Surface height = base height + detail offset. Detail offsets are
/// real soil: they count in <see cref="TotalVolume"/> and are baked into the base heights
/// before any brush edit, so volume is always conserved.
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
    public readonly byte[] Moisture;

    // ---- detail (rut) layer
    public const int DetailSub = 5;          // detail cells per base cell
    public const int DetailTileBase = 32;    // base cells per detail tile (matches the render chunk)
    public const int DetailTileN = DetailSub * DetailTileBase; // detail verts per tile side
    public readonly int TilesX, TilesZ;
    /// <summary>Per tile: DetailTileN² offsets in metres, or null where the ground is untouched.</summary>
    public readonly float[][] DetailTiles;
    public float DetailCellSize => CellSize / DetailSub;
    public float DetailCellArea => DetailCellSize * DetailCellSize;
    public int DetailVertsX => CellsX * DetailSub + 1;
    public int DetailVertsZ => CellsZ * DetailSub + 1;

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
        Moisture = new byte[n];
        TilesX = (cellsX + DetailTileBase - 1) / DetailTileBase;
        TilesZ = (cellsZ + DetailTileBase - 1) / DetailTileBase;
        DetailTiles = new float[TilesX * TilesZ][];
    }

    // ------------------------------------------------------------------ detail layer

    /// <summary>Detail offset at detail vertex (dx, dz); 0 outside the plot or in untouched tiles.</summary>
    public float D(int dx, int dz)
    {
        if (dx < 0 || dz < 0) return 0f;
        int tx = dx / DetailTileN, tz = dz / DetailTileN;
        if (tx >= TilesX || tz >= TilesZ) return 0f;
        var t = DetailTiles[tz * TilesX + tx];
        return t == null ? 0f : t[(dz - tz * DetailTileN) * DetailTileN + (dx - tx * DetailTileN)];
    }

    /// <summary>Writable detail vertex. Only for interior vertices (callers keep 1 base cell from the edge).</summary>
    public ref float DRef(int dx, int dz)
    {
        int tx = dx / DetailTileN, tz = dz / DetailTileN;
        ref var t = ref DetailTiles[tz * TilesX + tx];
        t ??= new float[DetailTileN * DetailTileN];
        return ref t[(dz - tz * DetailTileN) * DetailTileN + (dx - tx * DetailTileN)];
    }

    public bool TileHasDetail(int tx, int tz) => tx >= 0 && tz >= 0 && tx < TilesX && tz < TilesZ && DetailTiles[tz * TilesX + tx] != null;

    /// <summary>World XZ → continuous detail grid coordinates.</summary>
    public Vector2 ToDetailGrid(Vector3 world) => new((world.X - Origin.X) / DetailCellSize, (world.Z - Origin.Z) / DetailCellSize);

    public Vector3 DetailVertexXZ(int dx, int dz) => new(Origin.X + dx * DetailCellSize, 0f, Origin.Z + dz * DetailCellSize);

    /// <summary>Bilinear detail offset at a world position.</summary>
    public float SampleDetail(float worldX, float worldZ)
    {
        float gx = (worldX - Origin.X) / DetailCellSize, gz = (worldZ - Origin.Z) / DetailCellSize;
        int x = Mathf.FloorToInt(gx), z = Mathf.FloorToInt(gz);
        float fx = gx - x, fz = gz - z;
        float a = Mathf.Lerp(D(x, z), D(x + 1, z), fx);
        float b = Mathf.Lerp(D(x, z + 1), D(x + 1, z + 1), fx);
        return Mathf.Lerp(a, b, fz);
    }

    /// <summary>Gradient (dh/dx, dh/dz) of the detail layer at a world position.</summary>
    public Vector2 SampleDetailGradient(float worldX, float worldZ)
    {
        float e = DetailCellSize;
        return new Vector2(SampleDetail(worldX + e, worldZ) - SampleDetail(worldX - e, worldZ),
                           SampleDetail(worldX, worldZ + e) - SampleDetail(worldX, worldZ - e)) / (2f * e);
    }

    /// <summary>Base + detail: the surface the tyres actually ride on.</summary>
    public float SampleSurface(float worldX, float worldZ) => SampleHeight(worldX, worldZ) + SampleDetail(worldX, worldZ);

    /// <summary>
    /// Move all detail offsets whose nearest base vertex lies in [x0..x1]×[z0..z1] into those base
    /// heights and clear them. Exactly volume-neutral. Returns true if anything was baked.
    /// </summary>
    public bool BakeDetail(int x0, int z0, int x1, int z1)
    {
        x0 = Math.Max(0, x0); z0 = Math.Max(0, z0); x1 = Math.Min(CellsX, x1); z1 = Math.Min(CellsZ, z1);
        int half = DetailSub / 2;
        int dx0 = Math.Max(0, x0 * DetailSub - half), dz0 = Math.Max(0, z0 * DetailSub - half);
        int dx1 = Math.Min(DetailVertsX - 1, x1 * DetailSub + half), dz1 = Math.Min(DetailVertsZ - 1, z1 * DetailSub + half);
        bool any = false;
        float k = DetailCellArea / CellArea;
        for (int tz = dz0 / DetailTileN; tz <= Math.Min(TilesZ - 1, dz1 / DetailTileN); tz++)
        for (int tx = dx0 / DetailTileN; tx <= Math.Min(TilesX - 1, dx1 / DetailTileN); tx++)
        {
            var t = DetailTiles[tz * TilesX + tx];
            if (t == null) continue;
            int ax = Math.Max(dx0, tx * DetailTileN), bx = Math.Min(dx1, tx * DetailTileN + DetailTileN - 1);
            int az = Math.Max(dz0, tz * DetailTileN), bz = Math.Min(dz1, tz * DetailTileN + DetailTileN - 1);
            for (int dz = az; dz <= bz; dz++)
            for (int dx = ax; dx <= bx; dx++)
            {
                ref float o = ref t[(dz - tz * DetailTileN) * DetailTileN + (dx - tx * DetailTileN)];
                if (o == 0f) continue;
                int bxv = (dx + half) / DetailSub, bzv = (dz + half) / DetailSub;
                Height[Index(Math.Clamp(bxv, 0, CellsX), Math.Clamp(bzv, 0, CellsZ))] += o * k;
                o = 0f;
                any = true;
            }
        }
        return any;
    }

    public void ClearAllDetail() => Array.Clear(DetailTiles);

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
        double d = 0;
        foreach (var t in DetailTiles)
            if (t != null) foreach (float o in t) d += o;
        return v * CellArea + d * DetailCellArea;
    }

    // ------------------------------------------------------------------ serialization

    private const string Magic = "MOTOTRK1";
    private const int Version = 2; // 2: + moisture layer and rut detail tiles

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
        f.StoreBuffer(Moisture);
        int tiles = 0;
        foreach (var t in DetailTiles) if (t != null) tiles++;
        f.Store32((uint)tiles);
        var tb = new byte[DetailTileN * DetailTileN * 4];
        for (int i = 0; i < DetailTiles.Length; i++)
        {
            if (DetailTiles[i] == null) continue;
            f.Store32((uint)i);
            Buffer.BlockCopy(DetailTiles[i], 0, tb, 0, tb.Length);
            f.StoreBuffer(tb);
        }
    }

    public static TerrainData Load(string path)
    {
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f == null) throw new Exception($"Cannot read {path}: {FileAccess.GetOpenError()}");
        string magic = System.Text.Encoding.ASCII.GetString(f.GetBuffer(Magic.Length));
        if (magic != Magic) throw new Exception($"{path} is not a track file");
        uint version = f.Get32();
        if (version < 1 || version > Version) throw new Exception($"Unsupported track version {version}");
        int cx = (int)f.Get32(), cz = (int)f.Get32();
        float cs = f.GetFloat(); float ox = f.GetFloat(); float oz = f.GetFloat(); float bedrock = f.GetFloat();
        var d = new TerrainData(cx, cz, cs, new Vector3(ox, 0, oz), bedrock);
        var bytes = f.GetBuffer(d.Height.Length * 4);
        Buffer.BlockCopy(bytes, 0, d.Height, 0, bytes.Length);
        Array.Copy(f.GetBuffer(d.Compaction.Length), d.Compaction, d.Compaction.Length);
        Array.Copy(f.GetBuffer(d.Grass.Length), d.Grass, d.Grass.Length);
        if (version >= 2)
        {
            Array.Copy(f.GetBuffer(d.Moisture.Length), d.Moisture, d.Moisture.Length);
            int tiles = (int)f.Get32();
            for (int k = 0; k < tiles; k++)
            {
                int i = (int)f.Get32();
                var t = new float[DetailTileN * DetailTileN];
                Buffer.BlockCopy(f.GetBuffer(t.Length * 4), 0, t, 0, t.Length * 4);
                d.DetailTiles[i] = t;
            }
        }
        return d;
    }
}
