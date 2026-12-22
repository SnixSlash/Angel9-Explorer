using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Angel9.Core.Hashing;
using Angel9.Formats.Metadata;

namespace Angel9.Tests;

/// <summary>A synthetic entity for map resources.</summary>
internal sealed record MapEntity(
    string Archetype,
    Vector3 Position,
    Quaternion WorldRotation,
    int LodLevel = 0,
    int ParentIndex = -1,
    int ParentInstance = -1,
    float LodDistance = -1,
    float ChildLodDistance = 0,
    int NumChildren = 0,
    float ScaleXY = 1,
    float ScaleZ = 1,
    uint Flags = 0x180090);

/// <summary>A synthetic prop batch: one model, instances as (world position, Z turn in radians, scale).</summary>
internal sealed record MapBatch(string Archetype, (Vector3 Position, float Yaw, Vector3 Scale)[] Instances, int LodLevel = 0, float LodDistance = -1);

/// <summary>A synthetic archetype definition.</summary>
internal sealed record MapArchetype(string Name, float LodDistance, Vector3 Min, Vector3 Max);

/// <summary>A synthetic interior definition: its own entities, and entity sets.</summary>
internal sealed record MapInterior(string Name, MapEntity[] Entities, (string Name, MapEntity[] Entities)[] Sets);

/// <summary>
/// Synthetic map placement resources (0DRP metadata) in the shape the real ones have: CMapData
/// with an entities array of pointers, instanced prop and grass batches whose instances are in
/// the graphics part, CMapTypes with archetypes and interiors. The schemas deliberately put
/// fields at other offsets than the game does (and parentIndex as s32), so tests show the
/// readers follow each resource's schema rather than fixed offsets.
/// </summary>
internal static class MapTestData
{
    private const byte Hash = MetaTypes.Hash, U32 = MetaTypes.UInt32, F32 = MetaTypes.Float32, Vec3 = MetaTypes.Vector3, Vec4 = MetaTypes.Vector4;
    private const byte Arr = MetaTypes.Array, Ptr = MetaTypes.Pointer, Str = MetaTypes.Struct;

    public static uint S(string name) => Joaat.Hash(Encoding.UTF8.GetBytes(name));

    public static uint Name(string value) => Joaat.HashName(value);

    private static readonly uint MapData = S("CMapData"), MapTypes = S("CMapTypes"), EntityDef = S("CEntityDef"), MloInstance = S("CMloInstanceDef");
    private static readonly uint Instanced = S("rage__fwInstancedMapData"), PropBatch = S("rage__fwPropInstanceListDef");
    private static readonly uint PropInstance = S("rage__fwPropInstanceListDef__InstanceData"), GrassBatch = S("rage__fwGrassInstanceListDef");
    private static readonly uint GrassInstance = S("rage__fwGrassInstanceListDef__InstanceData"), Box = 0xF377E8C8;
    private static readonly uint BaseArchetype = S("CBaseArchetypeDef"), MloArchetype = S("CMloArchetypeDef"), EntitySet = S("CMloEntitySet");

    private record Field(string? Name, int Offset, byte Type, ushort Element = 0, uint Reference = 0);

    private static readonly Field[] EntityFields =
    [
        new("archetypeName", 0x00, Hash), new("flags", 0x04, U32), new("position", 0x10, Vec3), new("rotation", 0x20, Vec4),
        new("scaleXY", 0x30, F32), new("scaleZ", 0x34, F32), new("parentIndex", 0x38, MetaTypes.Int32), new("parentInstance", 0x3C, MetaTypes.Int16),
        new("lodDist", 0x40, F32), new("childLodDist", 0x44, F32), new("numChildren", 0x48, MetaTypes.UInt16), new("lodLevel", 0x4A, MetaTypes.Enum8),
    ];

    private static readonly (uint Hash, int Size, Field[] Fields)[] Schema =
    [
        (MapData, 0x60,
        [
            new("name", 0x00, Hash), new("parent", 0x04, Hash), new("flags", 0x08, U32), new("name64", 0x10, MetaTypes.Hash64), new("parent64", 0x18, MetaTypes.Hash64),
            new(null, 0, Ptr), new("entities", 0x20, Arr, Element: 5), new("instancedData", 0x30, Str, Reference: Instanced),
            new("entitiesExtentsMin", 0x40, MetaTypes.Vector3Padded), new("entitiesExtentsMax", 0x50, MetaTypes.Vector3Padded),
        ]),
        (EntityDef, 0x50, EntityFields),
        (MloInstance, 0x70,
        [
            .. EntityFields, new("groupId", 0x50, U32), new("floorId", 0x54, U32), new(null, 0, Hash), new("defaultEntitySets", 0x58, Arr, Element: 14),
            new("numExitPortals", 0x68, U32), new("MLOInstflags", 0x6C, U32),
        ]),
        (Instanced, 0x20,
        [
            new(null, 0, Str, Reference: PropBatch), new("PropInstanceList", 0x00, Arr, Element: 0),
            new(null, 0, Str, Reference: GrassBatch), new("GrassInstanceList", 0x10, Arr, Element: 2),
        ]),
        (PropBatch, 0x80, [.. EntityFields, new(null, 0, Str, Reference: PropInstance), new("InstanceList", 0x50, Arr, Element: 12), new("BatchAABB", 0x60, Str, Reference: Box)]),
        (PropInstance, 0x40, [new("Tint", 0x34, U32)]),
        (GrassBatch, 0xA0,
        [
            .. EntityFields, new("BatchAABB", 0x50, Str, Reference: Box), new(null, 0, Str, Reference: GrassInstance), new("InstanceList", 0x70, Arr, Element: 13),
            new("ScaleRange", 0x80, Vec3), new("OrientToTerrain", 0x90, F32),
        ]),
        (GrassInstance, 0x10, []),
        (Box, 0x20, [new("min", 0x00, Vec4), new("max", 0x10, Vec4)]),
        (MapTypes, 0x18, [new("name", 0x00, Hash), new(null, 0, Ptr), new("archetypes", 0x08, Arr, Element: 1)]),
        (BaseArchetype, 0x50,
        [
            new("name", 0x00, Hash), new("lodDist", 0x04, F32), new("bbMin", 0x10, Vec3), new("bbMax", 0x20, Vec3), new("bsCentre", 0x30, Vec3),
            new("bsRadius", 0x3C, F32), new("hdTextureDist", 0x40, F32), new("flags", 0x44, U32), new("assetName", 0x48, Hash),
        ]),
        (MloArchetype, 0x80,
        [
            new("name", 0x00, Hash), new("lodDist", 0x04, F32), new("bbMin", 0x10, Vec3), new("bbMax", 0x20, Vec3), new("bsCentre", 0x30, Vec3),
            new("bsRadius", 0x3C, F32), new("hdTextureDist", 0x40, F32), new("flags", 0x44, U32), new("assetName", 0x48, Hash),
            new(null, 0, Ptr), new("entities", 0x50, Arr, Element: 9), new(null, 0, Str, Reference: EntitySet), new("entitySets", 0x60, Arr, Element: 11),
            new("rooms", 0x70, Arr),
        ]),
        (EntitySet, 0x18, [new("name", 0x00, Hash), new(null, 0, Ptr), new("entities", 0x08, Arr, Element: 1)]),
    ];

    /// <summary>A pool reference: (offset &lt;&lt; 20) | block.</summary>
    public static ulong Ref(int block, int offset = 0) => ((ulong)offset << 20) | (uint)block;

    /// <summary>A map file (CMapData) placing entities, interior placements and batches.</summary>
    /// <param name="interiors">Interior placements: the entity, the interior's name and default entity sets.</param>
    public static (byte[] System, byte[] Graphics) MapFile(
        string name,
        string? parent,
        MapEntity[] entities,
        (MapEntity Entity, string[] DefaultSets)[]? interiors = null,
        MapBatch[]? batches = null,
        (string Archetype, int Count)[]? grass = null)
    {
        interiors ??= [];
        batches ??= [];
        grass ??= [];
        var b = new Builder();

        // Blocks: 1 CMapData, 2 entities, 3 interior placements, 4 pointers, 5 prop batches,
        // 6 prop instances (graphics), 7 grass batches, 8 grass instances (graphics), 9 set names.
        byte[] map = new byte[0x60];
        W32(map, 0x00, Name(name));
        W32(map, 0x04, parent is null ? 0 : Name(parent));
        W64(map, 0x10, 0x1000_0000_0000_0000UL | Name(name));
        W64(map, 0x18, parent is null ? 0 : 0x1000_0000_0000_0000UL | Name(parent));
        W64(map, 0x20, Ref(4));
        W16(map, 0x28, entities.Length + interiors.Length);
        W64(map, 0x30, Ref(5));
        W16(map, 0x38, batches.Length);
        W64(map, 0x40, Ref(7));
        W16(map, 0x48, grass.Length);

        byte[] entityBlock = new byte[Math.Max(1, entities.Length) * 0x50];
        for (int i = 0; i < entities.Length; i++)
        {
            WriteEntity(entityBlock.AsSpan(i * 0x50), entities[i]);
        }

        byte[] mloBlock = new byte[Math.Max(1, interiors.Length) * 0x70];
        var setNames = new List<uint>();
        for (int i = 0; i < interiors.Length; i++)
        {
            Span<byte> r = mloBlock.AsSpan(i * 0x70);
            WriteEntity(r, interiors[i].Entity, rotationAsIs: true);
            W32(r, 0x50, 7);
            W64(r, 0x58, Ref(9, setNames.Count * 4));
            W16(r, 0x60, interiors[i].DefaultSets.Length);
            setNames.AddRange(interiors[i].DefaultSets.Select(Name));
        }

        byte[] pointers = new byte[Math.Max(1, entities.Length + interiors.Length) * 8];
        for (int i = 0; i < entities.Length; i++)
        {
            W64(pointers, i * 8, Ref(2, i * 0x50));
        }

        for (int i = 0; i < interiors.Length; i++)
        {
            W64(pointers, (entities.Length + i) * 8, Ref(3, i * 0x70));
        }

        byte[] batchBlock = new byte[Math.Max(1, batches.Length) * 0x80];
        var instances = new List<byte>();
        for (int i = 0; i < batches.Length; i++)
        {
            Span<byte> r = batchBlock.AsSpan(i * 0x80);
            MapBatch batch = batches[i];
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach ((Vector3 p, _, _) in batch.Instances)
            {
                min = Vector3.Min(min, p - Vector3.One);
                max = Vector3.Max(max, p + Vector3.One);
            }

            WriteEntity(r, new MapEntity(batch.Archetype, (min + max) / 2, Quaternion.Identity, batch.LodLevel, LodDistance: batch.LodDistance));
            W64(r, 0x50, Ref(6, instances.Count));
            W16(r, 0x58, batch.Instances.Length);
            WVec(r, 0x60, min);
            WVec(r, 0x70, max);
            foreach ((Vector3 p, float yaw, Vector3 s) in batch.Instances)
            {
                instances.AddRange(Instance(p, yaw, s));
            }
        }

        byte[] grassBlock = new byte[Math.Max(1, grass.Length) * 0xA0];
        int grassInstances = 0;
        var grassData = new List<byte>();
        for (int i = 0; i < grass.Length; i++)
        {
            Span<byte> r = grassBlock.AsSpan(i * 0xA0);
            WriteEntity(r, new MapEntity(grass[i].Archetype, new Vector3(5, 5, 0), Quaternion.Identity));
            WVec(r, 0x50, new Vector3(0, 0, 0));
            WVec(r, 0x60, new Vector3(10, 10, 2));
            W64(r, 0x70, Ref(8, grassInstances * 16));
            W16(r, 0x78, grass[i].Count);
            WVec(r, 0x80, GrassScaleRange);
            BitConverter.GetBytes(1f).CopyTo(r[0x90..]);
            grassInstances += grass[i].Count;
            for (int k = 0; k < grass[i].Count; k++)
            {
                grassData.AddRange(GrassInstanceBytes(k));
            }
        }

        b.Block(MapData, map);
        b.Block(EntityDef, entityBlock);
        b.Block(MloInstance, mloBlock);
        b.Block(MetaTypes.Pointer, pointers);
        b.Block(PropBatch, batchBlock);
        b.Block(PropInstance, instances.Count == 0 ? new byte[0x40] : [.. instances], graphics: true);
        b.Block(GrassBatch, grassBlock);
        b.Block(GrassInstance, grassInstances == 0 ? new byte[16] : [.. grassData], graphics: true);
        b.Block(MetaTypes.Hash, setNames.Count == 0 ? new byte[4] : [.. setNames.SelectMany(BitConverter.GetBytes)]);
        return b.Finish();
    }

    /// <summary>Every synthetic grass batch's box and scale range.</summary>
    public static readonly Vector3 GrassMin = new(0, 0, 0), GrassMax = new(10, 10, 2), GrassScaleRange = new(0.5f, 1.5f, 0);

    /// <summary>
    /// The stored bytes of the <paramref name="k"/>th instance of a synthetic grass batch: its
    /// position as 16-bit fractions of the box, NormalX and NormalY, an RGB colour, a scale byte.
    /// </summary>
    public static byte[] GrassInstanceBytes(int k)
    {
        byte[] r = new byte[16];
        BitConverter.GetBytes((ushort)(k * 0x1000 % 0x10000)).CopyTo(r, 0);
        BitConverter.GetBytes((ushort)0xFFFF).CopyTo(r, 2);
        BitConverter.GetBytes((ushort)0x8000).CopyTo(r, 4);
        r[6] = 128;
        r[7] = 255;
        r[8] = (byte)(10 + k);
        r[9] = 20;
        r[10] = 30;
        r[11] = (byte)(k * 51 % 256);
        return r;
    }

    /// <summary>A CMapTypes file defining archetypes and interiors (with their entities).</summary>
    public static (byte[] System, byte[] Graphics) TypesFile(string name, MapArchetype[] archetypes, MapInterior[]? interiors = null)
    {
        interiors ??= [];
        var b = new Builder();

        // Blocks: 1 CMapTypes, 2 base archetypes, 3 interior archetypes, 4 archetype pointers,
        // 5 entities (interiors' and sets'), 6 entity pointers, 7 entity sets.
        int total = archetypes.Length + interiors.Length;
        byte[] types = new byte[0x18];
        W32(types, 0x00, Name(name));
        W64(types, 0x08, Ref(4));
        W16(types, 0x10, total);

        byte[] baseBlock = new byte[Math.Max(1, archetypes.Length) * 0x50];
        for (int i = 0; i < archetypes.Length; i++)
        {
            WriteArchetype(baseBlock.AsSpan(i * 0x50), archetypes[i]);
        }

        var entityRecords = new List<MapEntity>();
        var entityPointers = new List<ulong>();
        var sets = new List<byte>();
        byte[] mloBlock = new byte[Math.Max(1, interiors.Length) * 0x80];
        for (int i = 0; i < interiors.Length; i++)
        {
            Span<byte> r = mloBlock.AsSpan(i * 0x80);
            MapInterior interior = interiors[i];
            WriteArchetype(r, new MapArchetype(interior.Name, 300, new Vector3(-10), new Vector3(10)));
            W64(r, 0x50, Ref(6, entityPointers.Count * 8));
            W16(r, 0x58, interior.Entities.Length);
            AddEntities(interior.Entities);
            W64(r, 0x60, Ref(7, sets.Count));
            W16(r, 0x68, interior.Sets.Length);
            W64(r, 0x70, Ref(5));
            W16(r, 0x78, 3); // rooms, counted only
            foreach ((string setName, MapEntity[] members) in interior.Sets)
            {
                byte[] set = new byte[0x18];
                W32(set, 0x00, Name(setName));
                W64(set, 0x08, Ref(6, entityPointers.Count * 8));
                W16(set, 0x10, members.Length);
                AddEntities(members);
                sets.AddRange(set);
            }
        }

        byte[] pointers = new byte[Math.Max(1, total) * 8];
        for (int i = 0; i < archetypes.Length; i++)
        {
            W64(pointers, i * 8, Ref(2, i * 0x50));
        }

        for (int i = 0; i < interiors.Length; i++)
        {
            W64(pointers, (archetypes.Length + i) * 8, Ref(3, i * 0x80));
        }

        byte[] entityBlock = new byte[Math.Max(1, entityRecords.Count) * 0x50];
        for (int i = 0; i < entityRecords.Count; i++)
        {
            WriteEntity(entityBlock.AsSpan(i * 0x50), entityRecords[i]);
        }

        b.Block(MapTypes, types);
        b.Block(BaseArchetype, baseBlock);
        b.Block(MloArchetype, mloBlock);
        b.Block(MetaTypes.Pointer, pointers);
        b.Block(EntityDef, entityBlock);
        b.Block(MetaTypes.Pointer, entityPointers.Count == 0 ? new byte[8] : [.. entityPointers.SelectMany(BitConverter.GetBytes)]);
        b.Block(EntitySet, sets.Count == 0 ? new byte[0x18] : [.. sets]);
        return b.Finish();

        void AddEntities(MapEntity[] list)
        {
            foreach (MapEntity entity in list)
            {
                entityPointers.Add(Ref(5, entityRecords.Count * 0x50));
                entityRecords.Add(entity);
            }
        }
    }

    /// <summary>
    /// An archive of resources, each 16 zero bytes then zlib blocks. With
    /// <paramref name="storeGraphics"/>, a resource's graphics part follows its system part as
    /// plain bytes, as some real metadata resources store it. With
    /// <paramref name="storeSystemFrom"/>, the system part is two blocks: a zlib stream up to that
    /// offset, then the rest as plain bytes (the page map is changed to say two).
    /// </summary>
    public static byte[] Archive(IReadOnlyList<(byte[] System, byte[] Graphics)> resources, bool storeGraphics = false, int storeSystemFrom = 0)
    {
        var stream = new MemoryStream();
        stream.Write("9FPR"u8);
        stream.Write(BitConverter.GetBytes(0x1000u));
        stream.Write(new byte[0x1000 - 8]);
        foreach ((byte[] system, byte[] graphics) in resources)
        {
            Pad(stream, 4096);
            stream.Write(new byte[16]);
            if (storeSystemFrom > 0 && system.Length > storeSystemFrom)
            {
                byte[] copy = [.. system];
                copy[0x68] = 2;
                stream.Write(TestData.ZlibCompress(copy.AsSpan(0, storeSystemFrom)));
                Pad(stream, 16);
                stream.Write(copy.AsSpan(storeSystemFrom));
                Pad(stream, 16);
            }
            else
            {
                WriteBlocks(stream, system);
            }
            if (graphics.Length == 0)
            {
                continue;
            }

            if (storeGraphics)
            {
                stream.Write(graphics);
                Pad(stream, 16);
            }
            else
            {
                WriteBlocks(stream, graphics);
            }
        }

        Pad(stream, 4096);
        return stream.ToArray();
    }

    private static void WriteBlocks(MemoryStream stream, byte[] data)
    {
        for (int position = 0; position < data.Length; position += 65536)
        {
            stream.Write(TestData.ZlibCompress(data.AsSpan(position, Math.Min(65536, data.Length - position))));
            Pad(stream, 16);
        }
    }

    private static void Pad(MemoryStream stream, int alignment) =>
        stream.Write(new byte[(int)((alignment - (stream.Position % alignment)) % alignment)]);

    /// <summary>
    /// A prop instance's 64 bytes as the game stores them: three vec4s, each the image of one model
    /// axis (turned about Z, scaled) with one translation component in w; tint 0xFF00FF00.
    /// </summary>
    public static byte[] Instance(Vector3 position, float yaw, Vector3 scale)
    {
        byte[] r = new byte[0x40];
        float c = MathF.Cos(yaw), s = MathF.Sin(yaw);
        float[,] m =
        {
            { c * scale.X, s * scale.X, 0 },
            { -s * scale.Y, c * scale.Y, 0 },
            { 0, 0, scale.Z },
        };
        float[] t = [position.X, position.Y, position.Z];
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                WF(r, (row * 16) + (col * 4), m[row, col]);
            }

            WF(r, (row * 16) + 12, t[row]);
        }

        WF(r, 0x30, 1 / scale.X);
        W32(r, 0x34, 0xFF00FF00);
        return r;
    }

    /// <param name="rotationAsIs">Interior placements store their rotation as it is; other entities store the inverse.</param>
    private static void WriteEntity(Span<byte> r, MapEntity e, bool rotationAsIs = false)
    {
        Quaternion stored = rotationAsIs ? e.WorldRotation : Quaternion.Conjugate(e.WorldRotation);
        W32(r, 0x00, Name(e.Archetype));
        W32(r, 0x04, e.Flags);
        WVec(r, 0x10, e.Position);
        WF(r, 0x20, stored.X);
        WF(r, 0x24, stored.Y);
        WF(r, 0x28, stored.Z);
        WF(r, 0x2C, stored.W);
        WF(r, 0x30, e.ScaleXY);
        WF(r, 0x34, e.ScaleZ);
        BinaryPrimitives.WriteInt32LittleEndian(r[0x38..], e.ParentIndex);
        BinaryPrimitives.WriteInt16LittleEndian(r[0x3C..], (short)e.ParentInstance);
        WF(r, 0x40, e.LodDistance);
        WF(r, 0x44, e.ChildLodDistance);
        W16(r, 0x48, e.NumChildren);
        r[0x4A] = (byte)e.LodLevel;
    }

    private static void WriteArchetype(Span<byte> r, MapArchetype a)
    {
        W32(r, 0x00, Name(a.Name));
        WF(r, 0x04, a.LodDistance);
        WVec(r, 0x10, a.Min);
        WVec(r, 0x20, a.Max);
        Vector3 centre = (a.Min + a.Max) / 2;
        WVec(r, 0x30, centre);
        WF(r, 0x3C, (a.Max - centre).Length());
        WF(r, 0x40, 20);
        W32(r, 0x48, Name(a.Name));
    }

    private static void W16(Span<byte> d, int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(d[at..], (ushort)v);

    private static void W32(Span<byte> d, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d[at..], v);

    private static void W64(Span<byte> d, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d[at..], v);

    private static void WF(Span<byte> d, int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(d[at..], v);

    private static void WVec(Span<byte> d, int at, Vector3 v)
    {
        WF(d, at, v.X);
        WF(d, at + 4, v.Y);
        WF(d, at + 8, v.Z);
    }

    /// <summary>Lays out a 0DRP resource: header, struct table, fields, block table, blocks.</summary>
    private sealed class Builder
    {
        private readonly List<(uint Type, byte[] Data, bool Graphics)> _blocks = [];

        public void Block(uint type, byte[] data, bool graphics = false) => _blocks.Add((type, data, graphics));

        public (byte[] System, byte[] Graphics) Finish()
        {
            const int StructTable = 0x100;
            int fieldArea = StructTable + (Schema.Length * 32);
            int blockTable = (fieldArea + (Schema.Sum(s => s.Fields.Length) * 16) + 15) & ~15;
            int position = (blockTable + (_blocks.Count * 16) + 15) & ~15;
            int graphicsLength = 0;
            int[] addresses = new int[_blocks.Count];
            for (int i = 0; i < _blocks.Count; i++)
            {
                if (_blocks[i].Graphics)
                {
                    addresses[i] = graphicsLength;
                    graphicsLength = (graphicsLength + _blocks[i].Data.Length + 15) & ~15;
                }
                else
                {
                    addresses[i] = position;
                    position = (position + _blocks[i].Data.Length + 15) & ~15;
                }
            }

            byte[] system = new byte[position + 16];
            byte[] graphics = new byte[graphicsLength];
            Span<byte> s = system;
            W64(s, 0x08, 0x5000_0060);
            "0DRP"u8.CopyTo(s[0x10..]);
            W32(s, 0x14, 122);
            W32(s, 0x20, 1);
            W64(s, 0x28, 0x5000_0000UL + StructTable);
            W64(s, 0x38, 0x5000_0000UL + (ulong)blockTable);
            W16(s, 0x48, Schema.Length);
            W16(s, 0x4C, _blocks.Count);
            s[0x68] = (byte)TextureTestData.Blocks(system.Length);
            s[0x69] = (byte)(graphicsLength == 0 ? 0 : TextureTestData.Blocks(graphicsLength));

            int fieldAt = fieldArea;
            for (int i = 0; i < Schema.Length; i++)
            {
                int row = StructTable + (i * 32);
                W32(s, row, Schema[i].Hash);
                W64(s, row + 0x10, 0x5000_0000UL + (ulong)fieldAt);
                W32(s, row + 0x18, (uint)Schema[i].Size);
                W16(s, row + 0x1E, Schema[i].Fields.Length);
                foreach (Field f in Schema[i].Fields)
                {
                    W32(s, fieldAt, f.Name is null ? MetaField.ElementDescriptor : S(f.Name));
                    W32(s, fieldAt + 4, (uint)f.Offset);
                    s[fieldAt + 8] = f.Type;
                    W16(s, fieldAt + 10, f.Element);
                    W32(s, fieldAt + 12, f.Reference);
                    fieldAt += 16;
                }
            }

            for (int i = 0; i < _blocks.Count; i++)
            {
                int row = blockTable + (i * 16);
                W32(s, row, _blocks[i].Type);
                W32(s, row + 4, (uint)_blocks[i].Data.Length);
                if (_blocks[i].Graphics)
                {
                    W64(s, row + 8, 0x6000_0000UL + (ulong)addresses[i]);
                    _blocks[i].Data.CopyTo(graphics, addresses[i]);
                }
                else
                {
                    W64(s, row + 8, 0x5000_0000UL + (ulong)addresses[i]);
                    _blocks[i].Data.CopyTo(system, addresses[i]);
                }
            }

            return (system, graphics);
        }
    }
}
