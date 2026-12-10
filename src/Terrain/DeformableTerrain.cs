using System;
using System.Diagnostics;
using System.Linq;
using Godot;
using Moto.DebugTools;

namespace Moto.Terrain;

public enum TerrainView { Normal, Compaction, Grip, Contours, Slope, Grass, Moisture, Ruts }

/// <summary>
/// Runtime-deformable heightfield terrain for the player's track plot.
///
/// Why not Terrain3D for the playable area? See docs/ARCHITECTURE.md — short version:
/// digging is the core mechanic, so we need per-frame edits with exact volume accounting,
/// soil layers (compaction / grass) that feed tyre grip, slumping, and C#-native access.
/// Terrain3D is still a good fit for the distant scenery around the plot later.
///
/// All edit methods take world positions and return soil volume moved in m³ so the
/// excavator/economy can conserve dirt.
/// </summary>
public partial class DeformableTerrain : Node3D
{
    // ------------------------------------------------------------------ config
    [Export] public int CellsX = 512;
    [Export] public int CellsZ = 512;
    [Export] public float CellSize = 0.5f;
    [Export] public int ChunkCells = 32;
    [Export] public float BaseHeight = 4f;
    [Export] public int Seed = 1337;

    // Soil behaviour (cvars)
    public float LooseReposeDeg = 34f;
    public float PackedReposeDeg = 68f;
    public bool SlumpEnabled = true;
    public int SlumpIterations = 4;
    public float SlumpRate = 0.5f;
    public byte FreshCompaction = 25;
    public byte NaturalCompaction = 200;

    // Grip multipliers by surface (cvars)
    public float LooseGrip = 0.85f;
    public float PackedGrip = 1.10f;
    public float GrassGrip = 0.80f;

    // Tyre interaction (cvars)
    public bool WheelCompaction = true;
    public float CompactRate = 0.6f;
    public float GrassWearRate = 0.35f;
    public float MudGrip = 0.6f;

    // Tyre deformation (ruts, berms, roost) on the fine detail layer (cvars)
    public bool DeformEnabled = true;
    public float SinkLoose = 0.045f;      // m a 1000 N tyre sinks per pass into loose dry dirt
    public float SinkPacked = 0.002f;     // ... into hard-packed dirt
    public float SinkMud = 0.14f;         // ... into saturated mud
    public float RutMaxLoose = 0.10f;     // deepest rut (m) in loose dry dirt
    public float RutMaxPacked = 0.015f;
    public float RutMaxMud = 0.30f;
    public float TyreHalfWidth = 0.14f;   // half width of the pressed strip (tyre + sidewall bulge)
    public float ContactHalfLength = 0.15f;
    public float BermWidth = 0.2f;        // displaced soil piles up in this band beside the rut
    public float SpinDig = 0.6f;          // how much wheelspin digs compared to rolling
    public float SettleSpeed = 0.15f;     // m/s equivalent: a parked tyre slowly sinks into soft ground
    public float RoostPerSlip = 0.06f;    // share of displaced soil thrown back per m/s of wheelspin
    public float RoostMax = 0.7f;
    public float MudReposeDeg = 40f;      // rut walls in mud slump to this angle
    public float DetailViewDistance = 50f;

    // Surface shader (cvars). Puddles form where muddy ground sits in a rut.
    public bool ShaderEnabled = true;
    public float PuddleMoisture = 0.6f;   // moisture where puddles start to form
    public float PuddleDepth = 0.035f;    // rut depth (m) for a full puddle
    public float PuddleMaxSlopeDeg = 12f; // water runs off ground steeper than this (berm and ramp faces)
    public float WetRoughness = 0.7f;
    public float WetDarken = 0.12f;
    public float MudBumps = 0.35f;
    public float GlossPatches = 0.4f;
    public float PuddleRoughness = 0.14f;
    public float RippleStrength = 0.05f;

    public TerrainView View = TerrainView.Normal;
    public TerrainData Data { get; private set; }

    // ------------------------------------------------------------------ internals
    private TerrainChunk[] _chunks;
    private int _chunksX, _chunksZ;
    private bool[] _meshDirty, _colDirty, _lazyMeshDirty, _lazyColDirty, _wantHiRes;
    private ushort[] _quadDirty, _lazyQuadDirty; // which detail tiles of a hi-res chunk need redrawing
    private double _lazyTimer;
    private StandardMaterial3D _texturedMat, _debugMat;
    private ShaderMaterial _shaderMat;
    private readonly Random _rng = new();

    // Slump region: area recently touched by brushes that may still be settling.
    private int _sx0, _sz0, _sx1, _sz1;
    private bool _slumpActive;
    private double _slumpQuietTime;

    // Stats
    public double LastRebuildMs { get; private set; }
    public int LastRebuiltChunks { get; private set; }
    public double SessionDug, SessionDumped;

    /// <summary>Set by the game: where debug stamps/teleports should go (position + facing).</summary>
    public Func<Transform3D> AnchorProvider;

    public override void _Ready()
    {
        _texturedMat = MakeTexturedMaterial();
        _shaderMat = MakeShaderMaterial(_texturedMat.AlbedoTexture);
        _debugMat = new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 1f };
        Generate(Seed);
        RegisterDebug();
    }

    public override void _ExitTree() => Dbg.RemoveOwner(this);

    // ================================================================== creation

    public void Generate(int seed)
    {
        Seed = seed;
        var d = new TerrainData(CellsX, CellsZ, CellSize, new Vector3(-CellsX * CellSize * 0.5f, 0, -CellsZ * CellSize * 0.5f));
        var n1 = new FastNoiseLite { Seed = seed, Frequency = 0.012f, NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth, FractalOctaves = 3 };
        var n2 = new FastNoiseLite { Seed = seed + 1, Frequency = 0.03f, NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth, FractalOctaves = 2 };
        float half = Mathf.Min(d.SizeX, d.SizeZ) * 0.5f;

        for (int z = 0; z < d.VertsZ; z++)
        for (int x = 0; x < d.VertsX; x++)
        {
            Vector3 p = d.VertexWorld(x, z);
            float edge = Mathf.Max(Mathf.Abs(p.X), Mathf.Abs(p.Z)) / half;           // 0 centre .. 1 border
            float hills = Mathf.SmoothStep(0.55f, 1.0f, edge);
            float centre = Mathf.SmoothStep(30f, 60f, new Vector2(p.X, p.Z).Length()); // flat pad around spawn
            float h = BaseHeight
                    + n1.GetNoise2D(p.X, p.Z) * 1.2f * centre
                    + hills * hills * 14f * (0.65f + 0.35f * n2.GetNoise2D(p.X, p.Z));
            int i = d.Index(x, z);
            d.Height[i] = h;
            d.Compaction[i] = NaturalCompaction;
            d.Grass[i] = 255;
        }
        SetData(d);
    }

    public void SetData(TerrainData d)
    {
        Data = d;
        foreach (var c in GetChildren()) if (c is TerrainChunk) { RemoveChild(c); c.QueueFree(); }

        _chunksX = Mathf.CeilToInt((float)d.CellsX / ChunkCells);
        _chunksZ = Mathf.CeilToInt((float)d.CellsZ / ChunkCells);
        if (d.CellsX % ChunkCells != 0 || d.CellsZ % ChunkCells != 0)
            throw new Exception($"Terrain size {d.CellsX}x{d.CellsZ} must be a multiple of chunk size {ChunkCells}");

        _chunks = new TerrainChunk[_chunksX * _chunksZ];
        _meshDirty = new bool[_chunks.Length];
        _colDirty = new bool[_chunks.Length];
        _lazyMeshDirty = new bool[_chunks.Length];
        _lazyColDirty = new bool[_chunks.Length];
        _wantHiRes = new bool[_chunks.Length];
        _quadDirty = new ushort[_chunks.Length];
        _lazyQuadDirty = new ushort[_chunks.Length];
        for (int cz = 0; cz < _chunksZ; cz++)
        for (int cx = 0; cx < _chunksX; cx++)
        {
            var chunk = new TerrainChunk();
            chunk.Init(this, d, cx * ChunkCells, cz * ChunkCells, ChunkCells, CurrentMaterial());
            AddChild(chunk);
            int i = cz * _chunksX + cx;
            _chunks[i] = chunk;
            _meshDirty[i] = _colDirty[i] = true;
        }
        _slumpActive = false;
        RebuildDirty(false);
    }

    // ================================================================== per-frame

    public override void _Process(double delta)
    {
        if (_slumpActive && SlumpEnabled) RunSlump(delta);
        UpdateDetailLod();

        _lazyTimer -= delta;
        bool flushLazy = _lazyTimer <= 0;
        if (flushLazy) _lazyTimer = 0.12;
        RebuildDirty(flushLazy);
    }

    private void RebuildDirty(bool includeLazy)
    {
        var sw = Stopwatch.StartNew();
        int n = 0;
        for (int i = 0; i < _chunks.Length; i++)
        {
            bool mesh = _meshDirty[i] || (includeLazy && _lazyMeshDirty[i]);
            bool col = _colDirty[i] || (includeLazy && _lazyColDirty[i]);
            if (mesh)
            {
                ushort mask = (ushort)(_quadDirty[i] | (includeLazy ? _lazyQuadDirty[i] : 0));
                _chunks[i].RebuildMesh(_wantHiRes[i], mask);
                _quadDirty[i] = 0;
                if (includeLazy) _lazyQuadDirty[i] = 0;
            }
            if (col) _chunks[i].RebuildCollision();
            if (mesh || col) n++;
            _meshDirty[i] = _colDirty[i] = false;
            if (includeLazy) _lazyMeshDirty[i] = _lazyColDirty[i] = false;
        }
        if (n > 0) { LastRebuildMs = sw.Elapsed.TotalMilliseconds; LastRebuiltChunks = n; }
    }

    /// <summary>Chunks with tyre detail near the camera render at detail resolution (10 cm).</summary>
    private void UpdateDetailLod()
    {
        var cam = GetViewport()?.GetCamera3D();
        Vector3 cp = cam?.GlobalPosition ?? Vector3.Zero;
        bool tilesMatch = ChunkCells == TerrainData.DetailTileBase;
        float half = ChunkCells * CellSize * 0.5f;
        for (int cz = 0; cz < _chunksZ; cz++)
        for (int cx = 0; cx < _chunksX; cx++)
        {
            int i = cz * _chunksX + cx;
            bool want = false;
            if (tilesMatch && Data.TileHasDetail(cx, cz))
            {
                float mx = Data.Origin.X + (cx * ChunkCells) * CellSize + half, mz = Data.Origin.Z + (cz * ChunkCells) * CellSize + half;
                float dx = Mathf.Max(0f, Mathf.Abs(cp.X - mx) - half), dz = Mathf.Max(0f, Mathf.Abs(cp.Z - mz) - half);
                want = dx * dx + dz * dz < DetailViewDistance * DetailViewDistance;
            }
            if (want != _wantHiRes[i]) { _wantHiRes[i] = want; _meshDirty[i] = true; _quadDirty[i] = TerrainChunk.AllQuads; }
        }
    }

    public int HiResChunkCount => _wantHiRes.Count(b => b);

    /// <summary>Mark vertex range [x0..x1]×[z0..z1] dirty. Lazy = batched at ~8 Hz (tyre effects).</summary>
    public void MarkDirty(int x0, int z0, int x1, int z1, bool collision, bool lazy = false)
    {
        // Normals use neighbours, so widen by one vertex.
        int cx0 = Math.Clamp((x0 - 1) / ChunkCells, 0, _chunksX - 1);
        int cz0 = Math.Clamp((z0 - 1) / ChunkCells, 0, _chunksZ - 1);
        int cx1 = Math.Clamp((x1 + 1) / ChunkCells, 0, _chunksX - 1);
        int cz1 = Math.Clamp((z1 + 1) / ChunkCells, 0, _chunksZ - 1);
        int qc = ChunkCells / TerrainChunk.Quads;
        for (int cz = cz0; cz <= cz1; cz++)
        for (int cx = cx0; cx <= cx1; cx++)
        {
            int i = cz * _chunksX + cx;
            // Detail tiles of this chunk touched by [x0-1..x1+1] (normals and colours read neighbours).
            int lx0 = Math.Clamp((x0 - 1 - cx * ChunkCells) / qc, 0, TerrainChunk.Quads - 1), lx1 = Math.Clamp((x1 + 1 - cx * ChunkCells) / qc, 0, TerrainChunk.Quads - 1);
            int lz0 = Math.Clamp((z0 - 1 - cz * ChunkCells) / qc, 0, TerrainChunk.Quads - 1), lz1 = Math.Clamp((z1 + 1 - cz * ChunkCells) / qc, 0, TerrainChunk.Quads - 1);
            ushort mask = 0;
            for (int qz = lz0; qz <= lz1; qz++)
            for (int qx = lx0; qx <= lx1; qx++) mask |= (ushort)(1 << (qz * TerrainChunk.Quads + qx));
            if (lazy) { _lazyMeshDirty[i] = true; _lazyColDirty[i] |= collision; _lazyQuadDirty[i] |= mask; }
            else { _meshDirty[i] = true; _colDirty[i] |= collision; _quadDirty[i] |= mask; }
        }
    }

    public void MarkAllDirty()
    {
        for (int i = 0; i < _chunks.Length; i++) { _meshDirty[i] = _colDirty[i] = true; _quadDirty[i] = TerrainChunk.AllQuads; }
    }

    // ================================================================== queries

    /// <summary>Surface height including ruts and berms.</summary>
    public float HeightAt(Vector3 world) => Data.SampleSurface(world.X, world.Z);
    public Vector3 NormalAt(Vector3 world) => Data.SampleNormal(world);
    public Vector3 Snap(Vector3 world) => new(world.X, HeightAt(world), world.Z);

    /// <summary>Surface grip multiplier at a point (1 = nominal).</summary>
    /// <param name="mudWeight">How much of the mud penalty applies (the bike's drive grip can keep some of the dry grip).</param>
    public float GripAt(Vector3 world, float mudWeight = 1f)
    {
        float c = Data.SampleLayer(Data.Compaction, world);
        float g = Data.SampleLayer(Data.Grass, world);
        float m = Data.SampleLayer(Data.Moisture, world) * mudWeight;
        float dirt = Mathf.Lerp(LooseGrip, PackedGrip, c);
        return Mathf.Lerp(Mathf.Lerp(dirt, GrassGrip, g), MudGrip, m);
    }

    /// <summary>Analytic ray vs heightfield (no physics needed; works while paused).</summary>
    public bool Raycast(Vector3 from, Vector3 dir, float maxDist, out Vector3 hit)
    {
        hit = Vector3.Zero;
        dir = dir.Normalized();
        float step = CellSize * 0.5f;
        float prevT = 0f;
        bool prevAbove = from.Y >= HeightAt(from);
        for (float t = step; t <= maxDist; t += step)
        {
            Vector3 p = from + dir * t;
            if (!Data.Contains(p)) { prevT = t; continue; }
            bool above = p.Y >= HeightAt(p);
            if (prevAbove && !above)
            {
                float a = prevT, b = t;
                for (int i = 0; i < 10; i++)
                {
                    float m = (a + b) * 0.5f;
                    Vector3 q = from + dir * m;
                    if (q.Y >= HeightAt(q)) a = m; else b = m;
                }
                hit = from + dir * b;
                return true;
            }
            prevAbove = above;
            prevT = t;
        }
        return false;
    }

    // ================================================================== brushes
    // All radii in metres, rates in metres/second at the brush centre.

    private static float Falloff(float dist, float radius, float hardness)
    {
        float t = dist / radius;
        if (t >= 1f) return 0f;
        if (t <= hardness) return 1f;
        float u = (t - hardness) / (1f - hardness);
        return 1f - u * u * (3f - 2f * u);
    }

    private bool BrushRange(Vector3 c, float radius, out int x0, out int z0, out int x1, out int z1)
    {
        var g = Data.ToGrid(c);
        float r = radius / CellSize;
        x0 = Math.Max(0, Mathf.FloorToInt(g.X - r)); z0 = Math.Max(0, Mathf.FloorToInt(g.Y - r));
        x1 = Math.Min(Data.CellsX, Mathf.CeilToInt(g.X + r)); z1 = Math.Min(Data.CellsZ, Mathf.CeilToInt(g.Y + r));
        return x0 <= x1 && z0 <= z1;
    }

    /// <summary>Remove soil. Returns m³ removed.</summary>
    public float Dig(Vector3 center, float radius, float rate, float dt, float hardness = 0.35f)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return 0;
        BakeDetail(x0, z0, x1, z1);
        double removed = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            float h = Data.Height[i];
            float nh = Mathf.Max(Data.Bedrock, h - rate * dt * f);
            removed += h - nh;
            Data.Height[i] = nh;
            Loosen(i);
        }
        Touch(x0, z0, x1, z1);
        float v = (float)(removed * Data.CellArea);
        SessionDug += v;
        return v;
    }

    /// <summary>
    /// Excavator bucket cut: lower the ground toward <paramref name="floorY"/> (never below it) at
    /// up to <paramref name="rate"/> m/s at the centre, taking at most <paramref name="maxVolume"/> m³.
    /// Leaves loose, grass-free soil. Returns m³ removed.
    /// </summary>
    public float Scoop(Vector3 center, float radius, float floorY, float rate, float dt, float maxVolume, float hardness = 0.35f)
    {
        if (maxVolume <= 0f || !BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return 0f;
        BakeDetail(x0, z0, x1, z1);
        float floor = Mathf.Max(floorY, Data.Bedrock);
        double want = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            if (f <= 0) continue;
            want += Mathf.Clamp(Data.Height[Data.Index(x, z)] - floor, 0f, rate * dt * f);
        }
        want *= Data.CellArea;
        if (want <= 1e-9) return 0f;
        float scale = (float)Math.Min(1.0, maxVolume / want);
        double removed = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            float cut = Mathf.Clamp(Data.Height[i] - floor, 0f, rate * dt * f) * scale;
            if (cut <= 0f) continue;
            Data.Height[i] -= cut;
            removed += cut;
            Loosen(i);
        }
        Touch(x0, z0, x1, z1);
        float v = (float)(removed * Data.CellArea);
        SessionDug += v;
        return v;
    }

    /// <summary>
    /// Area (m²) a brush of this radius and hardness covers at full strength: a rate of
    /// <c>m³/s ÷ BrushArea</c> m/s moves about that many m³/s on flat ground.
    /// </summary>
    public static float BrushArea(float radius, float hardness = 0.35f)
    {
        const int n = 64;
        double a = 0;
        for (int k = 0; k < n; k++)
        {
            float r = (k + 0.5f) / n * radius;
            a += Falloff(r, radius, hardness) * Mathf.Tau * r * (radius / n);
        }
        return (float)a;
    }

    /// <summary>Add soil, limited by <paramref name="available"/> m³. Returns m³ used.</summary>
    public float Dump(Vector3 center, float radius, float rate, float dt, float available, float hardness = 0.35f)
    {
        if (available <= 0 || !BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return 0;
        BakeDetail(x0, z0, x1, z1);
        // First pass: how much would we add?
        double want = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            want += rate * dt * Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
        }
        want *= Data.CellArea;
        if (want <= 1e-9) return 0;
        float scale = (float)Math.Min(1.0, available / want);
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            Data.Height[i] += rate * dt * f * scale;
            Loosen(i);
        }
        Touch(x0, z0, x1, z1);
        float used = (float)(want * scale);
        SessionDumped += used;
        return used;
    }

    /// <summary>
    /// Move terrain toward <paramref name="target"/> height. Returns net m³ (positive = soil
    /// removed and available, negative = soil consumed). If <paramref name="available"/> runs out,
    /// filling stops but cutting continues.
    /// </summary>
    public float Flatten(Vector3 center, float radius, float target, float rate, float dt, float available, float hardness = 0.5f)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return 0;
        BakeDetail(x0, z0, x1, z1);
        double net = 0;
        double budget = available / Data.CellArea;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            float h = Data.Height[i];
            float nh = Mathf.MoveToward(h, Mathf.Max(target, Data.Bedrock), rate * dt * f);
            float dh = nh - h;
            if (dh > 0)
            {
                if (budget <= 0) continue;
                dh = (float)Math.Min(dh, budget);
                budget -= dh;
            }
            else budget -= dh; // cut soil becomes available immediately
            Data.Height[i] = h + dh;
            net -= dh;
            // Flattening with the bucket leaves a reasonably firm, grass-free surface.
            Data.Grass[i] = 0;
            Data.Compaction[i] = (byte)Math.Max(Data.Compaction[i], (byte)90);
        }
        Touch(x0, z0, x1, z1);
        return (float)(net * Data.CellArea);
    }

    /// <summary>Relax toward the local average. Volume-neutral (approximately).</summary>
    public void Smooth(Vector3 center, float radius, float strength, float dt, float hardness = 0.3f)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return;
        BakeDetail(x0, z0, x1, z1);
        int w = x1 - x0 + 1, hgt = z1 - z0 + 1;
        var tmp = new float[w * hgt];
        double before = 0, after = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            float avg = (Data.H(x - 1, z) + Data.H(x + 1, z) + Data.H(x, z - 1) + Data.H(x, z + 1) + Data.H(x, z) * 4f) / 8f;
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, hardness);
            float h = Data.H(x, z);
            tmp[(z - z0) * w + (x - x0)] = Mathf.Lerp(h, avg, Mathf.Clamp(strength * dt * f, 0, 1));
            before += h;
        }
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
            after += tmp[(z - z0) * w + (x - x0)];
        // Correct the tiny volume drift so smoothing never creates/destroys dirt.
        float corr = (float)((before - after) / (w * hgt));
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
            Data.Height[Data.Index(x, z)] = Mathf.Max(Data.Bedrock, tmp[(z - z0) * w + (x - x0)] + corr);
        MarkDirty(x0, z0, x1, z1, true);
    }

    /// <summary>
    /// Tamp the soil: raises compaction and settles it slightly (loses a little volume to compression).
    /// With <paramref name="settle"/> off only the compaction changes (excavator tracks rolling over).
    /// </summary>
    public void Pack(Vector3 center, float radius, float strength, float dt, bool settle = true)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return;
        if (!settle)
        {
            for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                Vector3 p = Data.VertexWorld(x, z);
                float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, 0.4f);
                if (f <= 0) continue;
                int i = Data.Index(x, z);
                float add = strength * dt * f * (1f - Data.Compaction[i] / 255f);
                Data.Compaction[i] = (byte)Mathf.Clamp(Data.Compaction[i] + StochasticRound(add * 255f), 0, 255);
            }
            MarkDirty(x0, z0, x1, z1, false, lazy: true);
            return;
        }
        BakeDetail(x0, z0, x1, z1);
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, 0.4f);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            float c = Data.Compaction[i] / 255f;
            float add = strength * dt * f * (1f - c);
            Data.Compaction[i] = (byte)Mathf.Clamp(Data.Compaction[i] + StochasticRound(add * 255f), 0, 255);
            Data.Height[i] = Mathf.Max(Data.Bedrock, Data.Height[i] - add * 0.05f); // ~5% settle from loose to packed
        }
        MarkDirty(x0, z0, x1, z1, true);
    }

    private void Loosen(int i)
    {
        Data.Compaction[i] = (byte)Math.Min(Data.Compaction[i], FreshCompaction);
        Data.Grass[i] = 0;
    }

    /// <summary>Mark an edited region dirty and let it settle (slump) for a while.</summary>
    private void Touch(int x0, int z0, int x1, int z1)
    {
        MarkDirty(x0, z0, x1, z1, true);
        if (!_slumpActive) { _sx0 = x0; _sz0 = z0; _sx1 = x1; _sz1 = z1; _slumpActive = true; }
        else { _sx0 = Math.Min(_sx0, x0); _sz0 = Math.Min(_sz0, z0); _sx1 = Math.Max(_sx1, x1); _sz1 = Math.Max(_sz1, z1); }
        _slumpQuietTime = 0;
    }

    // ================================================================== slumping (angle of repose)

    private void RunSlump(double delta)
    {
        int x0 = Math.Max(0, _sx0 - 3), z0 = Math.Max(0, _sz0 - 3);
        int x1 = Math.Min(Data.CellsX, _sx1 + 3), z1 = Math.Min(Data.CellsZ, _sz1 + 3);
        float tanLoose = Mathf.Tan(Mathf.DegToRad(LooseReposeDeg)) * CellSize;
        float tanPacked = Mathf.Tan(Mathf.DegToRad(PackedReposeDeg)) * CellSize;
        const float eps = 1e-4f;
        int mx0 = int.MaxValue, mz0 = int.MaxValue, mx1 = -1, mz1 = -1;

        bool guard = _bladeGuardUntil > Time.GetTicksMsec();
        for (int it = 0; it < SlumpIterations; it++)
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            int i = Data.Index(x, z);
            bool moved = false;
            if (x < x1 && !(guard && BladeBlocks(x, z, x + 1, z))) moved |= Relax(i, i + 1, tanLoose, tanPacked) > eps;
            if (z < z1 && !(guard && BladeBlocks(x, z, x, z + 1))) moved |= Relax(i, i + Data.VertsX, tanLoose, tanPacked) > eps;
            if (moved)
            {
                mx0 = Math.Min(mx0, x); mz0 = Math.Min(mz0, z);
                mx1 = Math.Max(mx1, x + 1); mz1 = Math.Max(mz1, z + 1);
            }
        }

        if (mx1 >= 0)
        {
            MarkDirty(mx0, mz0, mx1, mz1, true);
            _slumpQuietTime = 0;
            // Next frame, look around where soil actually moved (the slide can spread outward).
            _sx0 = mx0; _sz0 = mz0; _sx1 = mx1; _sz1 = mz1;
        }
        else
        {
            _slumpQuietTime += delta;
            if (_slumpQuietTime > 0.5) _slumpActive = false;
        }
    }

    // A working blade is a wall on both sides of the strip it cuts: the heap in front can't slump
    // back through it, and the dirt it's cutting can't slump back onto the floor it has left.
    private ulong _bladeGuardUntil;
    private Vector3 _bgMid, _bgF, _bgS;
    private float _bgHalfW;
    private const float BladeGuardFront = 0.2f, BladeGuardBack = -0.3f;   // m along from the edge: the strip it cuts

    private bool BladeBlocks(int ax, int az, int bx, int bz)
    {
        float wax = Data.Origin.X + ax * CellSize - _bgMid.X, waz = Data.Origin.Z + az * CellSize - _bgMid.Z;
        float wbx = Data.Origin.X + bx * CellSize - _bgMid.X, wbz = Data.Origin.Z + bz * CellSize - _bgMid.Z;
        float la = wax * _bgF.X + waz * _bgF.Z, lb = wbx * _bgF.X + wbz * _bgF.Z;
        if ((la > BladeGuardFront) == (lb > BladeGuardFront) && (la > BladeGuardBack) == (lb > BladeGuardBack)) return false;
        float ca = Mathf.Abs(wax * _bgS.X + waz * _bgS.Z), cb = Mathf.Abs(wbx * _bgS.X + wbz * _bgS.Z);
        return Mathf.Min(ca, cb) <= _bgHalfW;
    }

    private float Relax(int a, int b, float tanLoose, float tanPacked)
    {
        float ha = Data.Height[a], hb = Data.Height[b];
        float diff = ha - hb;
        int hi = diff > 0 ? a : b, lo = diff > 0 ? b : a;
        diff = Mathf.Abs(diff);
        float c = Mathf.Min(Data.Compaction[a], Data.Compaction[b]) / 255f;
        float maxDiff = Mathf.Lerp(tanLoose, tanPacked, c);
        if (diff <= maxDiff) return 0f;
        float move = (diff - maxDiff) * 0.5f * SlumpRate;
        Data.Height[hi] -= move;
        Data.Height[lo] += move;
        Data.Compaction[lo] = (byte)Math.Min(Data.Compaction[lo], FreshCompaction);
        Data.Grass[lo] = (byte)Math.Min(Data.Grass[lo], (byte)60);
        return move;
    }

    // ================================================================== tyre interaction

    /// <summary>What the soil under a tyre is doing, fed back into the bike's tyre model.</summary>
    public struct SoilContact
    {
        public float Sink;      // m the tyre is pressing in on this pass (drives rolling resistance)
        public float Moisture;  // 0..1
        public float Loose;     // 0 = hard pack, 1 = fresh loose dirt (for spray / dust)
        public float Grass;     // 0..1
    }

    /// <summary>Bake tyre detail into the base heights (exact) before a brush or stamp changes them.</summary>
    public void BakeDetail(int x0, int z0, int x1, int z1)
    {
        if (Data.BakeDetail(x0 - 1, z0 - 1, x1 + 1, z1 + 1)) MarkDirty(x0 - 2, z0 - 2, x1 + 2, z1 + 2, true);
    }

    private readonly System.Collections.Generic.List<(int dx, int dz, float w)> _foot = new(), _berm = new(), _splat = new();

    /// <summary>
    /// Called by each wheel every physics tick while in contact. Packs the soil and wears grass
    /// (base layers), and presses a rut into the fine detail layer: the tyre sinks by an amount
    /// set by the soil (loose/packed/mud) and load, the displaced soil piles up as berms beside the
    /// rut, and wheelspin throws some of it back as roost. Volume is conserved exactly.
    /// </summary>
    public SoilContact ApplyWheel(Vector3 contact, Vector3 heading, float loadN, float vLong, float slipSpeed, bool driven, float dt)
    {
        var r = new SoilContact();
        var g = Data.ToGrid(contact);
        int x = Mathf.RoundToInt(g.X), z = Mathf.RoundToInt(g.Y);
        if (!Data.InBounds(x, z)) return r;
        int i = Data.Index(x, z);
        float load = loadN / 1000f;
        float c = Data.SampleLayer(Data.Compaction, contact);
        float m = Data.SampleLayer(Data.Moisture, contact);
        float gr = Data.SampleLayer(Data.Grass, contact);
        r.Moisture = m;
        r.Loose = 1f - c;
        r.Grass = gr;

        if (WheelCompaction)
        {
            // Mud squishes rather than packs.
            int dc = StochasticRound(CompactRate * load * dt * (1f - c) * (1f - 0.85f * m) * 255f);
            if (dc > 0) Data.Compaction[i] = (byte)Math.Min(255, Data.Compaction[i] + dc);
            int dg = StochasticRound(GrassWearRate * (0.3f + slipSpeed) * (1f + 2f * m) * load * dt * 255f);
            if (dg > 0) Data.Grass[i] = (byte)Math.Max(0, Data.Grass[i] - dg);
            MarkDirty(x, z, x, z, false, lazy: true);
        }

        // Stay clear of the plot edge so berms and roost always land inside it.
        int margin = 6;
        if (!DeformEnabled || load < 0.01f || x < margin || z < margin || x > Data.CellsX - margin || z > Data.CellsZ - margin) return r;

        float soft = Mathf.Lerp(Mathf.Lerp(SinkLoose, SinkPacked, c), SinkMud, m) * (1f - 0.75f * gr * (1f - m));
        float maxDepth = Mathf.Lerp(Mathf.Lerp(RutMaxLoose, RutMaxPacked, c), RutMaxMud, m);
        float passSink = soft * load;
        // A tyre covers a point for ContactLength/|v|; wheelspin keeps digging; parked tyres settle.
        float rate = passSink * (Mathf.Abs(vLong) + SpinDig * slipSpeed + SettleSpeed) / (2f * ContactHalfLength);

        Vector3 hf = new(heading.X, 0f, heading.Z);
        hf = hf.LengthSquared() < 1e-4f ? Vector3.Forward : hf.Normalized();
        Vector3 sf = new(-hf.Z, 0f, hf.X);
        float dcs = Data.DetailCellSize;
        var gd = Data.ToDetailGrid(contact);
        int cdx = Mathf.RoundToInt(gd.X), cdz = Mathf.RoundToInt(gd.Y);
        float reach = TyreHalfWidth + BermWidth + ContactHalfLength;
        int rc = Mathf.CeilToInt(reach / dcs);

        _foot.Clear(); _berm.Clear();
        float bermSum = 0f, removed = 0f;
        float centreRoom = 0f;
        for (int dz = cdz - rc; dz <= cdz + rc; dz++)
        for (int dx = cdx - rc; dx <= cdx + rc; dx++)
        {
            Vector3 rel = Data.DetailVertexXZ(dx, dz) - new Vector3(contact.X, 0f, contact.Z);
            float l = Mathf.Abs(rel.Dot(sf)), sl = Mathf.Abs(rel.Dot(hf));
            if (sl > ContactHalfLength + 0.1f) continue;
            if (l < TyreHalfWidth && sl < ContactHalfLength)
            {
                float wl = 1f - (l / TyreHalfWidth) * (l / TyreHalfWidth);
                float ws = 1f - (sl / ContactHalfLength) * (sl / ContactHalfLength);
                _foot.Add((dx, dz, wl * ws));
            }
            else if (l >= TyreHalfWidth && l < TyreHalfWidth + BermWidth)
            {
                float u = (l - TyreHalfWidth) / BermWidth;     // 0 at the rut edge .. 1 outside
                float w = (1f - Mathf.Abs(u * 2f - 1f)) * (1f - Mathf.Clamp((sl - ContactHalfLength) / 0.1f, 0f, 1f));
                if (w > 0f) { _berm.Add((dx, dz, w)); bermSum += w; }
            }
        }
        if (_foot.Count == 0 || bermSum <= 0f) return r;

        foreach (var (dx, dz, w) in _foot)
        {
            ref float o = ref Data.DRef(dx, dz);
            float baseH = Data.SampleHeight(Data.Origin.X + dx * dcs, Data.Origin.Z + dz * dcs);
            float floor = Mathf.Max(-maxDepth, Data.Bedrock + 0.01f - baseH);
            float room = Mathf.Max(0f, o - floor);
            if (w > 0.8f) centreRoom = Mathf.Max(centreRoom, room);
            float d = Mathf.Min(rate * dt * w, room);
            o -= d;
            removed += d;
        }
        r.Sink = Mathf.Min(passSink, centreRoom);
        if (removed <= 0f) return r;

        // Roost: a spinning rear tyre throws part of the soil back.
        float roost = driven ? Mathf.Clamp(slipSpeed * RoostPerSlip, 0f, RoostMax) : 0f;
        float roostVol = 0f;
        if (roost > 0f)
        {
            float dist = 0.6f + (float)_rng.NextDouble() * (1.2f + slipSpeed * 0.08f);
            float lat = ((float)_rng.NextDouble() - 0.5f) * 0.8f;
            Vector3 p = contact - hf * dist + sf * lat;
            if (Splat(p, 0.18f))
            {
                roostVol = removed * roost;
                float sum = 0f;
                foreach (var e in _splat) sum += e.w;
                foreach (var (dx, dz, w) in _splat) Data.DRef(dx, dz) += roostVol * w / sum;
                MarkDetailDirty(p, 0.3f);
            }
        }
        float bermVol = removed - roostVol;
        foreach (var (dx, dz, w) in _berm) Data.DRef(dx, dz) += bermVol * w / bermSum;

        RelaxDetail(cdx - rc - 1, cdz - rc - 1, cdx + rc + 1, cdz + rc + 1, c, m);
        MarkDetailDirty(contact, reach + 0.2f);
        return r;
    }

    // ================================================================== tracks and blades

    public float TrackGrouserPitch = 0.4f;  // m between grouser bars pressed into the soil
    public float TrackBermWidth = 0.25f;    // displaced soil piles up in this band beside each track
    public float TrackGrassWear = 0.35f;    // grass worn away per track press

    /// <summary>
    /// Press one track's footprint (a <paramref name="halfLength"/> × <paramref name="halfWidth"/>
    /// rectangle along <paramref name="heading"/>) into the fine detail layer. The depth comes
    /// from the soil, like a tyre's deepest rut, × <paramref name="depthScale"/>; grouser bars,
    /// fixed in the world along the heading, press deeper. Pressing only ever lowers the surface
    /// to that depth, so pressing again in the same place does nothing. The displaced soil piles
    /// up beside the track, so volume is conserved exactly. Also wears grass away. Returns m³ moved.
    /// </summary>
    public float ApplyTrack(Vector3 center, Vector3 heading, float halfLength, float halfWidth, float depthScale)
    {
        var g = Data.ToGrid(center);
        float reach = Mathf.Sqrt(halfLength * halfLength + (halfWidth + TrackBermWidth) * (halfWidth + TrackBermWidth));
        int margin = Mathf.CeilToInt(reach / CellSize) + 3;
        if (g.X < margin || g.Y < margin || g.X > Data.CellsX - margin || g.Y > Data.CellsZ - margin) return 0f;
        Vector3 hf = new(heading.X, 0f, heading.Z);
        hf = hf.LengthSquared() < 1e-4f ? Vector3.Forward : hf.Normalized();
        Vector3 sf = new(-hf.Z, 0f, hf.X);

        // Base layer: wear grass off where the track runs.
        if (WheelCompaction && TrackGrassWear > 0f)
        {
            int r = Mathf.CeilToInt(reach / CellSize);
            int gx = Mathf.RoundToInt(g.X), gz = Mathf.RoundToInt(g.Y);
            for (int z = gz - r; z <= gz + r; z++)
            for (int x = gx - r; x <= gx + r; x++)
            {
                Vector3 rel = Data.VertexWorld(x, z) - center;
                if (Mathf.Abs(rel.X * hf.X + rel.Z * hf.Z) > halfLength || Mathf.Abs(rel.X * sf.X + rel.Z * sf.Z) > halfWidth + 0.1f) continue;
                int i = Data.Index(x, z);
                int dg = StochasticRound(TrackGrassWear * 255f);
                if (dg > 0 && Data.Grass[i] > 0) Data.Grass[i] = (byte)Math.Max(0, Data.Grass[i] - dg);
            }
            MarkDirty(gx - r, gz - r, gx + r, gz + r, false, lazy: true);
        }
        if (!DeformEnabled || depthScale <= 0f) return 0f;

        float c = Data.SampleLayer(Data.Compaction, center);
        float m = Data.SampleLayer(Data.Moisture, center);
        float gr = Data.SampleLayer(Data.Grass, center);
        float depth = Mathf.Lerp(Mathf.Lerp(RutMaxLoose, RutMaxPacked, c), RutMaxMud, m) * depthScale * (1f - 0.75f * gr * (1f - m));
        if (depth < 0.002f) return 0f;

        float dcs = Data.DetailCellSize;
        var gd = Data.ToDetailGrid(center);
        int cdx = Mathf.RoundToInt(gd.X), cdz = Mathf.RoundToInt(gd.Y);
        int rc = Mathf.CeilToInt(reach / dcs) + 1;
        _berm.Clear();
        float bermSum = 0f, removed = 0f;
        float pitch = Mathf.Max(0.1f, TrackGrouserPitch);
        for (int dz = cdz - rc; dz <= cdz + rc; dz++)
        for (int dx = cdx - rc; dx <= cdx + rc; dx++)
        {
            Vector3 p = Data.DetailVertexXZ(dx, dz);
            Vector3 rel = p - new Vector3(center.X, 0f, center.Z);
            float along = rel.Dot(hf), across = Mathf.Abs(rel.Dot(sf));
            if (Mathf.Abs(along) > halfLength) continue;
            if (across < halfWidth)
            {
                float phase = p.Dot(hf) / pitch;
                float bar = Mathf.Max(0f, Mathf.Cos((phase - Mathf.Floor(phase)) * Mathf.Tau));
                bar *= bar;
                float edge = 1f - 0.35f * Mathf.SmoothStep(0.7f, 1f, across / halfWidth);
                float end = 1f - 0.4f * Mathf.SmoothStep(0.8f, 1f, Mathf.Abs(along) / halfLength);
                float target = -depth * (0.7f + 0.6f * bar) * edge * end;
                float baseH = Data.SampleHeight(p.X, p.Z);
                target = Mathf.Max(target, Data.Bedrock + 0.01f - baseH);
                ref float o = ref Data.DRef(dx, dz);
                if (o > target) { removed += o - target; o = target; }
            }
            else if (across < halfWidth + TrackBermWidth)
            {
                float u = (across - halfWidth) / TrackBermWidth;
                float w = 1f - Mathf.Abs(u * 2f - 1f);
                if (w > 0f) { _berm.Add((dx, dz, w)); bermSum += w; }
            }
        }
        if (removed <= 0f) return 0f;
        if (bermSum <= 0f) return 0f; // can't happen with a positive berm width; nothing was moved anyway
        foreach (var (dx, dz, w) in _berm) Data.DRef(dx, dz) += removed * w / bermSum;
        RelaxDetail(cdx - rc - 1, cdz - rc - 1, cdx + rc + 1, cdz + rc + 1, c, m);
        MarkDetailDirty(center, reach + 0.3f);
        return removed * Data.DetailCellArea;
    }

    /// <summary>
    /// Dozer blade. The edge runs from <paramref name="left"/> to <paramref name="right"/> (world
    /// points; their Y is the edge height, so a tilted blade cuts a slope). Ground above the edge
    /// in a strip under the blade is cut down to it (the blade's hydraulics limit how fast the
    /// edge itself goes down), loosened, and
    /// pushed into a heap just ahead of the blade, or behind it when backing up
    /// (<paramref name="travel"/> &lt; 0). A heap that's already there is above the edge too, so
    /// it gets cut and carried along as the blade advances, spilling off the ends. Volume is
    /// conserved exactly. Returns the m³ moved this call and the m³ heaped up in front of the blade.
    /// </summary>
    public (float moved, float heap) Blade(Vector3 left, Vector3 right, Vector3 forward, float travel, float depositLength = 1.2f)
    {
        Vector3 hf = new(forward.X, 0f, forward.Z);
        hf = hf.LengthSquared() < 1e-4f ? Vector3.Forward : hf.Normalized();
        Vector3 span = new(right.X - left.X, 0f, right.Z - left.Z);
        float halfW = span.Length() * 0.5f;
        if (halfW < 0.1f) return (0f, 0f);
        Vector3 sf = span / (2f * halfW);
        Vector3 mid = (left + right) * 0.5f;
        mid.Y = 0f;
        float reach = halfW + depositLength + 1.5f;
        if (!BrushRange(mid, reach, out int x0, out int z0, out int x1, out int z1)) return (0f, 0f);
        // Keep the work inside the plot so the deposit always has somewhere to go.
        if (x0 < 2 || z0 < 2 || x1 > Data.CellsX - 2 || z1 > Data.CellsZ - 2) return (0f, 0f);

        float EdgeY(float acrossSigned) => Mathf.Max(Data.Bedrock, Mathf.Lerp(left.Y, right.Y, Mathf.Clamp((acrossSigned / halfW + 1f) * 0.5f, 0f, 1f)));
        // Deposit band: ahead of the blade (behind it when backing up), heaviest next to it.
        float d0 = travel >= 0f ? 0.3f : -0.4f - depositLength;
        const float spill = 0.25f;
        float DepositWeight(float along, float across)
        {
            if (Mathf.Abs(across) > halfW + spill || along < d0 || along > d0 + depositLength) return 0f;
            float t = travel >= 0f ? (along - d0) / depositLength : 1f - (along - d0) / depositLength;
            return (1f - 0.7f * t) * (Mathf.Abs(across) > halfW ? 0.4f : 1f);
        }
        double wsum = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 rel = Data.VertexWorld(x, z) - mid;
            wsum += DepositWeight(rel.X * hf.X + rel.Z * hf.Z, rel.X * sf.X + rel.Z * sf.Z);
        }
        if (wsum <= 0) return (0f, 0f);

        float cutFront = 0.2f + Mathf.Max(travel, 0f), cutBack = -0.3f + Mathf.Min(travel, 0f);
        bool InCut(float along, float across) => along >= cutBack && along <= cutFront && Mathf.Abs(across) <= halfW;
        // Anything to cut? Then bake the ruts and track marks into exactly the vertices this
        // changes (not the whole box: that would bake the fresh marks under the tracks every
        // tick, and the next press would sink them deeper).
        bool any = false;
        for (int z = z0; z <= z1 && !any; z++)
        for (int x = x0; x <= x1 && !any; x++)
        {
            Vector3 rel = Data.VertexWorld(x, z) - mid;
            float along = rel.X * hf.X + rel.Z * hf.Z, across = rel.X * sf.X + rel.Z * sf.Z;
            any = InCut(along, across) && Data.Height[Data.Index(x, z)] + 0.02f > EdgeY(across);
        }
        if (any)
        {
            bool baked = false;
            for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                Vector3 rel = Data.VertexWorld(x, z) - mid;
                float along = rel.X * hf.X + rel.Z * hf.Z, across = rel.X * sf.X + rel.Z * sf.Z;
                if (InCut(along, across) || DepositWeight(along, across) > 0f) baked |= Data.BakeDetail(x, z, x, z);
            }
            if (baked) MarkDirty(x0, z0, x1, z1, true);
        }

        double cut = 0;
        for (int z = z0; z <= z1 && any; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 rel = Data.VertexWorld(x, z) - mid;
            float along = rel.X * hf.X + rel.Z * hf.Z, across = rel.X * sf.X + rel.Z * sf.Z;
            if (!InCut(along, across)) continue;
            int i = Data.Index(x, z);
            float c = Data.Height[i] - EdgeY(across);
            if (c <= 0f) continue;
            Data.Height[i] -= c;
            cut += c;
            Loosen(i);
        }

        double heap = 0;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 rel = Data.VertexWorld(x, z) - mid;
            float along = rel.X * hf.X + rel.Z * hf.Z, across = rel.X * sf.X + rel.Z * sf.Z;
            int i = Data.Index(x, z);
            float w = DepositWeight(along, across);
            if (cut > 0 && w > 0f)
            {
                Data.Height[i] += (float)(cut * w / wsum);
                Loosen(i);
            }
            if (along > 0.2f && along < 0.3f + depositLength + 0.6f && Mathf.Abs(across) <= halfW + spill)
                heap += Mathf.Max(0f, Data.Height[i] - EdgeY(across));
        }
        if (cut > 0 || heap > 0)
        {
            _bgMid = mid; _bgF = hf; _bgS = sf; _bgHalfW = halfW;
            _bladeGuardUntil = Time.GetTicksMsec() + 150;
        }
        if (cut > 0) Touch(x0, z0, x1, z1);
        float moved = (float)(cut * Data.CellArea);
        return (moved, (float)(heap * Data.CellArea));
    }

    /// <summary>Collect a round splat of detail vertices (weights) around p into _splat. False if outside the safe area.</summary>
    private bool Splat(Vector3 p, float radius)
    {
        _splat.Clear();
        var g = Data.ToGrid(p);
        if (g.X < 6 || g.Y < 6 || g.X > Data.CellsX - 6 || g.Y > Data.CellsZ - 6) return false;
        var gd = Data.ToDetailGrid(p);
        int rc = Mathf.CeilToInt(radius / Data.DetailCellSize);
        int cx = Mathf.RoundToInt(gd.X), cz = Mathf.RoundToInt(gd.Y);
        for (int dz = cz - rc; dz <= cz + rc; dz++)
        for (int dx = cx - rc; dx <= cx + rc; dx++)
        {
            float d = (Data.DetailVertexXZ(dx, dz) - new Vector3(p.X, 0, p.Z)).Length() / radius;
            if (d < 1f) _splat.Add((dx, dz, 1f - d * d));
        }
        return _splat.Count > 0;
    }

    private float[] _relaxBase = new float[0];

    /// <summary>Slump rut walls and berms in a detail-vertex rectangle (moves offsets between neighbours: volume-neutral).</summary>
    private void RelaxDetail(int dx0, int dz0, int dx1, int dz1, float compaction, float moisture)
    {
        int w = dx1 - dx0 + 1, h = dz1 - dz0 + 1;
        if (_relaxBase.Length < w * h) _relaxBase = new float[w * h];
        float dcs = Data.DetailCellSize;
        for (int dz = dz0; dz <= dz1; dz++)
        for (int dx = dx0; dx <= dx1; dx++)
            _relaxBase[(dz - dz0) * w + (dx - dx0)] = Data.SampleHeight(Data.Origin.X + dx * dcs, Data.Origin.Z + dz * dcs);
        float repose = Mathf.Lerp(Mathf.Lerp(LooseReposeDeg, PackedReposeDeg, compaction), MudReposeDeg, moisture);
        float maxDiff = Mathf.Tan(Mathf.DegToRad(repose)) * dcs;
        for (int it = 0; it < 2; it++)
        for (int dz = dz0; dz <= dz1; dz++)
        for (int dx = dx0; dx <= dx1; dx++)
        {
            int a = (dz - dz0) * w + (dx - dx0);
            if (dx < dx1) RelaxPair(dx, dz, dx + 1, dz, _relaxBase[a], _relaxBase[a + 1], maxDiff);
            if (dz < dz1) RelaxPair(dx, dz, dx, dz + 1, _relaxBase[a], _relaxBase[a + w], maxDiff);
        }
    }

    private void RelaxPair(int ax, int az, int bx, int bz, float baseA, float baseB, float maxDiff)
    {
        float oa = Data.D(ax, az), ob = Data.D(bx, bz);
        if (oa == 0f && ob == 0f) return;
        // Only slump the steepness the ruts add. The base slope (a berm or ramp face built and
        // packed steeper than this soil's repose) is the base layer's business: if it counted
        // here, every tyre pass would shovel detail downhill, digging stepped holes up the face.
        float baseDiff = baseA - baseB;
        float lo = Mathf.Min(-maxDiff, baseDiff), hi = Mathf.Max(maxDiff, baseDiff);
        float diff = baseDiff + oa - ob;
        float excess = diff > hi ? diff - hi : diff < lo ? diff - lo : 0f;
        if (excess == 0f) return;
        float move = excess * 0.5f;
        Data.DRef(ax, az) -= move;
        Data.DRef(bx, bz) += move;
    }

    private void MarkDetailDirty(Vector3 p, float radius)
    {
        var g = Data.ToGrid(p);
        float rc = radius / CellSize + 1f;
        MarkDirty(Mathf.FloorToInt(g.X - rc), Mathf.FloorToInt(g.Y - rc), Mathf.CeilToInt(g.X + rc), Mathf.CeilToInt(g.Y + rc), false, lazy: true);
    }

    /// <summary>Wet (rate > 0) or dry (rate < 0) the soil. Water isn't soil: no volume change.</summary>
    public void Wet(Vector3 center, float radius, float rate, float dt)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return;
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Vector3 p = Data.VertexWorld(x, z);
            float f = Falloff(new Vector2(p.X - center.X, p.Z - center.Z).Length(), radius, 0.4f);
            if (f <= 0) continue;
            int i = Data.Index(x, z);
            Data.Moisture[i] = (byte)Mathf.Clamp(Data.Moisture[i] + StochasticRound(Mathf.Abs(rate) * dt * f * 255f) * Mathf.Sign(rate), 0, 255);
        }
        MarkDirty(x0, z0, x1, z1, false);
    }

    /// <summary>Deepest rut (m, positive) in the detail tiles, for tests and the watch HUD.</summary>
    public float DeepestRut()
    {
        float min = 0f;
        foreach (var t in Data.DetailTiles)
            if (t != null) foreach (float o in t) min = Mathf.Min(min, o);
        return -min;
    }

    private int StochasticRound(float v)
    {
        int whole = (int)v;
        return whole + (_rng.NextDouble() < v - whole ? 1 : 0);
    }

    // ================================================================== rendering

    private static readonly Color LooseCol = new(0.58f, 0.42f, 0.28f);
    private static readonly Color PackedCol = new(0.36f, 0.26f, 0.18f);
    private static readonly Color GrassCol = new(0.30f, 0.45f, 0.17f);
    private static readonly Color MudCol = new(0.20f, 0.14f, 0.09f);

    public Color VertexColor(int i, int x, int z)
    {
        float c = Data.Compaction[i] / 255f;
        float g = Data.Grass[i] / 255f;
        float h = Data.Height[i];
        switch (View)
        {
            case TerrainView.Compaction:
                return Heat(c);
            case TerrainView.Grip:
            {
                float grip = Mathf.Lerp(Mathf.Lerp(LooseGrip, PackedGrip, c), GrassGrip, g);
                return Heat(Mathf.InverseLerp(0.7f, 1.2f, grip));
            }
            case TerrainView.Contours:
            {
                float band = Mathf.PosMod(h, 0.5f) / 0.5f;
                float depth = Mathf.Clamp((h - Data.Bedrock) / (BaseHeight * 2f), 0, 1);
                var baseCol = Heat(depth);
                bool major = Mathf.PosMod(h, 2.5f) < 0.06f;
                return band < 0.07f || major ? baseCol.Darkened(major ? 0.8f : 0.5f) : baseCol;
            }
            case TerrainView.Slope:
            {
                float slope = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(Data.VertexNormal(x, z).Y, -1, 1)));
                float limit = Mathf.Lerp(LooseReposeDeg, PackedReposeDeg, c);
                return Heat(1f - Mathf.Clamp(slope / limit, 0, 1));
            }
            case TerrainView.Grass:
                return new Color(1 - g, g, 0.1f);
            case TerrainView.Moisture:
            {
                float m = Data.Moisture[i] / 255f;
                return new Color(0.85f - 0.75f * m, 0.8f - 0.5f * m, 0.4f + 0.6f * m);
            }
            case TerrainView.Ruts:
                return new Color(0.55f, 0.55f, 0.55f);
            default:
            {
                float m = Data.Moisture[i] / 255f;
                var dirt = LooseCol.Lerp(PackedCol, c).Lerp(MudCol, m * 0.85f);
                return dirt.Lerp(GrassCol, g * 0.95f * (1f - 0.6f * m));
            }
        }
    }

    /// <summary>Colour of a detail-resolution vertex: base colour shaded by the rut/berm offset.</summary>
    public Color DetailColor(Color baseCol, float offset)
    {
        if (View == TerrainView.Ruts)
        {
            float t = Mathf.Clamp(offset / 0.15f, -1f, 1f);
            return t < 0 ? new Color(0.55f + 0.45f * t, 0.55f + 0.2f * t, 0.55f - 0.45f * t) : new Color(0.55f + 0.45f * t, 0.55f - 0.2f * t, 0.55f - 0.45f * t);
        }
        if (View != TerrainView.Normal) return baseCol;
        // Pressed ruts are darker (smoothed, wet); thrown-up berms show fresh, lighter dirt.
        if (offset < 0f) return baseCol.Darkened(Mathf.Clamp(-offset * 3f, 0f, 0.35f));
        return baseCol.Lerp(LooseCol, Mathf.Clamp(offset * 6f, 0f, 0.5f));
    }

    /// <summary>0 = red, 0.5 = yellow, 1 = green.</summary>
    private static Color Heat(float t)
    {
        t = Mathf.Clamp(t, 0, 1);
        return t < 0.5f ? new Color(1, t * 2f, 0.1f) : new Color(1 - (t - 0.5f) * 2f, 1, 0.1f);
    }

    private Material CurrentMaterial() => View != TerrainView.Normal ? _debugMat : ShaderEnabled && _shaderMat != null ? _shaderMat : _texturedMat;

    /// <summary>The material the ground is drawn with right now (for tests and debug).</summary>
    public Material SurfaceMaterial => CurrentMaterial();

    /// <summary>
    /// How much standing water shows at a point (0..1): wet ground (moisture 0..1) sitting in a rut
    /// (<paramref name="offset"/> m below the base surface). Fed to the shader in UV2.y.
    /// </summary>
    /// <paramref name="baseUp"/> is the Y of the ground's normal under the rut (1 = flat): water
    /// runs off slopes steeper than <see cref="PuddleMaxSlopeDeg"/>.
    public float PuddleAt(float moisture, float offset, float baseUp = 1f)
    {
        float wet = Mathf.SmoothStep(PuddleMoisture, Mathf.Min(1f, PuddleMoisture + 0.25f), moisture);
        float deep = Mathf.SmoothStep(PuddleDepth * 0.6f, PuddleDepth, -offset);
        float steepCos = Mathf.Cos(Mathf.DegToRad(PuddleMaxSlopeDeg));
        float flatCos = Mathf.Cos(Mathf.DegToRad(PuddleMaxSlopeDeg * 0.5f));
        float flat = Mathf.SmoothStep(steepCos, flatCos, baseUp);
        return wet * deep * flat;
    }

    /// <summary>Most standing water anywhere on the plot's rut layer (debug / tests).</summary>
    public float MaxPuddle()
    {
        float best = 0f;
        int n = TerrainData.DetailTileN;
        for (int t = 0; t < Data.DetailTiles.Length; t++)
        {
            var tile = Data.DetailTiles[t];
            if (tile == null) continue;
            int tx = t % Data.TilesX, tz = t / Data.TilesX;
            for (int j = 0; j < n; j++)
            for (int k = 0; k < n; k++)
            {
                float o = tile[j * n + k];
                if (o > -PuddleDepth * 0.6f) continue;
                int dx = tx * n + k, dz = tz * n + j;
                Vector3 p = Data.DetailVertexXZ(dx, dz);
                float m = Data.SampleLayer(Data.Moisture, p);
                best = Mathf.Max(best, PuddleAt(m, o, Data.SampleNormal(p).Y));
            }
        }
        return best;
    }

    private void ApplyShaderParams()
    {
        if (_shaderMat == null) return;
        _shaderMat.SetShaderParameter("wet_roughness", WetRoughness);
        _shaderMat.SetShaderParameter("wet_darken", WetDarken);
        _shaderMat.SetShaderParameter("mud_bumps", MudBumps);
        _shaderMat.SetShaderParameter("gloss_patches", GlossPatches);
        _shaderMat.SetShaderParameter("puddle_roughness", PuddleRoughness);
        _shaderMat.SetShaderParameter("ripple_strength", RippleStrength);
    }

    private ShaderMaterial MakeShaderMaterial(Texture2D noise)
    {
        var shader = GD.Load<Shader>("res://shaders/terrain.gdshader");
        if (shader == null) { GD.PushWarning("terrain.gdshader missing: using the plain material"); return null; }
        var m = new ShaderMaterial { Shader = shader };
        m.SetShaderParameter("detail_noise", noise);
        m.SetShaderParameter("noise_scale", 0.35f);
        _shaderMat = m;
        ApplyShaderParams();
        return m;
    }

    public void SetView(TerrainView v)
    {
        View = v;
        var m = CurrentMaterial();
        foreach (var c in _chunks) c.SetMaterial(m);
        MarkAllDirty();
    }

    private static StandardMaterial3D MakeTexturedMaterial()
    {
        var noise = new FastNoiseLite { NoiseType = FastNoiseLite.NoiseTypeEnum.Cellular, Frequency = 0.08f, FractalOctaves = 3, FractalType = FastNoiseLite.FractalTypeEnum.Fbm };
        var tex = new NoiseTexture2D { Noise = noise, Width = 512, Height = 512, Seamless = true, GenerateMipmaps = true };
        // remap noise into a subtle 0.75..1.0 range so vertex colour still dominates
        var ramp = new Gradient();
        ramp.SetColor(0, new Color(0.72f, 0.72f, 0.72f));
        ramp.SetColor(1, new Color(1f, 1f, 1f));
        tex.ColorRamp = ramp;
        return new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            AlbedoTexture = tex,
            Uv1Triplanar = true,
            Uv1Scale = new Vector3(0.35f, 0.35f, 0.35f),
            Roughness = 0.95f,
        };
    }

    // ================================================================== save / load

    public const string TrackDir = "user://tracks";

    public static string TrackPath(string name) => $"{TrackDir}/{name}.track";

    public void SaveTrack(string name)
    {
        DirAccess.MakeDirRecursiveAbsolute(TrackDir);
        Data.Save(TrackPath(name));
    }

    public void LoadTrack(string name) => SetData(TerrainData.Load(TrackPath(name)));

    // ================================================================== debug

    private Transform3D Anchor() => AnchorProvider?.Invoke() ?? new Transform3D(Basis.Identity, Snap(Vector3.Zero));

    private void RegisterDebug()
    {
        Dbg.Enum("terrain.view", "View mode", Enum.GetNames<TerrainView>(), () => (int)View, v => SetView((TerrainView)v),
            "Colour the terrain by a data layer: compaction, grip, height contours, slope vs repose limit, grass.", this);

        Dbg.Action("terrain.layout", "Rebuild starter layout", () => { Generate(Seed); TerrainStamps.StarterLayout(this); }, "Regenerate and stamp the test features.", this);
        Dbg.Command("terrain.reset", "[seed]", "Regenerate the plot (no features).", a => Generate(a.Length > 0 ? Dbg.ParseInt(a[0]) : Seed), this, trainer: true, label: "Reset terrain (bare)");
        Dbg.Action("terrain.new_seed", "Reset with random seed", () => { Generate((int)GD.Randi()); TerrainStamps.StarterLayout(this); Dbg.Log($"seed {Seed}"); }, null, this);
        Dbg.Command("terrain.flatten_all", "[height]", "Flatten the whole plot.", a =>
        {
            float h = a.Length > 0 ? Dbg.ParseFloat(a[0]) : BaseHeight;
            Array.Fill(Data.Height, h);
            Data.ClearAllDetail();
            MarkAllDirty();
        }, this, trainer: true, label: "Flatten everything");

        foreach (var kind in TerrainStamps.Kinds)
        {
            string k = kind;
            Dbg.Action($"terrain.stamp_{k}", $"Stamp {k}", () => TerrainStamps.Stamp(this, k, Anchor(), 1f), $"Place a {k} at the build cursor / ahead of the bike.", this);
        }
        Dbg.Command("terrain.stamp", "<kind> [scale]", "Stamp a feature: " + string.Join(", ", TerrainStamps.Kinds), a =>
        {
            if (a.Length == 0) throw new ArgumentException("kind required: " + string.Join(", ", TerrainStamps.Kinds));
            TerrainStamps.Stamp(this, a[0], Anchor(), a.Length > 1 ? Dbg.ParseFloat(a[1]) : 1f);
        }, this);

        Dbg.Command("terrain.rut_face", "[slope_deg]", "Build a packed, soaked face (default 55°) to the right of the bike / cursor, roll tyres along it and report the ruts.", a =>
        {
            var (deep, high, vol) = TerrainStamps.RutFace(this, Anchor(), a.Length > 0 ? Dbg.ParseFloat(a[0]) : 55f, restore: false);
            Dbg.Log($"rut face: deepest {deep * 100f:0.0} cm, highest berm {high * 100f:0.0} cm, volume change {vol * 1000:0.000} L");
        }, this);

        Dbg.Command("terrain.save", "[name]", "Save the plot to user://tracks/<name>.track", a =>
        {
            string n = a.Length > 0 ? a[0] : "quicksave";
            SaveTrack(n);
            Dbg.Log($"Saved {ProjectSettings.GlobalizePath(TrackPath(n))}");
        }, this, trainer: true, label: "Quick save track");
        Dbg.Command("terrain.load", "[name]", "Load a saved plot.", a =>
        {
            string n = a.Length > 0 ? a[0] : "quicksave";
            LoadTrack(n);
            Dbg.Log($"Loaded {n}");
        }, this, trainer: true, label: "Quick load track");
        Dbg.Command("terrain.list", "", "List saved tracks.", _ =>
        {
            var files = DirAccess.GetFilesAt(TrackDir).Where(f => f.EndsWith(".track")).ToArray();
            Dbg.Log(files.Length == 0 ? "No saved tracks." : string.Join("\n", files.Select(f => "  " + f[..^6])));
        }, this);

        Dbg.Command("terrain.stats", "", "Volume and rebuild stats.", _ =>
        {
            Dbg.Log($"Plot {Data.SizeX}x{Data.SizeZ} m, {Data.VertsX * Data.VertsZ} verts, {_chunks.Length} chunks\n" +
                    $"Soil above bedrock: {Data.TotalVolume():0} m³   dug {SessionDug:0.0} m³ / dumped {SessionDumped:0.0} m³ this session\n" +
                    $"Last rebuild: {LastRebuiltChunks} chunks in {LastRebuildMs:0.00} ms");
        }, this, trainer: true, label: "Print stats");
        Dbg.Action("terrain.rebuild_all", "Force rebuild all chunks", MarkAllDirty, null, this);

        Dbg.Bool("terrain.slump", "Slumping", () => SlumpEnabled, v => SlumpEnabled = v, "Loose soil slides until it reaches its angle of repose.", this, persist: true);
        Dbg.Float("terrain.repose_loose", "Repose angle loose", () => LooseReposeDeg, v => LooseReposeDeg = v, 10, 80, 1, "Steepest stable slope for fresh dirt (deg).", this, persist: true);
        Dbg.Float("terrain.repose_packed", "Repose angle packed", () => PackedReposeDeg, v => PackedReposeDeg = v, 10, 89, 1, "Steepest stable slope for fully packed dirt (deg).", this, persist: true);
        Dbg.Int("terrain.slump_iterations", "Slump iterations", () => SlumpIterations, v => SlumpIterations = v, 1, 32, 1, null, this, persist: true);

        Dbg.Float("terrain.grip_loose", "Grip: loose dirt", () => LooseGrip, v => { LooseGrip = v; if (View == TerrainView.Grip) MarkAllDirty(); }, 0.2f, 2f, 0.05f, null, this, persist: true);
        Dbg.Float("terrain.grip_packed", "Grip: packed dirt", () => PackedGrip, v => { PackedGrip = v; if (View == TerrainView.Grip) MarkAllDirty(); }, 0.2f, 2f, 0.05f, null, this, persist: true);
        Dbg.Float("terrain.grip_grass", "Grip: grass", () => GrassGrip, v => { GrassGrip = v; if (View == TerrainView.Grip) MarkAllDirty(); }, 0.2f, 2f, 0.05f, null, this, persist: true);

        Dbg.Bool("terrain.wheel_compaction", "Tyres pack & wear", () => WheelCompaction, v => WheelCompaction = v, "Riding packs loose dirt and wears grass into a line.", this, persist: true);
        Dbg.Float("terrain.compact_rate", "Tyre compaction rate", () => CompactRate, v => CompactRate = v, 0, 5, 0.05f, null, this, persist: true);
        Dbg.Float("terrain.grass_wear", "Tyre grass wear rate", () => GrassWearRate, v => GrassWearRate = v, 0, 5, 0.05f, null, this, persist: true);
        Dbg.Bool("terrain.deform", "Tyre ruts", () => DeformEnabled, v => DeformEnabled = v, "Tyres press ruts into soft ground, push up berms and throw roost (10 cm detail layer).", this, persist: true);
        void Soil(string n, string label, Func<float> g, Action<float> st, float min, float max, float step, string help = null)
            => Dbg.Float("terrain." + n, label, g, st, min, max, step, help, this, persist: true, format: "0.###", category: "Terrain soil");
        Soil("sink_loose", "Sink: loose dirt (m)", () => SinkLoose, v => SinkLoose = v, 0, 0.3f, 0.005f, "How far a 1000 N tyre sinks per pass.");
        Soil("sink_packed", "Sink: packed dirt (m)", () => SinkPacked, v => SinkPacked = v, 0, 0.1f, 0.001f);
        Soil("sink_mud", "Sink: mud (m)", () => SinkMud, v => SinkMud = v, 0, 0.5f, 0.005f);
        Soil("rut_max_loose", "Max rut: loose (m)", () => RutMaxLoose, v => RutMaxLoose = v, 0, 0.5f, 0.01f);
        Soil("rut_max_packed", "Max rut: packed (m)", () => RutMaxPacked, v => RutMaxPacked = v, 0, 0.2f, 0.005f);
        Soil("rut_max_mud", "Max rut: mud (m)", () => RutMaxMud, v => RutMaxMud = v, 0, 0.5f, 0.01f, "Keep under ~0.4 or the bike bottoms out.");
        Soil("tyre_half_width", "Rut half width (m)", () => TyreHalfWidth, v => TyreHalfWidth = v, 0.05f, 0.4f, 0.01f);
        Soil("berm_width", "Rut berm width (m)", () => BermWidth, v => BermWidth = v, 0.05f, 0.6f, 0.01f);
        Soil("spin_dig", "Wheelspin dig", () => SpinDig, v => SpinDig = v, 0, 5, 0.05f, "How hard a spinning tyre digs compared to rolling.");
        Soil("settle_speed", "Parked settle", () => SettleSpeed, v => SettleSpeed = v, 0, 2, 0.05f, "A stopped tyre slowly sinks into soft ground.");
        Soil("roost_per_slip", "Roost per slip", () => RoostPerSlip, v => RoostPerSlip = v, 0, 0.5f, 0.01f, "Share of dug soil thrown back per m/s of wheelspin.");
        Soil("roost_max", "Roost max share", () => RoostMax, v => RoostMax = v, 0, 1, 0.05f);
        Soil("mud_repose", "Mud rut wall angle", () => MudReposeDeg, v => MudReposeDeg = v, 5, 85, 1);
        Soil("grip_mud", "Grip: mud", () => MudGrip, v => MudGrip = v, 0.1f, 2f, 0.05f);
        Soil("detail_view_distance", "Rut render distance (m)", () => DetailViewDistance, v => DetailViewDistance = v, 0, 300, 5, "Chunks with ruts closer than this render at 10 cm resolution.");
        Soil("track_grouser_pitch", "Track grouser spacing (m)", () => TrackGrouserPitch, v => TrackGrouserPitch = v, 0.1f, 1f, 0.02f, "Spacing of the bars machine tracks press into the soil.");
        Soil("track_berm_width", "Track berm width (m)", () => TrackBermWidth, v => TrackBermWidth = v, 0.05f, 0.8f, 0.01f, "Soil squeezed out by a track piles up in this band beside it.");
        Soil("track_grass_wear", "Track grass wear", () => TrackGrassWear, v => TrackGrassWear = v, 0f, 1f, 0.05f, "Grass worn away each time a track presses (0..1).");

        Dbg.Action("terrain.bake_ruts", "Bake ruts into terrain", () => { Data.BakeDetail(0, 0, Data.CellsX, Data.CellsZ); MarkAllDirty(); },
            "Move all rut/berm detail into the 0.5 m terrain (volume kept; fine shape lost).", this);
        Dbg.Command("terrain.wet", "[radius] [amount 0..1]", "Soak the ground at the build cursor / ahead of the bike (mud).", a =>
        {
            float rad = a.Length > 0 ? Dbg.ParseFloat(a[0]) : 4f, amt = a.Length > 1 ? Dbg.ParseFloat(a[1]) : 1f;
            Wet(Anchor().Origin, rad, amt, 1f);
        }, this, trainer: true, label: "Soak ground here (mud)");
        Dbg.Command("terrain.wet_all", "<0..1>", "Set moisture everywhere (0 = dry, 1 = mud).", a =>
        {
            Array.Fill(Data.Moisture, (byte)Mathf.Clamp(Dbg.ParseFloat(a[0]) * 255f, 0, 255)); MarkAllDirty();
        }, this);
        Dbg.Action("terrain.dry_all", "Dry the whole plot", () => { Array.Fill(Data.Moisture, (byte)0); MarkAllDirty(); }, null, this);
        Dbg.Bool("terrain.shader", "Mud & puddle shader", () => ShaderEnabled, v => { ShaderEnabled = v; if (_chunks != null) SetView(View); },
            "Wet sheen, lumpy mud and standing water in ruts. Off = the old plain material.", this, persist: true);
        void Look(string n, string label, Func<float> g, Action<float> st, float min, float max, float step, string help = null)
            => Dbg.Float("terrain." + n, label, g, v => { st(v); ApplyShaderParams(); }, min, max, step, help, this, persist: true, format: "0.###", category: "Terrain look");
        Look("wet_roughness", "Wet roughness", () => WetRoughness, v => WetRoughness = v, 0, 1, 0.02f, "Lower = shinier mud.");
        Look("wet_darken", "Wet darkening", () => WetDarken, v => WetDarken = v, 0, 1, 0.02f);
        Look("mud_bumps", "Mud lumpiness", () => MudBumps, v => MudBumps = v, 0, 3, 0.05f);
        Look("gloss_patches", "Shiny mud patches", () => GlossPatches, v => GlossPatches = v, 0, 1, 0.02f, "Wet mud glistens in patches.");
        Look("puddle_roughness", "Puddle roughness", () => PuddleRoughness, v => PuddleRoughness = v, 0, 1, 0.01f);
        Look("ripple", "Puddle ripples", () => RippleStrength, v => RippleStrength = v, 0, 1, 0.01f);
        Dbg.Float("terrain.puddle_moisture", "Puddles from moisture", () => PuddleMoisture, v => { PuddleMoisture = v; MarkAllDirty(); }, 0, 1, 0.05f,
            "Ruts hold water once the ground is at least this wet.", this, persist: true, format: "0.##", category: "Terrain look");
        Dbg.Float("terrain.puddle_depth", "Full puddle at rut depth (m)", () => PuddleDepth, v => { PuddleDepth = v; MarkAllDirty(); }, 0.005f, 0.3f, 0.005f,
            null, this, persist: true, format: "0.###", category: "Terrain look");
        Dbg.Float("terrain.puddle_max_slope", "Puddles up to slope (deg)", () => PuddleMaxSlopeDeg, v => { PuddleMaxSlopeDeg = v; MarkAllDirty(); }, 1f, 90f, 1f,
            "Ruts on ground steeper than this don't hold water (it runs off berm and ramp faces).", this, persist: true, format: "0", category: "Terrain look");
        Dbg.Watch("terrain.puddles", () => $"max {MaxPuddle():0.00}", this);
        Dbg.Watch("terrain.ruts", () => $"deepest {DeepestRut() * 100f:0.0} cm  hi-res chunks {HiResChunkCount}", this);
        Dbg.Action("terrain.pack_all", "Pack entire plot", () => { Array.Fill(Data.Compaction, (byte)255); MarkAllDirty(); }, null, this);
        Dbg.Action("terrain.loosen_all", "Loosen entire plot", () => { Array.Fill(Data.Compaction, FreshCompaction); MarkAllDirty(); }, null, this);
        Dbg.Action("terrain.regrow_grass", "Regrow all grass", () => { Array.Fill(Data.Grass, (byte)255); MarkAllDirty(); }, null, this);

        Dbg.Watch("terrain.rebuild", () => $"{LastRebuiltChunks} ch / {LastRebuildMs:0.0} ms", this);
        Dbg.Watch("terrain.slumping", () => _slumpActive ? $"yes ({_sx1 - _sx0}x{_sz1 - _sz0})" : "no", this);
    }
}
