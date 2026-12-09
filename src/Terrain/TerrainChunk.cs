using Godot;

using Moto.Core;

namespace Moto.Terrain;

/// <summary>
/// One square block of the heightfield: a render mesh plus a trimesh collider.
/// Rebuilt from <see cref="TerrainData"/> whenever its area changes.
/// Vertices are in world space (chunk nodes sit at the origin).
/// </summary>
public partial class TerrainChunk : Node3D
{
    public int X0, Z0, Cells;
    private TerrainData _d;
    private DeformableTerrain _owner;

    private MeshInstance3D _meshInstance;
    private ArrayMesh _mesh;
    private StaticBody3D _body;
    private CollisionShape3D _colShape;
    private ConcavePolygonShape3D _shape;

    // reused buffers
    private Vector3[] _verts, _normals, _faces;
    private Color[] _colors;
    private Vector2[] _uvs, _uv2s; // UV2 = (moisture 0..1, puddle 0..1) for the terrain shader
    private int[] _indices;

    public void Init(DeformableTerrain owner, TerrainData d, int x0, int z0, int cells, Material material)
    {
        _owner = owner; _d = d; X0 = x0; Z0 = z0; Cells = cells;
        Name = $"Chunk_{x0 / cells}_{z0 / cells}";

        _mesh = new ArrayMesh();
        _meshInstance = new MeshInstance3D { Mesh = _mesh, MaterialOverride = material };
        AddChild(_meshInstance);

        _shape = new ConcavePolygonShape3D { BackfaceCollision = true };
        _colShape = new CollisionShape3D { Shape = _shape };
        _body = new StaticBody3D { CollisionLayer = PhysicsLayers.Terrain, CollisionMask = 0 };
        _body.AddChild(_colShape);
        AddChild(_body);

        int vx = cells + 1;
        _verts = new Vector3[vx * vx];
        _normals = new Vector3[vx * vx];
        _colors = new Color[vx * vx];
        _uvs = new Vector2[vx * vx];
        _uv2s = new Vector2[vx * vx];
        _indices = new int[cells * cells * 6];
        _faces = new Vector3[cells * cells * 6];

        int k = 0;
        for (int z = 0; z < cells; z++)
        for (int x = 0; x < cells; x++)
        {
            int i00 = z * vx + x, i10 = i00 + 1, i01 = i00 + vx, i11 = i01 + 1;
            // Clockwise when seen from above (Godot front face). Diagonal (x+1,z)-(x,z+1).
            _indices[k++] = i00; _indices[k++] = i10; _indices[k++] = i01;
            _indices[k++] = i10; _indices[k++] = i11; _indices[k++] = i01;
        }
    }

    /// <summary>True while this chunk shows the 10 cm tyre-detail mesh.</summary>
    public bool HiRes { get; private set; }

    /// <summary>Detail tiles per chunk side (each redrawn on its own, so a tyre only costs 1-2 tiles).</summary>
    public const int Quads = 4;
    public const ushort AllQuads = 0xFFFF;

    /// <summary>Rebuild the render mesh. In hi-res mode only the detail tiles in <paramref name="quadMask"/> are redrawn.</summary>
    public void RebuildMesh(bool hiRes, ushort quadMask = AllQuads)
    {
        if (hiRes)
        {
            if (!HiRes) quadMask = AllQuads;
            HiRes = true;
            _meshInstance.Visible = false;
            for (int q = 0; q < Quads * Quads; q++)
                if ((quadMask & (1 << q)) != 0) RebuildDetailQuad(q);
            return;
        }
        if (HiRes && _quadInst != null) foreach (var mi in _quadInst) if (mi != null) mi.Visible = false;
        HiRes = false;
        _meshInstance.Visible = true;
        int vx = Cells + 1;
        for (int z = 0; z <= Cells; z++)
        for (int x = 0; x <= Cells; x++)
        {
            int gx = X0 + x, gz = Z0 + z;
            int li = z * vx + x;
            int gi = _d.Index(gx, gz);
            _verts[li] = _d.VertexWorld(gx, gz);
            _normals[li] = _d.VertexNormal(gx, gz);
            _colors[li] = _owner.VertexColor(gi, gx, gz);
            _uvs[li] = new Vector2(gx, gz) * _d.CellSize;
            _uv2s[li] = new Vector2(_d.Moisture[gi] / 255f, 0f);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _verts;
        arrays[(int)Mesh.ArrayType.Normal] = _normals;
        arrays[(int)Mesh.ArrayType.Color] = _colors;
        arrays[(int)Mesh.ArrayType.TexUV] = _uvs;
        arrays[(int)Mesh.ArrayType.TexUV2] = _uv2s;
        arrays[(int)Mesh.ArrayType.Index] = _indices;
        _mesh.ClearSurfaces();
        _mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
    }

    // ---- detail-resolution render mesh (collision stays at base resolution; wheels add the
    // detail offset themselves)
    private static int[] _hiIndices;
    private static int _hiN;
    private MeshInstance3D[] _quadInst;
    private ArrayMesh[] _quadMesh;
    private Vector3[] _hv, _hn;
    private Color[] _hc, _qc;
    private Vector2[] _huv, _huv2;
    private float[] _hh, _qm;

    private void RebuildDetailQuad(int q)
    {
        int S = TerrainData.DetailSub;
        int qCells = Cells / Quads;              // base cells per quad side
        int n = qCells * S, vx = n + 1;          // detail cells / verts per quad side
        if (_hiIndices == null || _hiN != n)
        {
            _hiN = n;
            _hiIndices = new int[n * n * 6];
            int k = 0;
            for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int i00 = z * vx + x, i10 = i00 + 1, i01 = i00 + vx, i11 = i01 + 1;
                _hiIndices[k++] = i00; _hiIndices[k++] = i10; _hiIndices[k++] = i01;
                _hiIndices[k++] = i10; _hiIndices[k++] = i11; _hiIndices[k++] = i01;
            }
        }
        if (_quadInst == null)
        {
            _quadInst = new MeshInstance3D[Quads * Quads];
            _quadMesh = new ArrayMesh[Quads * Quads];
        }
        if (_quadInst[q] == null)
        {
            _quadMesh[q] = new ArrayMesh();
            _quadInst[q] = new MeshInstance3D { Mesh = _quadMesh[q], MaterialOverride = _meshInstance.MaterialOverride };
            AddChild(_quadInst[q]);
        }
        _quadInst[q].Visible = true;
        _hv ??= new Vector3[vx * vx];
        _hn ??= new Vector3[vx * vx];
        _hc ??= new Color[vx * vx];
        _huv ??= new Vector2[vx * vx];
        _huv2 ??= new Vector2[vx * vx];
        int hw = vx + 2;
        _hh ??= new float[hw * hw];
        int bvx = qCells + 1;
        _qc ??= new Color[bvx * bvx];
        _qm ??= new float[bvx * bvx];

        int bx0 = X0 + (q % Quads) * qCells, bz0 = Z0 + (q / Quads) * qCells;
        for (int z = 0; z <= qCells; z++)
        for (int x = 0; x <= qCells; x++)
        {
            int gi = _d.Index(bx0 + x, bz0 + z);
            _qc[z * bvx + x] = _owner.VertexColor(gi, bx0 + x, bz0 + z);
            _qm[z * bvx + x] = _d.Moisture[gi] / 255f;
        }

        float dcs = _d.DetailCellSize;
        int dx0 = bx0 * S, dz0 = bz0 * S;
        for (int j = -1; j <= vx; j++)
        for (int i = -1; i <= vx; i++)
        {
            float wx = _d.Origin.X + (dx0 + i) * dcs, wz = _d.Origin.Z + (dz0 + j) * dcs;
            _hh[(j + 1) * hw + (i + 1)] = _d.SampleHeight(wx, wz) + _d.D(dx0 + i, dz0 + j);
        }
        for (int j = 0; j < vx; j++)
        for (int i = 0; i < vx; i++)
        {
            int li = j * vx + i, hi = (j + 1) * hw + (i + 1);
            float wx = _d.Origin.X + (dx0 + i) * dcs, wz = _d.Origin.Z + (dz0 + j) * dcs;
            _hv[li] = new Vector3(wx, _hh[hi], wz);
            _hn[li] = new Vector3(_hh[hi - 1] - _hh[hi + 1], 2f * dcs, _hh[hi - hw] - _hh[hi + hw]).Normalized();
            int cx = Mathf.Min(i / S, qCells - 1), cz = Mathf.Min(j / S, qCells - 1);
            float fx = (i - cx * S) / (float)S, fz = (j - cz * S) / (float)S;
            Color a = _qc[cz * bvx + cx].Lerp(_qc[cz * bvx + cx + 1], fx);
            Color b = _qc[(cz + 1) * bvx + cx].Lerp(_qc[(cz + 1) * bvx + cx + 1], fx);
            float off = _hh[hi] - _d.SampleHeight(wx, wz);
            _hc[li] = _owner.DetailColor(a.Lerp(b, fz), off);
            _huv[li] = new Vector2(wx, wz);
            float ma = Mathf.Lerp(_qm[cz * bvx + cx], _qm[cz * bvx + cx + 1], fx);
            float mb = Mathf.Lerp(_qm[(cz + 1) * bvx + cx], _qm[(cz + 1) * bvx + cx + 1], fx);
            float m = Mathf.Lerp(ma, mb, fz);
            float puddle = m > _owner.PuddleMoisture && off < 0f ? _owner.PuddleAt(m, off, _d.SampleNormal(new Vector3(wx, 0f, wz)).Y) : 0f;
            _huv2[li] = new Vector2(m, puddle);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _hv;
        arrays[(int)Mesh.ArrayType.Normal] = _hn;
        arrays[(int)Mesh.ArrayType.Color] = _hc;
        arrays[(int)Mesh.ArrayType.TexUV] = _huv;
        arrays[(int)Mesh.ArrayType.TexUV2] = _huv2;
        arrays[(int)Mesh.ArrayType.Index] = _hiIndices;
        _quadMesh[q].ClearSurfaces();
        _quadMesh[q].AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
    }

    public void RebuildCollision()
    {
        int vx = Cells + 1;
        // Mesh rebuild usually ran just before, but refresh positions in case only heights changed.
        for (int z = 0; z <= Cells; z++)
        for (int x = 0; x <= Cells; x++)
            _verts[z * vx + x] = _d.VertexWorld(X0 + x, Z0 + z);
        for (int i = 0; i < _indices.Length; i++) _faces[i] = _verts[_indices[i]];
        _shape.SetFaces(_faces);
    }

    public void SetMaterial(Material m)
    {
        _meshInstance.MaterialOverride = m;
        if (_quadInst != null) foreach (var mi in _quadInst) if (mi != null) mi.MaterialOverride = m;
    }
    public void SetCollisionVisible(bool v) => _colShape.Visible = v;
}
