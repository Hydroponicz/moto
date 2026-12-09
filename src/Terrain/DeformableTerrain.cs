using System;
using System.Diagnostics;
using System.Linq;
using Godot;
using Moto.DebugTools;

namespace Moto.Terrain;

public enum TerrainView { Normal, Compaction, Grip, Contours, Slope, Grass }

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
    public bool RutsEnabled = false;
    public float RutRate = 0.004f;

    public TerrainView View = TerrainView.Normal;
    public TerrainData Data { get; private set; }

    // ------------------------------------------------------------------ internals
    private TerrainChunk[] _chunks;
    private int _chunksX, _chunksZ;
    private bool[] _meshDirty, _colDirty, _lazyMeshDirty, _lazyColDirty;
    private double _lazyTimer;
    private StandardMaterial3D _texturedMat, _debugMat;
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
            if (mesh) _chunks[i].RebuildMesh();
            if (col) _chunks[i].RebuildCollision();
            if (mesh || col) n++;
            _meshDirty[i] = _colDirty[i] = false;
            if (includeLazy) _lazyMeshDirty[i] = _lazyColDirty[i] = false;
        }
        if (n > 0) { LastRebuildMs = sw.Elapsed.TotalMilliseconds; LastRebuiltChunks = n; }
    }

    /// <summary>Mark vertex range [x0..x1]×[z0..z1] dirty. Lazy = batched at ~8 Hz (tyre effects).</summary>
    public void MarkDirty(int x0, int z0, int x1, int z1, bool collision, bool lazy = false)
    {
        // Normals use neighbours, so widen by one vertex.
        int cx0 = Math.Clamp((x0 - 1) / ChunkCells, 0, _chunksX - 1);
        int cz0 = Math.Clamp((z0 - 1) / ChunkCells, 0, _chunksZ - 1);
        int cx1 = Math.Clamp((x1 + 1) / ChunkCells, 0, _chunksX - 1);
        int cz1 = Math.Clamp((z1 + 1) / ChunkCells, 0, _chunksZ - 1);
        for (int cz = cz0; cz <= cz1; cz++)
        for (int cx = cx0; cx <= cx1; cx++)
        {
            int i = cz * _chunksX + cx;
            if (lazy) { _lazyMeshDirty[i] = true; _lazyColDirty[i] |= collision; }
            else { _meshDirty[i] = true; _colDirty[i] |= collision; }
        }
    }

    public void MarkAllDirty()
    {
        for (int i = 0; i < _chunks.Length; i++) _meshDirty[i] = _colDirty[i] = true;
    }

    // ================================================================== queries

    public float HeightAt(Vector3 world) => Data.SampleHeight(world);
    public Vector3 NormalAt(Vector3 world) => Data.SampleNormal(world);
    public Vector3 Snap(Vector3 world) => new(world.X, Data.SampleHeight(world), world.Z);

    /// <summary>Surface grip multiplier at a point (1 = nominal).</summary>
    public float GripAt(Vector3 world)
    {
        float c = Data.SampleLayer(Data.Compaction, world);
        float g = Data.SampleLayer(Data.Grass, world);
        float dirt = Mathf.Lerp(LooseGrip, PackedGrip, c);
        return Mathf.Lerp(dirt, GrassGrip, g);
    }

    /// <summary>Analytic ray vs heightfield (no physics needed; works while paused).</summary>
    public bool Raycast(Vector3 from, Vector3 dir, float maxDist, out Vector3 hit)
    {
        hit = Vector3.Zero;
        dir = dir.Normalized();
        float step = CellSize * 0.5f;
        float prevT = 0f;
        bool prevAbove = from.Y >= Data.SampleHeight(from);
        for (float t = step; t <= maxDist; t += step)
        {
            Vector3 p = from + dir * t;
            if (!Data.Contains(p)) { prevT = t; continue; }
            bool above = p.Y >= Data.SampleHeight(p);
            if (prevAbove && !above)
            {
                float a = prevT, b = t;
                for (int i = 0; i < 10; i++)
                {
                    float m = (a + b) * 0.5f;
                    Vector3 q = from + dir * m;
                    if (q.Y >= Data.SampleHeight(q)) a = m; else b = m;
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

    /// <summary>Add soil, limited by <paramref name="available"/> m³. Returns m³ used.</summary>
    public float Dump(Vector3 center, float radius, float rate, float dt, float available, float hardness = 0.35f)
    {
        if (available <= 0 || !BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return 0;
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

    /// <summary>Tamp the soil: raises compaction and settles it slightly (loses a little volume to compression).</summary>
    public void Pack(Vector3 center, float radius, float strength, float dt)
    {
        if (!BrushRange(center, radius, out int x0, out int z0, out int x1, out int z1)) return;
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

        for (int it = 0; it < SlumpIterations; it++)
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            int i = Data.Index(x, z);
            bool moved = false;
            if (x < x1) moved |= Relax(i, i + 1, tanLoose, tanPacked) > eps;
            if (z < z1) moved |= Relax(i, i + Data.VertsX, tanLoose, tanPacked) > eps;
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

    /// <summary>Called by wheels every physics tick while in contact.</summary>
    public void ApplyWheel(Vector3 contact, float loadN, float slipSpeed, float dt)
    {
        if (!WheelCompaction && !RutsEnabled) return;
        var g = Data.ToGrid(contact);
        int x = Mathf.RoundToInt(g.X), z = Mathf.RoundToInt(g.Y);
        if (!Data.InBounds(x, z)) return;
        int i = Data.Index(x, z);
        float load = loadN / 1000f;
        float c = Data.Compaction[i] / 255f;
        bool heights = false;

        if (WheelCompaction)
        {
            int dc = StochasticRound(CompactRate * load * dt * (1f - c) * 255f);
            if (dc > 0) Data.Compaction[i] = (byte)Math.Min(255, Data.Compaction[i] + dc);
            int dg = StochasticRound(GrassWearRate * (0.3f + slipSpeed) * load * dt * 255f);
            if (dg > 0) Data.Grass[i] = (byte)Math.Max(0, Data.Grass[i] - dg);
        }
        if (RutsEnabled)
        {
            float dh = RutRate * load * dt * (1f - c) * (1f + slipSpeed * 0.5f);
            if (dh > 1e-6f && Data.Height[i] - dh > Data.Bedrock)
            {
                Data.Height[i] -= dh;
                // Push the displaced dirt to the sides of the rut a little.
                if (x > 0) Data.Height[i - 1] += dh * 0.25f;
                if (x < Data.CellsX) Data.Height[i + 1] += dh * 0.25f;
                heights = true;
            }
        }
        MarkDirty(x, z, x, z, heights, lazy: true);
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
            default:
            {
                var dirt = LooseCol.Lerp(PackedCol, c);
                return dirt.Lerp(GrassCol, g * 0.95f);
            }
        }
    }

    /// <summary>0 = red, 0.5 = yellow, 1 = green.</summary>
    private static Color Heat(float t)
    {
        t = Mathf.Clamp(t, 0, 1);
        return t < 0.5f ? new Color(1, t * 2f, 0.1f) : new Color(1 - (t - 0.5f) * 2f, 1, 0.1f);
    }

    private Material CurrentMaterial() => View == TerrainView.Normal ? _texturedMat : _debugMat;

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
        Dbg.Bool("terrain.ruts", "Ruts", () => RutsEnabled, v => RutsEnabled = v, "Tyres slowly dig ruts into loose soil (experimental).", this, persist: true);
        Dbg.Float("terrain.rut_rate", "Rut depth rate", () => RutRate, v => RutRate = v, 0, 0.05f, 0.001f, null, this, persist: true, format: "0.0000");
        Dbg.Action("terrain.pack_all", "Pack entire plot", () => { Array.Fill(Data.Compaction, (byte)255); MarkAllDirty(); }, null, this);
        Dbg.Action("terrain.loosen_all", "Loosen entire plot", () => { Array.Fill(Data.Compaction, FreshCompaction); MarkAllDirty(); }, null, this);
        Dbg.Action("terrain.regrow_grass", "Regrow all grass", () => { Array.Fill(Data.Grass, (byte)255); MarkAllDirty(); }, null, this);

        Dbg.Watch("terrain.rebuild", () => $"{LastRebuiltChunks} ch / {LastRebuildMs:0.0} ms", this);
        Dbg.Watch("terrain.slumping", () => _slumpActive ? $"yes ({_sx1 - _sx0}x{_sz1 - _sz0})" : "no", this);
    }
}
