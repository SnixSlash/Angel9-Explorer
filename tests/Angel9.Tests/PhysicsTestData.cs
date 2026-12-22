using System.Buffers.Binary;
using System.Numerics;

namespace Angel9.Tests;

/// <summary>A synthetic collision polygon: kind 0–4 as stored in byte 3, its corners, and its material index.</summary>
internal sealed record SyntheticPolygon(byte Kind, int[] Corners, float Radius = 0, byte Material = 0);

/// <summary>A synthetic navmesh polygon: its corners (vertex indices) and its flag word.</summary>
internal sealed record SyntheticNavPolygon(int[] Corners, uint Flags);

/// <summary>Builders for synthetic collision bounds, navmesh tiles and road graph resources, in the layouts docs/format-notes.md gives.</summary>
internal static class PhysicsTestData
{
    /// <summary>
    /// A composite bound with one BVH geometry: the vertices are quantised to s16 over the
    /// geometry's box, the polygons stored as 16-byte records, a material list of surface ids,
    /// one material byte per polygon, and a one-leaf BVH over every polygon.
    /// </summary>
    public static (byte[] System, byte[] Graphics) Bound(Vector3[] vertices, SyntheticPolygon[] polygons, ushort[] surfaces, Matrix4x4? transform = null)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(0xA0);
        int pageMap = w.Alloc(16);
        w.Pointer(root + 0x08, pageMap);

        Vector3 min = vertices.Aggregate(new Vector3(float.MaxValue), Vector3.Min) - new Vector3(0.01f);
        Vector3 max = vertices.Aggregate(new Vector3(float.MinValue), Vector3.Max) + new Vector3(0.01f);
        foreach (SyntheticPolygon p in polygons.Where(p => p.Radius > 0))
        {
            foreach (int c in p.Corners)
            {
                min = Vector3.Min(min, vertices[c] - new Vector3(p.Radius));
                max = Vector3.Max(max, vertices[c] + new Vector3(p.Radius));
            }
        }

        Header(w, root, 6, min, max);
        int children = w.Alloc(8);
        int transforms = w.Alloc(0x40);
        int flags = w.Alloc(16);
        w.Pointer(root + 0x70, children);
        w.Pointer(root + 0x78, transforms);
        w.Pointer(root + 0x80, transforms);
        w.Pointer(root + 0x88, flags);
        w.U16(root + 0x98, 1);
        w.U16(root + 0x9A, 1);
        w.U16(root + 0x9C, 5);
        Matrix4x4 m = transform ?? Matrix4x4.Identity;
        float[] rows = [m.M11, m.M12, m.M13, 0, m.M21, m.M22, m.M23, 0, m.M31, m.M32, m.M33, 0, m.M41, m.M42, m.M43, 0];
        for (int i = 0; i < 16; i++)
        {
            w.F32(transforms + (i * 4), rows[i]);
        }

        int child = w.Alloc(0x140);
        w.Pointer(children, child);
        Header(w, child, 5, min, max);

        // Vertices: s16 × quantum + centre.
        Vector3 centre = (min + max) / 2;
        Vector3 quantum = (max - min) / 65534f;
        w.Vector(child + 0x90, quantum);
        w.Vector(child + 0xA0, centre);
        int vertexData = w.Alloc(vertices.Length * 6, 16);
        for (int i = 0; i < vertices.Length; i++)
        {
            Vector3 q = (vertices[i] - centre) / quantum;
            w.U16(vertexData + (i * 6), (short)MathF.Round(q.X));
            w.U16(vertexData + (i * 6) + 2, (short)MathF.Round(q.Y));
            w.U16(vertexData + (i * 6) + 4, (short)MathF.Round(q.Z));
        }

        w.Pointer(child + 0xB0, vertexData);
        w.U32(child + 0xD0, (uint)vertices.Length);
        w.U32(child + 0xD4, (uint)polygons.Length);

        int polygonData = w.Alloc(polygons.Length * 16);
        for (int i = 0; i < polygons.Length; i++)
        {
            SyntheticPolygon p = polygons[i];
            int at = polygonData + (i * 16);
            w.U8(at + 3, p.Kind);
            switch (p.Kind)
            {
                case 0:
                    w.U16(at + 4, p.Corners[0] | 0x8000); // the top bit is a flag
                    w.U16(at + 6, p.Corners[1]);
                    w.U16(at + 8, p.Corners[2]);
                    break;
                case 3:
                    for (int k = 0; k < 4; k++)
                    {
                        w.U16(at + 4 + (k * 2), p.Corners[k]);
                    }

                    break;
                default:
                    w.U16(at, p.Corners[0]);
                    w.F32(at + 4, p.Radius);
                    if (p.Corners.Length > 1)
                    {
                        w.U16(at + 8, p.Corners[1]);
                    }

                    break;
            }
        }

        w.Pointer(child + 0x88, polygonData);
        int materialData = w.Alloc(Math.Max(1, surfaces.Length) * 8);
        for (int i = 0; i < surfaces.Length; i++)
        {
            w.U64(materialData + (i * 8), 0x0001_0000UL | surfaces[i]);
        }

        w.Pointer(child + 0xF0, materialData);
        w.U8(child + 0x120, (byte)surfaces.Length);
        int materialIndex = w.Alloc(Math.Max(1, polygons.Length));
        for (int i = 0; i < polygons.Length; i++)
        {
            w.U8(materialIndex + i, polygons[i].Material);
        }

        w.Pointer(child + 0x118, materialIndex);

        // A one-node BVH: a leaf over every polygon.
        int summary = w.Alloc(0x60);
        int nodes = w.Alloc(16);
        w.Pointer(summary + 0x50, nodes);
        w.U32(summary + 0x58, 1);
        w.U16(nodes, unchecked((ushort)-32768));
        w.U16(nodes + 2, unchecked((ushort)-32768));
        w.U16(nodes + 4, unchecked((ushort)-32768));
        w.U16(nodes + 6, 32767);
        w.U16(nodes + 8, 32767);
        w.U16(nodes + 10, 32767);
        w.U16(nodes + 12, 0);
        w.U16(nodes + 14, polygons.Length);
        w.Pointer(child + 0x130, summary);
        return w.Finish(pageMap);
    }

    /// <summary>A square of two triangles, a box, a sphere, a capsule and a cylinder, around <paramref name="at"/>, on three surfaces.</summary>
    public static (byte[] System, byte[] Graphics) Sampler(Vector3 at, ushort[] surfaces)
    {
        Vector3[] v =
        [
            at + new Vector3(0, 0, 0), at + new Vector3(10, 0, 0), at + new Vector3(10, 10, 0), at + new Vector3(0, 10, 0),

            // A box's four stored corners: (+,+,+), (+,−,−), (−,+,−), (−,−,+) about (20, 5, 1).
            at + new Vector3(21, 6, 2), at + new Vector3(21, 4, 0), at + new Vector3(19, 6, 0), at + new Vector3(19, 4, 2),
            at + new Vector3(5, 20, 1), at + new Vector3(15, 20, 1), at + new Vector3(15, 20, 4),
        ];
        SyntheticPolygon[] polygons =
        [
            new(0, [0, 1, 2], Material: 0),
            new(0, [0, 2, 3], Material: 0),
            new(3, [4, 5, 6, 7], Material: 1),
            new(1, [8], 1, Material: 2),
            new(2, [9, 10], 0.5f, Material: 2),
            new(4, [8, 9], 0.25f, Material: 1),
        ];
        return Bound(v, polygons, surfaces);
    }

    private static void Header(ResourceWriter w, int at, byte type, Vector3 min, Vector3 max)
    {
        w.U8(at + 0x10, type);
        w.F32(at + 0x14, Vector3.Distance(min, max) / 2);
        w.Vector(at + 0x20, max);
        w.F32(at + 0x2C, 0.005f);
        w.Vector(at + 0x30, min);
        w.U32(at + 0x3C, 1);
        w.Vector(at + 0x40, (min + max) / 2);
    }

    /// <summary>
    /// A navmesh tile: the header, lists of vertices (u16 × 3 over the tile's box), indices,
    /// edges (12 bytes, one per index) and polygons (44 bytes), each list split into parts of at
    /// most <paramref name="partItems"/> items, and the sector tree's root box.
    /// </summary>
    public static (byte[] System, byte[] Graphics) Tile(uint areaId, Vector3[] vertices, SyntheticNavPolygon[] polygons, uint contentFlags = 9, int partItems = 3, float height = 8)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(0xF0);
        int pageMap = w.Alloc(16);
        w.Pointer(root + 0x08, pageMap);
        w.U32(root + 0x10, contentFlags);
        w.U32(root + 0x14, 0x0001_0015);
        w.F32(root + 0x20, 1);
        w.F32(root + 0x34, 1);
        w.F32(root + 0x48, 1);
        var size = new Vector3(128, 128, height);
        w.Vector(root + 0x60, size);
        var corner = new Vector2(-32768 + (areaId % 512 * 128), -32768 + (areaId / 512 * 128));
        var min = new Vector3(corner, 0);
        if ((contentFlags & 4) != 0)
        {
            min = Vector3.Zero;
        }

        int tree = w.Alloc(0x40);
        w.Vector(tree, min);
        w.Vector(tree + 0x10, min + size);
        w.Pointer(root + 0xA0, tree);

        int[] indices = [.. polygons.SelectMany(p => p.Corners)];
        w.Pointer(root + 0x70, List(w, vertices.Length, 6, partItems, (at, i) =>
        {
            Vector3 q = (vertices[i] - min) / size * 65535f;
            w.U16(at, (int)MathF.Round(q.X));
            w.U16(at + 2, (int)MathF.Round(q.Y));
            w.U16(at + 4, (int)MathF.Round(q.Z));
        }));
        w.Pointer(root + 0x80, List(w, indices.Length, 2, partItems, (at, i) => w.U16(at, indices[i])));
        w.Pointer(root + 0x88, List(w, indices.Length, 12, partItems, (at, i) =>
        {
            w.U32(at, areaId);
            w.U32(at + 4, 0xFFFF_3FFF); // no neighbour
            w.U32(at + 8, 0x10);
        }));
        w.U32(root + 0x90, (uint)indices.Length);
        int first = 0;
        var firsts = new int[polygons.Length];
        for (int i = 0; i < polygons.Length; i++)
        {
            firsts[i] = first;
            first += polygons[i].Corners.Length;
        }

        w.Pointer(root + 0x98, List(w, polygons.Length, 44, partItems, (at, i) =>
        {
            SyntheticNavPolygon p = polygons[i];
            w.U32(at, areaId);
            w.U32(at + 4, (uint)((firsts[i] << 4) | p.Corners.Length));
            Vector3 lo = p.Corners.Select(c => vertices[c]).Aggregate(new Vector3(float.MaxValue), Vector3.Min);
            Vector3 hi = p.Corners.Select(c => vertices[c]).Aggregate(new Vector3(float.MinValue), Vector3.Max);
            w.U16(at + 0x0C, (short)MathF.Floor(lo.X));
            w.U16(at + 0x0E, (short)MathF.Ceiling(hi.X));
            w.U16(at + 0x10, (short)MathF.Floor(lo.Y));
            w.U16(at + 0x12, (short)MathF.Ceiling(hi.Y));
            w.U16(at + 0x14, (short)MathF.Floor(lo.Z));
            w.U16(at + 0x16, (short)MathF.Ceiling(hi.Z));
            w.U32(at + 0x18, p.Flags);
        }));
        w.U32(root + 0xC0, (uint)vertices.Length);
        w.U32(root + 0xC4, (uint)polygons.Length);
        w.U32(root + 0xC8, areaId);
        return w.Finish(pageMap);
    }

    /// <summary>A list header (+0x08 count, +0x10 parts, +0x20 part count) over parts of up to <paramref name="partItems"/> items.</summary>
    private static int List(ResourceWriter w, int count, int size, int partItems, Action<int, int> write)
    {
        int header = w.Alloc(0x28);
        int partCount = Math.Max(1, (count + partItems - 1) / partItems);
        int parts = w.Alloc(partCount * 16);
        w.U32(header + 8, (uint)count);
        w.Pointer(header + 0x10, parts);
        w.U32(header + 0x20, (uint)partCount);
        for (int p = 0; p < partCount; p++)
        {
            int items = Math.Min(partItems, count - (p * partItems));
            int data = w.Alloc(Math.Max(1, items * size));
            w.Pointer(parts + (p * 16), data);
            w.U32(parts + (p * 16) + 8, (uint)Math.Max(0, items));
            for (int k = 0; k < items; k++)
            {
                write(data + (k * size), (p * partItems) + k);
            }
        }

        return header;
    }

    // The road graph's structs, by the hashes the game's schema gives them.
    private const uint NodeStruct = 0x0C69A100, NodeCore = 0xA2A107F9, Address = 0x06267D2F, LinkStruct = 0x0F2DA4C2;

    /// <summary>The road graph's node resource: one node per position, links listed in order (each node's count given).</summary>
    public static byte[] RoadNodes(Vector3[] positions, int[] linkCounts, ulong[]? flags = null, byte[]? classes = null)
    {
        byte[] data = new byte[positions.Length * 60];
        int first = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            Span<byte> r = data.AsSpan(i * 60);
            BinaryPrimitives.WriteSingleLittleEndian(r, positions[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(r[4..], positions[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(r[8..], positions[i].Z);
            BinaryPrimitives.WriteUInt64LittleEndian(r[0x0C..], flags?[i] ?? 0);
            BinaryPrimitives.WriteUInt16LittleEndian(r[0x16..], (ushort)i); // own address (area 0, index)
            BinaryPrimitives.WriteUInt32LittleEndian(r[0x20..], 0x1234_5678);
            BinaryPrimitives.WriteHalfLittleEndian(r[0x24..], (Half)13.4f);
            r[0x2B] = classes?[i] ?? 2;
            r[0x2C] = (byte)linkCounts[i];
            r[0x2D] = 3;
            BinaryPrimitives.WriteUInt32LittleEndian(r[0x38..], (uint)first);
            first += linkCounts[i];
        }

        (uint, uint, (uint Name, uint Offset, byte Type, uint Reference)[])[] structs =
        [
            (NodeStruct, 60, [(0x14DDBC4D, 0, 0x05, NodeCore), (0x77487F26, 0x34, 0x05, Address), (0x7C2BFB66, 0x38, 0x15, 0)]),
            (NodeCore, 52, [(0x0C928991, 0, 0x32, 0), (0x4B621302, 0x0C, 0x65, 0), (0x65F1B6A3, 0x14, 0x05, Address), (0xD2CFA3BC, 0x20, 0x4A, 0), (0x3B407343, 0x24, 0x20, 0), (0xBD3CA0C8, 0x2A, 0x60, 0), (0xBDA79497, 0x2B, 0x60, 0), (0x12F96053, 0x2C, 0x11, 0), (0x3D3377EC, 0x2D, 0x11, 0)]),
            (Address, 4, [(0x9E70E58E, 0, 0x13, 0), (0x3DBCF2F4, 2, 0x13, 0)]),
        ];
        return Meta(structs, [(NodeStruct, data)]);
    }

    /// <summary>The road graph's link resource: each link's target node and stored length.</summary>
    public static byte[] RoadLinks((int Target, int Length)[] links)
    {
        byte[] data = new byte[links.Length * 20];
        for (int i = 0; i < links.Length; i++)
        {
            Span<byte> r = data.AsSpan(i * 20);
            BinaryPrimitives.WriteUInt16LittleEndian(r[2..], (ushort)links[i].Target);
            BinaryPrimitives.WriteUInt16LittleEndian(r[4..], (ushort)links[i].Length);
            r[6] = 1;
            r[7] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(r[0x0C..], 0x400);
        }

        (uint, uint, (uint Name, uint Offset, byte Type, uint Reference)[])[] structs =
        [
            (LinkStruct, 20, [(0x888306FE, 0, 0x05, Address), (0x75B2CEA8, 4, 0x13, 0), (0x5E323133, 6, 0x11, 0), (0xD85153A7, 7, 0x11, 0), (0x4B621302, 0x0C, 0x65, 0)]),
            (Address, 4, [(0x9E70E58E, 0, 0x13, 0), (0x3DBCF2F4, 2, 0x13, 0)]),
        ];
        return Meta(structs, [(LinkStruct, data)]);
    }

    /// <summary>A 0DRP system part with these structs (fields by name hash) and blocks, as <see cref="MetaTestData"/> lays them out.</summary>
    private static byte[] Meta((uint Hash, uint Size, (uint Name, uint Offset, byte Type, uint Reference)[] Fields)[] structs, (uint Type, byte[] Data)[] blocks)
    {
        const int StructTable = 0x100, BlockTable = 0x200, FieldArea = 0x300, DataArea = 0x800;
        int[] addresses = new int[blocks.Length];
        int position = DataArea;
        for (int i = 0; i < blocks.Length; i++)
        {
            addresses[i] = position;
            position = (position + blocks[i].Data.Length + 15) & ~15;
        }

        byte[] system = new byte[position + 16];
        Span<byte> s = system;
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], 0x5000_0060);
        s[0x68] = (byte)TextureTestData.Blocks(system.Length);
        "0DRP"u8.CopyTo(s[0x10..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x14..], 122);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x20..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(s[0x28..], 0x5000_0000UL + StructTable);
        BinaryPrimitives.WriteUInt64LittleEndian(s[0x38..], 0x5000_0000UL + BlockTable);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x48..], (ushort)structs.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x4C..], (ushort)blocks.Length);
        int fieldAt = FieldArea;
        for (int i = 0; i < structs.Length; i++)
        {
            int row = StructTable + (i * 32);
            BinaryPrimitives.WriteUInt32LittleEndian(s[row..], structs[i].Hash);
            BinaryPrimitives.WriteUInt64LittleEndian(s[(row + 0x10)..], 0x5000_0000UL + (ulong)fieldAt);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(row + 0x18)..], structs[i].Size);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(row + 0x1E)..], (ushort)structs[i].Fields.Length);
            foreach ((uint name, uint offset, byte type, uint reference) in structs[i].Fields)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(s[fieldAt..], name);
                BinaryPrimitives.WriteUInt32LittleEndian(s[(fieldAt + 4)..], offset);
                s[fieldAt + 8] = type;
                BinaryPrimitives.WriteUInt32LittleEndian(s[(fieldAt + 12)..], reference);
                fieldAt += 16;
            }
        }

        for (int i = 0; i < blocks.Length; i++)
        {
            int row = BlockTable + (i * 16);
            BinaryPrimitives.WriteUInt32LittleEndian(s[row..], blocks[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(row + 4)..], (uint)blocks[i].Data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(s[(row + 8)..], 0x5000_0000UL + (ulong)addresses[i]);
            blocks[i].Data.CopyTo(s[addresses[i]..]);
        }

        return system;
    }
}
