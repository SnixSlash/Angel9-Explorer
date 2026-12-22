using System.Buffers.Binary;
using System.Numerics;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Navigation;

/// <summary>
/// One polygon of a navmesh tile, 44 bytes: a convex fan over the tile's index list, the box of
/// the cells it covers (whole metres), and flag words. What the flags mean is in <see cref="NavFlags"/>.
/// </summary>
/// <param name="AreaId">The tile it belongs to (the record repeats the tile's area id).</param>
/// <param name="FirstIndex">Its first entry in the tile's index list.</param>
/// <param name="Count">How many corners (and edges) it has. Two-corner polygons are seams along the tile's border, not surfaces; 0 marks a record that could not be read.</param>
/// <param name="Flags">The word at +0x18.</param>
/// <param name="Word08">The word at +0x08.</param>
/// <param name="Word1C">The word at +0x1C.</param>
/// <param name="Word20">The word at +0x20.</param>
/// <param name="Word24">The word at +0x24.</param>
public readonly record struct NavPolygon(uint AreaId, int FirstIndex, int Count, Vector3 CellMin, Vector3 CellMax, uint Flags, uint Word08, uint Word1C, uint Word20, uint Word24);

/// <summary>
/// One edge record, 12 bytes, one per index-list entry: the edge from that corner to the next.
/// It names the polygon across it, which may be in a neighbouring tile.
/// </summary>
/// <param name="AreaId">The tile of the polygon across the edge.</param>
/// <param name="Polygon">That polygon's index in its tile (the low half of the second word).</param>
/// <param name="High">The high half of the second word: 0xFFFF on most edges.</param>
/// <param name="Flags">The third word.</param>
public readonly record struct NavEdge(uint AreaId, int Polygon, ushort High, uint Flags);

/// <summary>
/// A navigation mesh tile from navmeshes.rpf: 128 m by 128 m of the world, its walkable surface
/// as convex polygons over quantised vertices, and which polygon lies across each edge.
/// Layout: the tile header from GTA6-Asset-Info (GPL, facts only); lists, polygons, edges and
/// where the tile lies were worked out and checked on the full install (docs/format-notes.md →
/// Navmeshes).
/// </summary>
public sealed class NavMesh
{
    public const uint Version = 0x0001_0015;

    /// <summary>Tiles are 128 m on a side, on a grid of 512 × 512 that starts at (−32768, −32768).</summary>
    public const float TileSize = 128;

    public const int GridSize = 512;

    /// <summary>Content flag of a vehicle's navmesh.</summary>
    public const uint VehicleFlag = 4;

    public const float GridOrigin = -32768;

    private NavMesh(uint areaId, uint contentFlags, Vector3 min, Vector3 size, Vector3[] vertices, ushort[] indices, NavPolygon[] polygons, NavEdge[] edges, IReadOnlyList<string> notes)
    {
        AreaId = areaId;
        ContentFlags = contentFlags;
        Min = min;
        Size = size;
        Vertices = vertices;
        Indices = indices;
        Polygons = polygons;
        Edges = edges;
        Notes = notes;
    }

    /// <summary>The tile's place on the grid: <c>y × 512 + x</c>.</summary>
    public uint AreaId { get; }

    /// <summary>
    /// The u32 at +0x10: 9 or 11 on the main tiles, 3 on the others, 7 on vehicle navmeshes (on the
    /// full install: 18,791, 5,507, 3,149 and 161 of 27,644).
    /// </summary>
    public uint ContentFlags { get; }

    /// <summary>
    /// A navmesh of a vehicle (content flag 4): a few metres across, in the vehicle's own space,
    /// with area id 0. Not placed in the world.
    /// </summary>
    public bool IsVehicle => IsVehicleFlags(ContentFlags);

    public static bool IsVehicleFlags(uint contentFlags) => (contentFlags & VehicleFlag) != 0;

    public Vector3 Min { get; }

    /// <summary>128 × 128 × the tile's height range.</summary>
    public Vector3 Size { get; }

    public Vector3 Max => Min + Size;

    public Vector3[] Vertices { get; }

    public ushort[] Indices { get; }

    public NavPolygon[] Polygons { get; }

    /// <summary>One per index-list entry.</summary>
    public NavEdge[] Edges { get; }

    public IReadOnlyList<string> Notes { get; }

    public int TileX => (int)(AreaId % GridSize);

    public int TileY => (int)(AreaId / GridSize);

    /// <summary>The corner of the tile with this area id, from the grid.</summary>
    public static Vector2 TileMin(uint areaId) => new(GridOrigin + (areaId % GridSize * TileSize), GridOrigin + (areaId / GridSize * TileSize));

    /// <summary>The area id of the tile that holds a point.</summary>
    public static uint AreaAt(float x, float y)
    {
        int tx = Math.Clamp((int)MathF.Floor((x - GridOrigin) / TileSize), 0, GridSize - 1);
        int ty = Math.Clamp((int)MathF.Floor((y - GridOrigin) / TileSize), 0, GridSize - 1);
        return (uint)((ty * GridSize) + tx);
    }

    /// <summary>A polygon's corners, in order.</summary>
    public IEnumerable<Vector3> Corners(in NavPolygon polygon)
    {
        var corners = new Vector3[polygon.Count];
        for (int i = 0; i < polygon.Count; i++)
        {
            corners[i] = Vertices[Indices[polygon.FirstIndex + i]];
        }

        return corners;
    }

    /// <summary>True if a resource's first block starts like a navmesh tile (the version at +0x14).</summary>
    public static bool LooksLikeNavMesh(ReadOnlySpan<byte> head) =>
        head.Length >= 0xD0
        && BinaryPrimitives.ReadUInt64LittleEndian(head) == 0
        && ResourceData.IsSystemPointer(BinaryPrimitives.ReadUInt64LittleEndian(head[0x08..]))
        && BinaryPrimitives.ReadUInt32LittleEndian(head[0x14..]) == Version;

    /// <summary>The tile's area id from a resource's first block, if it starts like a tile.</summary>
    public static bool TryReadArea(ReadOnlySpan<byte> head, out uint areaId, out int polygons)
    {
        areaId = 0;
        polygons = 0;
        if (!LooksLikeNavMesh(head))
        {
            return false;
        }

        polygons = (int)BinaryPrimitives.ReadUInt32LittleEndian(head[0xC4..]);
        areaId = BinaryPrimitives.ReadUInt32LittleEndian(head[0xC8..]);
        return areaId < GridSize * GridSize;
    }

    /// <summary>Reads a tile, or returns null if the resource is not one.</summary>
    /// <exception cref="InvalidDataException">It starts like one, but its lists do not fit.</exception>
    public static NavMesh? TryRead(ResourceData resource)
    {
        if (!LooksLikeNavMesh(resource.System.Span))
        {
            return null;
        }

        var notes = new List<string>();
        uint contentFlags = resource.U32(0x10);
        var size = new Vector3(resource.F32(0x60), resource.F32(0x64), resource.F32(0x68));
        int vertexCount = (int)resource.U32(0xC0);
        int polygonCount = (int)resource.U32(0xC4);
        uint areaId = resource.U32(0xC8);

        // The sector tree's root box is the tile's: its corner places the quantised vertices.
        int tree = resource.Pointer(0xA0, 0x20);
        var min = new Vector3(resource.F32(tree), resource.F32(tree + 4), resource.F32(tree + 8));
        Vector2 grid = TileMin(areaId);
        if (!IsVehicleFlags(contentFlags) && (MathF.Abs(grid.X - min.X) > 0.5f || MathF.Abs(grid.Y - min.Y) > 0.5f))
        {
            notes.Add($"The tile's box starts at ({min.X:0.#}, {min.Y:0.#}), not where its area id {areaId} puts it ({grid.X:0}, {grid.Y:0}).");
        }

        var vertices = new Vector3[vertexCount];
        int v = 0;
        foreach (int at in Items(resource, resource.Pointer(0x70, 0x28), 6, vertexCount, "vertices", notes))
        {
            var q = new Vector3(resource.U16(at), resource.U16(at + 2), resource.U16(at + 4));
            vertices[v++] = min + (q / 65535f * size);
        }

        int indexCount = (int)resource.U32(resource.Pointer(0x80, 0x28) + 8);
        var indices = new ushort[indexCount];
        int n = 0;
        foreach (int at in Items(resource, resource.Pointer(0x80, 0x28), 2, indexCount, "indices", notes))
        {
            indices[n++] = resource.U16(at);
        }

        var edges = new NavEdge[indexCount];
        int e = 0;
        foreach (int at in Items(resource, resource.Pointer(0x88, 0x28), 12, indexCount, "edges", notes))
        {
            uint second = resource.U32(at + 4);
            edges[e++] = new NavEdge(resource.U32(at), (int)(second & 0xFFFF), (ushort)(second >> 16), resource.U32(at + 8));
        }

        var polygons = new NavPolygon[polygonCount];
        int p = 0;
        int bad = 0;
        foreach (int at in Items(resource, resource.Pointer(0x98, 0x28), 44, polygonCount, "polygons", notes))
        {
            uint word = resource.U32(at + 4);
            int first = (int)(word >> 4);
            int count = (int)(word & 0xF);
            if (count < 2 || first + count > indexCount)
            {
                bad++;
                count = 0;
            }
            else
            {
                for (int k = 0; k < count; k++)
                {
                    if (indices[first + k] >= vertexCount)
                    {
                        bad++;
                        count = 0;
                        break;
                    }
                }
            }

            var cellMin = new Vector3((short)resource.U16(at + 0x0C), (short)resource.U16(at + 0x10), (short)resource.U16(at + 0x14));
            var cellMax = new Vector3((short)resource.U16(at + 0x0E), (short)resource.U16(at + 0x12), (short)resource.U16(at + 0x16));
            polygons[p++] = new NavPolygon(resource.U32(at), first, count, cellMin, cellMax, resource.U32(at + 0x18), resource.U32(at + 0x08), resource.U32(at + 0x1C), resource.U32(at + 0x20), resource.U32(at + 0x24));
        }

        if (bad > 0)
        {
            notes.Add($"{bad:N0} polygons name corners the tile does not have; they are not drawn.");
        }

        return new NavMesh(areaId, contentFlags, min, size, vertices, indices, polygons, edges, notes);
    }

    /// <summary>
    /// The items of a list: its header holds the item count at +0x08, a pointer to its parts at
    /// +0x10 and the part count at +0x20; each part is a pointer and a count (16 bytes). The parts
    /// are filled up to 16 KiB pages.
    /// </summary>
    private static IEnumerable<int> Items(ResourceData resource, int header, int size, int expected, string what, List<string> notes)
    {
        int count = (int)resource.U32(header + 8);
        int partCount = (int)resource.U32(header + 0x20);
        if (count != expected)
        {
            notes.Add($"The {what} list holds {count:N0} items where the header says {expected:N0}.");
        }

        if (partCount is < 0 or > 1 << 16)
        {
            throw new InvalidDataException($"The {what} list claims {partCount:N0} parts.");
        }

        var offsets = new List<int>(Math.Min(count, expected));
        int parts = partCount == 0 ? 0 : resource.Pointer(header + 0x10, partCount * 16);
        for (int i = 0; i < partCount && offsets.Count < expected; i++)
        {
            int items = (int)resource.U32(parts + (i * 16) + 8);
            int at = resource.Pointer(parts + (i * 16), Math.Max(1, items * size));
            for (int k = 0; k < items && offsets.Count < expected; k++)
            {
                offsets.Add(at + (k * size));
            }
        }

        if (offsets.Count < expected)
        {
            throw new InvalidDataException($"The {what} list's parts hold {offsets.Count:N0} of {expected:N0} items.");
        }

        return offsets;
    }
}
