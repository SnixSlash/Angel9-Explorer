using System.Numerics;
using System.Runtime.InteropServices;

namespace Angel9.Render.Scene;

/// <summary>One vertex as the GPU reads it: 36 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MeshVertex(Vector3 position, Vector3 normal, Vector2 texCoord, uint color)
{
    public const int Size = 36;

    public Vector3 Position = position;

    /// <summary>Zero where the mesh has no normals; the shader then shades the face.</summary>
    public Vector3 Normal = normal;

    public Vector2 TexCoord = texCoord;

    /// <summary>RGBA, red in the low byte.</summary>
    public uint Color = color;
}

/// <summary>How a part is shaded, beyond its material.</summary>
[Flags]
public enum MeshPartFlags
{
    None = 0,
    TexCoords = 1,

    /// <summary>Vertex colours are the part's colour (no texture coordinates).</summary>
    VertexColors = 2,

    /// <summary>The normals were stored with the model rather than worked out here.</summary>
    StoredNormals = 4,
}

/// <summary>A run of triangles (and their edges for wireframe) drawn with one material.</summary>
public readonly record struct MeshPart(int FirstIndex, int IndexCount, int BaseVertex, int FirstEdge, int EdgeIndexCount, int Material, MeshPartFlags Flags)
{
    public int TriangleCount => IndexCount / 3;
}

/// <summary>One level of detail: the parts drawn together.</summary>
public sealed record MeshLod(IReadOnlyList<MeshPart> Parts)
{
    public int TriangleCount => Parts.Sum(part => part.TriangleCount);
}

/// <summary>
/// Geometry ready to upload: one vertex list and index list for every level of detail, with
/// edge lists for wireframe. Indices are relative to each part's base vertex.
/// </summary>
public sealed class MeshData
{
    public MeshData(string name, MeshVertex[] vertices, uint[] indices, uint[] edges, IReadOnlyList<MeshLod> lods)
    {
        Name = name;
        Vertices = vertices;
        Indices = indices;
        Edges = edges;
        Lods = lods;
        if (vertices.Length > 0)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (ref readonly MeshVertex vertex in vertices.AsSpan())
            {
                min = Vector3.Min(min, vertex.Position);
                max = Vector3.Max(max, vertex.Position);
            }

            BoundsMin = min;
            BoundsMax = max;
        }
    }

    public string Name { get; }

    public MeshVertex[] Vertices { get; }

    public uint[] Indices { get; }

    /// <summary>Two indices per edge, each edge once.</summary>
    public uint[] Edges { get; }

    public IReadOnlyList<MeshLod> Lods { get; }

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    public BoundingSphere Bounds => BoundingSphere.FromBox(BoundsMin, BoundsMax);

    public long ByteSize => ((long)Vertices.Length * MeshVertex.Size) + (4L * (Indices.Length + Edges.Length));
}

/// <summary>Builds <see cref="MeshData"/> one part at a time.</summary>
public sealed class MeshBuilder
{
    private readonly List<MeshVertex> _vertices = [];
    private readonly List<uint> _indices = [];
    private readonly List<uint> _edges = [];
    private readonly List<MeshLod> _lods = [];
    private List<MeshPart> _parts = [];

    /// <summary>Lists edges for wireframe; off saves their memory (the world view has no wireframe).</summary>
    public bool Edges { get; init; } = true;

    /// <summary>
    /// Joins each level's parts that share a material and flags into one part, so each takes one
    /// draw call instead of several (indices then count from the first vertex). Needs
    /// <see cref="Edges"/> off.
    /// </summary>
    public bool MergeParts { get; init; }

    /// <summary>Adds a part to the current level of detail.</summary>
    /// <param name="normals">Stored normals; null to work out smooth ones from the triangles.</param>
    /// <param name="colors">RGBA per vertex, red in the low byte; null for white.</param>
    /// <param name="useColors">Shade with the vertex colours instead of a texture.</param>
    public void AddPart(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, ReadOnlySpan<Vector3> normals, ReadOnlySpan<Vector2> texCoords, ReadOnlySpan<uint> colors, int material, bool useColors = false)
    {
        if (indices.Length % 3 != 0)
        {
            throw new ArgumentException("Indices must come in threes.", nameof(indices));
        }

        int baseVertex = _vertices.Count;
        Vector3[] computed = normals.IsEmpty ? SmoothNormals(positions, indices) : [];
        ReadOnlySpan<Vector3> shading = normals.IsEmpty ? computed : normals;
        for (int i = 0; i < positions.Length; i++)
        {
            _vertices.Add(new MeshVertex(
                positions[i],
                i < shading.Length ? shading[i] : Vector3.Zero,
                i < texCoords.Length ? texCoords[i] : Vector2.Zero,
                i < colors.Length ? colors[i] : 0xFFFFFFFF));
        }

        int firstIndex = _indices.Count;
        foreach (int index in indices)
        {
            if ((uint)index >= positions.Length)
            {
                throw new ArgumentException($"Index {index} is outside the {positions.Length} vertices.", nameof(indices));
            }

            _indices.Add((uint)index);
        }

        int firstEdge = _edges.Count;
        if (Edges)
        {
            AppendEdges(indices, _edges);
        }
        MeshPartFlags flags = (texCoords.IsEmpty ? MeshPartFlags.None : MeshPartFlags.TexCoords)
            | (useColors && !colors.IsEmpty ? MeshPartFlags.VertexColors : MeshPartFlags.None)
            | (normals.IsEmpty ? MeshPartFlags.None : MeshPartFlags.StoredNormals);
        _parts.Add(new MeshPart(firstIndex, indices.Length, baseVertex, firstEdge, _edges.Count - firstEdge, material, flags));
    }

    /// <summary>Closes the current level of detail; the next parts start a new one.</summary>
    public void EndLod()
    {
        _lods.Add(new MeshLod(_parts));
        _parts = [];
    }

    public MeshData Build(string name)
    {
        if (_parts.Count > 0 || _lods.Count == 0)
        {
            EndLod();
        }

        if (!MergeParts || Edges)
        {
            return new MeshData(name, [.. _vertices], [.. _indices], [.. _edges], _lods);
        }

        // Each level's parts grouped by how they are drawn, their indices made absolute and laid end to end.
        var indices = new List<uint>(_indices.Count);
        var lods = new List<MeshLod>(_lods.Count);
        foreach (MeshLod lod in _lods)
        {
            var parts = new List<MeshPart>();
            foreach (IGrouping<(int, MeshPartFlags), MeshPart> group in lod.Parts.GroupBy(p => (p.Material, p.Flags)))
            {
                int first = indices.Count;
                foreach (MeshPart part in group)
                {
                    for (int i = 0; i < part.IndexCount; i++)
                    {
                        indices.Add((uint)(_indices[part.FirstIndex + i] + part.BaseVertex));
                    }
                }

                parts.Add(new MeshPart(first, indices.Count - first, 0, 0, 0, group.Key.Item1, group.Key.Item2));
            }

            lods.Add(new MeshLod(parts));
        }

        return new MeshData(name, [.. _vertices], [.. indices], [], lods);
    }

    /// <summary>
    /// Area-weighted vertex normals. Game meshes split their vertices where the stored normals
    /// differ, so smoothing over shared vertices gives back much of the authored shading.
    /// Vertices whose faces cancel out get a zero normal, and the shader shades the face there.
    /// </summary>
    public static Vector3[] SmoothNormals(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices)
    {
        var normals = new Vector3[positions.Length];
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            int a = indices[t], b = indices[t + 1], c = indices[t + 2];
            if ((uint)a >= positions.Length || (uint)b >= positions.Length || (uint)c >= positions.Length)
            {
                continue;
            }

            // The cross product's length is twice the area, which weights big faces more.
            Vector3 face = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += face;
            normals[b] += face;
            normals[c] += face;
        }

        for (int i = 0; i < normals.Length; i++)
        {
            float length = normals[i].Length();
            normals[i] = length > 1e-20f && float.IsFinite(length) ? normals[i] / length : Vector3.Zero;
        }

        return normals;
    }

    /// <summary>Each undirected edge of the triangles once, as index pairs.</summary>
    public static void AppendEdges(ReadOnlySpan<int> indices, List<uint> output)
    {
        var seen = new HashSet<ulong>(indices.Length);
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                uint a = (uint)indices[t + e], b = (uint)indices[t + ((e + 1) % 3)];
                if (a == b)
                {
                    continue;
                }

                ulong key = a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;
                if (seen.Add(key))
                {
                    output.Add(a);
                    output.Add(b);
                }
            }
        }
    }
}
