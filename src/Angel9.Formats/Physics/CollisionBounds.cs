using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Physics;

/// <summary>What one record of a collision geometry's polygon table describes (byte 3 of the record).</summary>
public enum CollisionShape : byte
{
    Triangle = 0,
    Sphere = 1,
    Capsule = 2,
    Box = 3,
    Cylinder = 4,

    /// <summary>A record whose kind byte is none of the above; not drawn.</summary>
    Unknown = 255,
}

/// <summary>
/// One record of a collision geometry's polygon table, 16 bytes. Vertices index the geometry's
/// vertex list; corners a shape does not use are −1.
/// </summary>
/// <param name="A">Triangle corner, sphere centre, capsule or cylinder end, or box corner.</param>
/// <param name="Radius">Sphere, capsule and cylinder radius; 0 otherwise.</param>
/// <param name="Material">Index into the geometry's material list.</param>
public readonly record struct CollisionPolygon(CollisionShape Shape, int A, int B, int C, int D, float Radius, int Material);

/// <summary>A surface a polygon is made of: its id (what material names hash to) and the record as stored.</summary>
/// <param name="Raw">The whole 8-byte record; the bytes after the id hold flags nobody has read yet.</param>
public readonly record struct CollisionMaterial(ushort SurfaceId, ulong Raw);

/// <summary>A node of a geometry's BVH, decoded to world space: a box, and either the polygons of a leaf or how many nodes its subtree spans.</summary>
public readonly record struct CollisionBvhNode(Vector3 Min, Vector3 Max, int FirstPolygon, int PolygonCount, int Span)
{
    public bool IsLeaf => PolygonCount > 0;
}

/// <summary>
/// One geometry of a collision bound: quantised vertices, a polygon table of triangles and
/// simple shapes, a material per polygon, and a BVH over the polygons. Positions are in the
/// space of the bound (the composite's child transform already applied).
/// </summary>
public sealed class CollisionGeometry
{
    internal CollisionGeometry(Vector3[] vertices, CollisionPolygon[] polygons, CollisionMaterial[] materials, Vector3 boundsMin, Vector3 boundsMax, Matrix4x4 transform, CollisionBvhNode[] nodes, ulong childFlags)
    {
        Vertices = vertices;
        Polygons = polygons;
        Materials = materials;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        Transform = transform;
        Nodes = nodes;
        ChildFlags = childFlags;
    }

    public Vector3[] Vertices { get; }

    public CollisionPolygon[] Polygons { get; }

    public CollisionMaterial[] Materials { get; }

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    /// <summary>The composite's transform for this child (identity in every bound seen so far).</summary>
    public Matrix4x4 Transform { get; }

    /// <summary>The BVH, in preorder; empty when the resource does not hold it whole.</summary>
    public CollisionBvhNode[] Nodes { get; }

    /// <summary>The composite's 16-byte flags for this child, first 8 bytes (collision type and include masks, unread).</summary>
    public ulong ChildFlags { get; }

    /// <summary>The surface id of a polygon's material, or 0 when the polygon names none.</summary>
    public ushort SurfaceOf(in CollisionPolygon polygon) =>
        (uint)polygon.Material < (uint)Materials.Length ? Materials[polygon.Material].SurfaceId : (ushort)0;

    public int Count(CollisionShape shape) => Polygons.Count(p => p.Shape == shape);
}

/// <summary>
/// A collision bound resource as the game stores map and model collision (a "phBound" in
/// RAGE's terms): a composite whose children are BVH geometries. Most of the unnamed resources
/// of levels.rpf are these, in world space. Layout from GTA6-Asset-Info's collision notes (GPL,
/// facts only) and checked on the full install, see docs/format-notes.md → Collisions.
/// </summary>
public sealed class CollisionBounds
{
    public const byte GeometryType = 5;
    public const byte CompositeType = 6;

    // Children beyond this are not read: the largest seen has a few hundred.
    private const int MaxChildren = 4096;

    private CollisionBounds(byte type, Vector3 boundsMin, Vector3 boundsMax, float radius, IReadOnlyList<CollisionGeometry> children, IReadOnlyList<string> notes)
    {
        Type = type;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        Radius = radius;
        Children = children;
        Notes = notes;
    }

    /// <summary>The root's type byte: <see cref="CompositeType"/> or <see cref="GeometryType"/>.</summary>
    public byte Type { get; }

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    public Vector3 Centre => (BoundsMin + BoundsMax) / 2;

    public float Radius { get; }

    public IReadOnlyList<CollisionGeometry> Children { get; }

    /// <summary>What could not be read, in words.</summary>
    public IReadOnlyList<string> Notes { get; }

    public int VertexCount => Children.Sum(c => c.Vertices.Length);

    public int PolygonCount => Children.Sum(c => c.Polygons.Length);

    public int Count(CollisionShape shape) => Children.Sum(c => c.Count(shape));

    /// <summary>
    /// True for map collision placed in the world as it is; false for a model's own collision,
    /// which sits around its origin (the game places it with the model). A guess from where the
    /// box is: every map bound seen lies well away from the origin.
    /// </summary>
    public bool IsPlacedInWorld => IsWorldBox(BoundsMin, BoundsMax);

    /// <summary>The surfaces used and how many polygons use each, most used first.</summary>
    public IReadOnlyList<(ushort SurfaceId, int Polygons)> Surfaces() =>
        [.. Children.SelectMany(c => c.Polygons.Select(p => c.SurfaceOf(p))).GroupBy(id => id).Select(g => (g.Key, g.Count())).OrderByDescending(s => s.Item2)];

    /// <summary>See <see cref="IsPlacedInWorld"/>.</summary>
    public static bool IsWorldBox(Vector3 min, Vector3 max)
    {
        Vector3 centre = (min + max) / 2;
        return MathF.Max(MathF.Abs(centre.X), MathF.Abs(centre.Y)) > 300;
    }

    /// <summary>
    /// True if a resource's first block starts like a collision bound: a composite or geometry
    /// root with a sane radius and box. Cheap; reads only the root's first 0xA0 bytes.
    /// </summary>
    public static bool LooksLikeBounds(ReadOnlySpan<byte> head) => TryReadRoot(head, out _, out _, out _, out _);

    /// <summary>The root's type, box and radius, if it starts like a collision bound.</summary>
    public static bool TryReadRoot(ReadOnlySpan<byte> head, out byte type, out Vector3 min, out Vector3 max, out float radius)
    {
        type = 0;
        min = max = default;
        radius = 0;
        if (head.Length < 0xA0
            || BinaryPrimitives.ReadUInt64LittleEndian(head) != 0
            || !ResourceData.IsSystemPointer(BinaryPrimitives.ReadUInt64LittleEndian(head[0x08..])))
        {
            return false;
        }

        type = head[0x10];
        radius = BinaryPrimitives.ReadSingleLittleEndian(head[0x14..]);
        max = ReadVector(head, 0x20);
        min = ReadVector(head, 0x30);
        float margin = BinaryPrimitives.ReadSingleLittleEndian(head[0x2C..]);
        if (type is not (CompositeType or GeometryType)
            || !(radius is > 0 and < 100_000) || !(margin is >= 0 and < 1)
            || !Sane(min) || !Sane(max) || min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            return false;
        }

        if (type == CompositeType)
        {
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(head[0x98..]);
            return count is > 0 and <= MaxChildren
                && count == BinaryPrimitives.ReadUInt16LittleEndian(head[0x9A..])
                && ResourceData.IsSystemPointer(BinaryPrimitives.ReadUInt64LittleEndian(head[0x70..]));
        }

        return true;

        static bool Sane(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && MathF.Abs(v.X) < 100_000 && MathF.Abs(v.Y) < 100_000 && MathF.Abs(v.Z) < 100_000;
    }

    /// <summary>
    /// Puts a bound resource back together. Some keep a system block (the vertices) uncompressed
    /// after their zlib stream, which carving does not find; that block is read too.
    /// </summary>
    /// <exception cref="InvalidDataException">The data does not fit the layout.</exception>
    public static ResourceData Assemble(IByteSource archive, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken = default)
    {
        var reader = new ResourceReader(archive);
        ResourceData data = Assemble(reader, index, root, cancellationToken);
        return new ResourceData(data.System.ToArray(), data.Graphics.ToArray(), data.Notes);
    }

    /// <summary>As <see cref="Assemble(IByteSource, ArchiveIndex, ArchiveEntry, CancellationToken)"/>, over the reader's buffers (valid until it reads again).</summary>
    public static ResourceData Assemble(ResourceReader reader, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken = default)
    {
        ResourceData data = reader.Read(index, root, includeGraphics: false, cancellationToken);
        if (reader.GraphicsStart < 0 && reader.SystemBlocks >= 2)
        {
            try
            {
                data = reader.ReadStoredSystemBlock(index);
            }
            catch (InvalidDataException)
            {
                // No gap to take: decode what there is.
            }
        }

        return data;
    }

    /// <summary>Reads a bound, or returns null if the resource is not one.</summary>
    /// <exception cref="InvalidDataException">It starts like one, but its tables do not fit.</exception>
    public static CollisionBounds? TryRead(ResourceData resource)
    {
        ReadOnlySpan<byte> system = resource.System.Span;
        if (!TryReadRoot(system, out byte type, out Vector3 min, out Vector3 max, out float radius))
        {
            return null;
        }

        var notes = new List<string>();
        var children = new List<CollisionGeometry>();
        if (type == GeometryType)
        {
            if (ReadGeometry(resource, 0, Matrix4x4.Identity, 0, notes, "the bound") is { } geometry)
            {
                children.Add(geometry);
            }
        }
        else
        {
            int count = resource.U16(0x98);
            int pointers = resource.Pointer(0x70, count * 8);
            int transforms = ResourceData.IsSystemPointer(resource.U64(0x78)) ? resource.Pointer(0x78, count * 0x40) : -1;
            int flags = ResourceData.IsSystemPointer(resource.U64(0x88)) ? resource.Pointer(0x88, count * 16) : -1;
            for (int i = 0; i < count; i++)
            {
                ulong pointer = resource.U64(pointers + (i * 8));
                if (pointer == 0)
                {
                    continue;
                }

                if (!ResourceData.IsSystemPointer(pointer) || (long)(pointer - ResourceData.SystemBase) + 0x140 > system.Length)
                {
                    notes.Add($"Child {i} lies outside the resource.");
                    continue;
                }

                int child = resource.SystemOffset(pointer, 0x140);
                byte childType = resource.U8(child + 0x10);
                if (childType != GeometryType)
                {
                    notes.Add($"Child {i} is of type {childType}, which is not decoded.");
                    continue;
                }

                Matrix4x4 transform = transforms >= 0 ? ReadTransform(resource, transforms + (i * 0x40)) : Matrix4x4.Identity;
                ulong childFlags = flags >= 0 ? resource.U64(flags + (i * 16)) : 0;
                if (ReadGeometry(resource, child, transform, childFlags, notes, $"Child {i}") is { } geometry)
                {
                    children.Add(geometry);
                }
            }
        }

        return new CollisionBounds(type, min, max, radius, children, notes);
    }

    private static CollisionGeometry? ReadGeometry(ResourceData resource, int at, Matrix4x4 transform, ulong childFlags, List<string> notes, string what)
    {
        int vertexCount = (int)resource.U32(at + 0xD0);
        int polygonCount = (int)resource.U32(at + 0xD4);
        int materialCount = resource.U8(at + 0x120);
        if (vertexCount is < 0 or > 1 << 20 || polygonCount is < 0 or > 1 << 21)
        {
            notes.Add($"{what} claims {vertexCount:N0} vertices and {polygonCount:N0} polygons, which is out of range.");
            return null;
        }

        Vector3 quantum = ReadVector(resource.System.Span, at + 0x90);
        Vector3 offset = ReadVector(resource.System.Span, at + 0xA0);
        Vector3 boundsMax = ReadVector(resource.System.Span, at + 0x20);
        Vector3 boundsMin = ReadVector(resource.System.Span, at + 0x30);

        if (!TryPointer(resource, at + 0xB0, vertexCount * 6, out int vertices))
        {
            notes.Add($"{what}: its {vertexCount:N0} vertices are not in the resource as read.");
            return null;
        }

        if (!TryPointer(resource, at + 0x88, polygonCount * 16, out int polygons) || !TryPointer(resource, at + 0x118, polygonCount, out int polygonMaterials))
        {
            notes.Add($"{what}: its {polygonCount:N0} polygons are not in the resource as read.");
            return null;
        }

        var points = new Vector3[vertexCount];
        ReadOnlySpan<byte> system = resource.System.Span;
        bool identity = transform.IsIdentity;
        for (int i = 0; i < vertexCount; i++)
        {
            ReadOnlySpan<byte> v = system.Slice(vertices + (i * 6), 6);
            var local = new Vector3(BinaryPrimitives.ReadInt16LittleEndian(v), BinaryPrimitives.ReadInt16LittleEndian(v[2..]), BinaryPrimitives.ReadInt16LittleEndian(v[4..]));
            Vector3 p = (local * quantum) + offset;
            points[i] = identity ? p : Vector3.Transform(p, transform);
        }

        var materials = new CollisionMaterial[materialCount];
        if (materialCount > 0)
        {
            if (TryPointer(resource, at + 0xF0, materialCount * 8, out int table))
            {
                for (int i = 0; i < materialCount; i++)
                {
                    ulong raw = resource.U64(table + (i * 8));
                    materials[i] = new CollisionMaterial((ushort)(raw & 0xFFFF), raw);
                }
            }
            else
            {
                notes.Add($"{what}: its material list is not in the resource as read.");
            }
        }

        var list = new CollisionPolygon[polygonCount];
        int bad = 0;
        for (int i = 0; i < polygonCount; i++)
        {
            ReadOnlySpan<byte> r = system.Slice(polygons + (i * 16), 16);
            int material = system[polygonMaterials + i];
            CollisionPolygon polygon = ReadPolygon(r, material);
            if (!Fits(polygon, vertexCount))
            {
                bad++;
                polygon = polygon with { Shape = CollisionShape.Unknown };
            }

            list[i] = polygon;
        }

        if (bad > 0)
        {
            notes.Add($"{what}: {bad:N0} polygons name vertices it does not have, or are of an unknown kind; they are not drawn.");
        }

        CollisionBvhNode[] nodes = ReadBvh(resource, at, boundsMin, boundsMax, polygonCount);
        if (!identity)
        {
            (boundsMin, boundsMax) = TransformBox(boundsMin, boundsMax, transform);
        }

        return new CollisionGeometry(points, list, materials, boundsMin, boundsMax, transform, nodes, childFlags);
    }

    internal static CollisionPolygon ReadPolygon(ReadOnlySpan<byte> r, int material)
    {
        return r[3] switch
        {
            // The top bit of a triangle's vertex index is a flag.
            0 => new CollisionPolygon(CollisionShape.Triangle, U16(r, 4) & 0x7FFF, U16(r, 6) & 0x7FFF, U16(r, 8) & 0x7FFF, -1, 0, material),
            1 => new CollisionPolygon(CollisionShape.Sphere, U16(r, 0), -1, -1, -1, F32(r, 4), material),
            2 => new CollisionPolygon(CollisionShape.Capsule, U16(r, 0), U16(r, 8), -1, -1, F32(r, 4), material),
            3 => new CollisionPolygon(CollisionShape.Box, U16(r, 4), U16(r, 6), U16(r, 8), U16(r, 10), 0, material),
            4 => new CollisionPolygon(CollisionShape.Cylinder, U16(r, 0), U16(r, 8), -1, -1, F32(r, 4), material),
            _ => new CollisionPolygon(CollisionShape.Unknown, -1, -1, -1, -1, 0, material),
        };
    }

    private static bool Fits(in CollisionPolygon p, int vertexCount)
    {
        bool In(int v) => v < 0 || v < vertexCount;
        return p.Shape != CollisionShape.Unknown && In(p.A) && In(p.B) && In(p.C) && In(p.D) && p.A >= 0
            && (p.Shape is CollisionShape.Triangle or CollisionShape.Box ? true : float.IsFinite(p.Radius) && p.Radius is >= 0 and < 10_000);
    }

    /// <summary>
    /// The geometry's BVH: +0x130 points to a summary whose +0x50 points to 16-byte nodes and
    /// whose +0x58 counts them. A node is six s16 (min, max, mapped onto the geometry's box) and
    /// two u16: a leaf's first polygon and polygon count, or for an inner node its span and 0.
    /// </summary>
    private static CollisionBvhNode[] ReadBvh(ResourceData resource, int at, Vector3 min, Vector3 max, int polygonCount)
    {
        if (!TryPointer(resource, at + 0x130, 0x60, out int summary))
        {
            return [];
        }

        int count = (int)resource.U32(summary + 0x58);
        if (count is <= 0 or > 1 << 21 || !TryPointer(resource, summary + 0x50, count * 16, out int table))
        {
            return [];
        }

        ReadOnlySpan<byte> system = resource.System.Span;
        var nodes = new CollisionBvhNode[count];
        Vector3 size = max - min;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> n = system.Slice(table + (i * 16), 16);
            int word = BinaryPrimitives.ReadUInt16LittleEndian(n[12..]);
            int leafCount = BinaryPrimitives.ReadUInt16LittleEndian(n[14..]);
            nodes[i] = leafCount > 0
                ? new CollisionBvhNode(Dequantise(n, 0, min, size), Dequantise(n, 6, min, size), word, Math.Min(leafCount, Math.Max(0, polygonCount - word)), 1)
                : new CollisionBvhNode(Dequantise(n, 0, min, size), Dequantise(n, 6, min, size), 0, 0, Math.Max(1, word));
        }

        return nodes;
    }

    private static bool TryPointer(ResourceData resource, int field, int size, out int offset)
    {
        offset = -1;
        ulong pointer = resource.U64(field);
        if (!ResourceData.IsSystemPointer(pointer))
        {
            return size == 0 && pointer == 0;
        }

        long at = (long)(pointer - ResourceData.SystemBase);
        if (at + size > resource.System.Length)
        {
            return false;
        }

        offset = (int)at;
        return true;
    }

    /// <summary>A 0x40-byte transform: three axis rows, then the translation (row-vector convention).</summary>
    private static Matrix4x4 ReadTransform(ResourceData resource, int at)
    {
        ReadOnlySpan<byte> m = resource.System.Span.Slice(at, 0x40);
        var transform = new Matrix4x4(F32(m, 0), F32(m, 4), F32(m, 8), 0, F32(m, 16), F32(m, 20), F32(m, 24), 0, F32(m, 32), F32(m, 36), F32(m, 40), 0, F32(m, 48), F32(m, 52), F32(m, 56), 1);
        return float.IsFinite(transform.GetDeterminant()) && MathF.Abs(transform.GetDeterminant()) > 1e-6f ? transform : Matrix4x4.Identity;
    }

    private static (Vector3 Min, Vector3 Max) TransformBox(Vector3 min, Vector3 max, Matrix4x4 m)
    {
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z);
            Vector3 p = Vector3.Transform(corner, m);
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }

        return (lo, hi);
    }

    private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);

    private static float F32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);

    private static Vector3 Dequantise(ReadOnlySpan<byte> node, int at, Vector3 min, Vector3 size) => min + (new Vector3(
        BinaryPrimitives.ReadInt16LittleEndian(node[at..]) + 32768,
        BinaryPrimitives.ReadInt16LittleEndian(node[(at + 2)..]) + 32768,
        BinaryPrimitives.ReadInt16LittleEndian(node[(at + 4)..]) + 32768) / 65535f * size);

    private static Vector3 ReadVector(ReadOnlySpan<byte> data, int at) => new(
        BinaryPrimitives.ReadSingleLittleEndian(data[at..]),
        BinaryPrimitives.ReadSingleLittleEndian(data[(at + 4)..]),
        BinaryPrimitives.ReadSingleLittleEndian(data[(at + 8)..]));
}
