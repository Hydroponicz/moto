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
    private Vector2[] _uvs;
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

    public void RebuildMesh()
    {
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
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = _verts;
        arrays[(int)Mesh.ArrayType.Normal] = _normals;
        arrays[(int)Mesh.ArrayType.Color] = _colors;
        arrays[(int)Mesh.ArrayType.TexUV] = _uvs;
        arrays[(int)Mesh.ArrayType.Index] = _indices;
        _mesh.ClearSurfaces();
        _mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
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

    public void SetMaterial(Material m) => _meshInstance.MaterialOverride = m;
    public void SetCollisionVisible(bool v) => _colShape.Visible = v;
}
