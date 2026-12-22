using System.Buffers.Binary;
using System.Numerics;
using Angel9.Formats.Metadata;

namespace Angel9.Formats.World;

/// <summary>An interior placement as read, before interiors are matched up.</summary>
internal readonly record struct RawPlacement(int Entity, uint GroupId, uint FloorId, uint Flags, int ExitPortals, uint[] DefaultEntitySets);

/// <summary>An interior definition as read, with its entities in its own space.</summary>
internal sealed record RawInterior(int Archetype, WorldEntity[] Entities, (uint Name, WorldEntity[] Entities)[] Sets, int Rooms, int Portals);

/// <summary>What one map resource holds, as read.</summary>
internal sealed class MapResourceContent
{
    public int Archive;
    public long EntryOffset;
    public MapFile File;
    public WorldEntity[] Entities = [];
    public RawPlacement[] Placements = [];
    public PropBatch[] Batches = [];
    public PropInstance[] Instances = [];
    public GrassBatch[] Grass = [];
    public ArchetypeDef[] Archetypes = [];
    public RawInterior[] Interiors = [];

    /// <summary>Every CEntityDef record in the resource's blocks, however it is used.</summary>
    public int EntityRecords;

    /// <summary>Entity records no map data or interior refers to (entity groups and the like).</summary>
    public int OtherEntityRecords;

    public long GrassInstances;

    /// <summary>Entity rotations whose length is not 1 within 0.001.</summary>
    public int NonUnitRotations;

    /// <summary>Prop instances whose translation lies outside their batch's box (by more than 1 m).</summary>
    public int InstancesOutsideBatch;

    /// <summary>Prop instances whose matrix is not a rotation with a positive scale per axis.</summary>
    public int BadInstanceMatrices;

    /// <summary>Records or arrays that could not be read, with why.</summary>
    public List<string>? Problems;

    public void Problem(string text) => (Problems ??= []).Add(text);
}

/// <summary>
/// Reads map placement resources (0DRP metadata whose root is CMapData or CMapTypes) into typed
/// records, through each resource's own schema: field offsets come from the field names, so a
/// change of layout is followed or reported rather than misread. One per thread.
/// </summary>
internal sealed class MapResourceReader
{
    private const float NonUnitTolerance = 0.001f;

    private readonly Dictionary<StructLayout, EntityFields?> _entityFields = [];
    private readonly List<WorldEntity> _entities = [];
    private readonly Dictionary<(int Block, int Offset), int> _entityAt = [];
    private readonly List<PropBatch> _batches = [];
    private readonly List<PropInstance> _instances = [];
    private readonly List<GrassBatch> _grass = [];
    private readonly List<ArchetypeDef> _archetypes = [];
    private readonly List<RawInterior> _interiors = [];
    private readonly List<RawPlacement> _placements = [];
    private readonly HashSet<(int Block, int Offset)> _used = [];

    /// <summary>True if a resource with these block types is worth reading in full.</summary>
    public static bool IsMapResource(IReadOnlyList<uint> blockTypes)
    {
        foreach (uint type in blockTypes)
        {
            if (type == MapSchema.MapData || type == MapSchema.MapTypes)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads the map content of an opened resource, or returns null if it holds none.</summary>
    public MapResourceContent? Read(MetaView view)
    {
        _entities.Clear();
        _entityAt.Clear();
        _batches.Clear();
        _instances.Clear();
        _grass.Clear();
        _archetypes.Clear();
        _interiors.Clear();
        _placements.Clear();
        _used.Clear();

        var content = new MapResourceContent();
        int mapBlock = FindBlock(view, MapSchema.MapData);
        int typesBlock = FindBlock(view, MapSchema.MapTypes);
        if (mapBlock == 0 && typesBlock == 0)
        {
            return null;
        }

        content.EntityRecords = CountEntityRecords(view);
        if (mapBlock != 0)
        {
            content.File.Space = MapSpace.World;
            ReadMapData(view, mapBlock, content);
        }
        else
        {
            content.File.Space = MapSpace.Other;
        }

        if (typesBlock != 0)
        {
            ReadMapTypes(view, typesBlock, content);
            if (mapBlock == 0 && _interiors.Count > 0)
            {
                content.File.Space = MapSpace.Interior;
            }
        }

        int interiorEntities = 0;
        foreach (RawInterior interior in _interiors)
        {
            interiorEntities += interior.Entities.Length;
        }

        content.Entities = [.. _entities];
        content.Placements = [.. _placements];
        content.Batches = [.. _batches];
        content.Instances = [.. _instances];
        content.Grass = [.. _grass];
        content.Archetypes = [.. _archetypes];
        content.Interiors = [.. _interiors];
        content.OtherEntityRecords = Math.Max(0, content.EntityRecords - _used.Count);
        return content;
    }

    internal static int FindBlock(MetaView view, uint type)
    {
        for (int i = 0; i < view.Blocks.Count; i++)
        {
            if (view.Blocks[i].Type == type && view.Blocks[i].Size > 0)
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>Every CEntityDef record in the resource's blocks.</summary>
    public static int CountEntityRecords(MetaView view)
    {
        StructLayout? layout = view.Layout(MapSchema.EntityDef);
        if (layout is null || layout.Size <= 0)
        {
            return 0;
        }

        int count = 0;
        foreach (MetaBlockRow block in view.Blocks)
        {
            if (block.Type == MapSchema.EntityDef)
            {
                count += block.Size / layout.Size;
            }
        }

        return count;
    }

    private void ReadMapData(MetaView view, int block, MapResourceContent content)
    {
        StructLayout? layout = view.Layout(MapSchema.MapData);
        ReadOnlySpan<byte> record = view.Data(block);
        if (layout is null || record.Length < layout.Size)
        {
            content.Problem("CMapData is not in the schema or its block is short.");
            return;
        }

        ref MapFile file = ref content.File;
        file.NameHash = U32(record, layout, MapSchema.Name);
        file.Name64 = U64(record, layout, MapSchema.Name64);
        file.ParentHash = U32(record, layout, MapSchema.Parent);
        file.Parent64 = U64(record, layout, MapSchema.Parent64);
        file.Group = U64(record, layout, MapSchema.MapGroup);
        file.RegionCode = U32(record, layout, MapSchema.RegionCode);
        file.Flags = U32(record, layout, MapSchema.Flags);
        file.ContentFlags = U32(record, layout, MapSchema.ContentFlags);
        file.StreamingMin = Vec3(record, layout, MapSchema.StreamingExtentsMin);
        file.StreamingMax = Vec3(record, layout, MapSchema.StreamingExtentsMax);
        file.EntitiesMin = Vec3(record, layout, MapSchema.EntitiesExtentsMin);
        file.EntitiesMax = Vec3(record, layout, MapSchema.EntitiesExtentsMax);

        // The entities array lists pointers to records, each a CEntityDef or a subclass such as
        // CMloInstanceDef; the block a pointer leads into says which. Its order is the LOD slots'.
        if (layout.Field(MapSchema.Entities) is { } entities && view.TryArray(record, entities, out int arrayBlock, out int arrayOffset, out int count) && count > 0)
        {
            ReadOnlySpan<byte> pointers = view.Data(arrayBlock);
            for (int i = 0; i < count; i++)
            {
                int at = arrayOffset + (i * 8);
                if (at + 8 > pointers.Length)
                {
                    content.Problem($"The entities array runs past its block after {i} of {count}.");
                    break;
                }

                if (!view.TryResolve(BinaryPrimitives.ReadUInt64LittleEndian(pointers[at..]), out int entityBlock, out int entityOffset))
                {
                    content.Problem($"Entity {i} points nowhere.");
                    continue;
                }

                uint type = view.Blocks[entityBlock - 1].Type;
                int index = ReadEntity(view, entityBlock, entityOffset, type, content, _entities, out _);
                if (index >= 0 && type == MapSchema.MloInstanceDef)
                {
                    ReadPlacement(view, entityBlock, entityOffset, index, content);
                }
            }
        }

        if (layout.Field(MapSchema.InstancedData) is { Type: MetaTypes.Struct } instanced
            && view.Layout(instanced.Reference) is { } instancedLayout
            && instanced.Offset + instancedLayout.Size <= record.Length)
        {
            ReadOnlySpan<byte> data = record.Slice(instanced.Offset, instancedLayout.Size);
            if (instancedLayout.Field(MapSchema.PropInstanceList) is { } props)
            {
                ReadPropBatches(view, data, props, content);
            }

            if (instancedLayout.Field(MapSchema.GrassInstanceList) is { } grass)
            {
                ReadGrassBatches(view, data, grass, content);
            }
        }
    }

    /// <summary>Reads one entity record into <paramref name="into"/>; returns its index there, or −1.</summary>
    private int ReadEntity(MetaView view, int block, int offset, uint type, MapResourceContent content, List<WorldEntity> into, out bool isNew)
    {
        isNew = false;
        StructLayout? layout = view.Layout(type);
        EntityFields? fields = layout is null ? null : FieldsOf(layout);
        ReadOnlySpan<byte> data = view.Data(block);
        if (fields is null || offset + layout!.Size > data.Length)
        {
            content.Problem($"An entity record of struct 0x{type:X8} cannot be read.");
            return -1;
        }

        if (ReferenceEquals(into, _entities) && _entityAt.TryGetValue((block, offset), out int known))
        {
            return known;
        }

        WorldEntity entity = fields.Read(data.Slice(offset, layout.Size));
        entity.Kind = type == MapSchema.MloInstanceDef ? EntityKind.InteriorPlacement : EntityKind.Placed;
        if (entity.Kind == EntityKind.InteriorPlacement)
        {
            // Reported stored as it is, unlike other entities (see the rotation stats).
            entity.Rotation = Quaternion.Conjugate(entity.Rotation);
        }
        if (MathF.Abs(entity.Rotation.Length() - 1) > NonUnitTolerance)
        {
            content.NonUnitRotations++;
        }

        if (type == MapSchema.EntityDef)
        {
            _used.Add((block, offset));
        }

        into.Add(entity);
        isNew = true;
        if (ReferenceEquals(into, _entities))
        {
            _entityAt[(block, offset)] = into.Count - 1;
        }

        return into.Count - 1;
    }

    private void ReadPlacement(MetaView view, int block, int offset, int entity, MapResourceContent content)
    {
        StructLayout layout = view.Layout(MapSchema.MloInstanceDef)!;
        ReadOnlySpan<byte> record = view.Data(block).Slice(offset, layout.Size);
        uint[] sets = [];
        if (layout.Field(MapSchema.DefaultEntitySets) is { } field && view.TryArray(record, field, out int setBlock, out int setOffset, out int count) && count > 0)
        {
            ReadOnlySpan<byte> values = view.Data(setBlock);
            if (setOffset + (count * 4) <= values.Length)
            {
                sets = new uint[count];
                for (int i = 0; i < count; i++)
                {
                    sets[i] = BinaryPrimitives.ReadUInt32LittleEndian(values[(setOffset + (i * 4))..]);
                }
            }
            else
            {
                content.Problem("An interior placement's default entity sets run past their block.");
            }
        }

        _placements.Add(new RawPlacement(
            entity,
            U32(record, layout, MapSchema.GroupId),
            U32(record, layout, MapSchema.FloorId),
            U32(record, layout, MapSchema.MloInstFlags),
            (int)U32(record, layout, MapSchema.NumExitPortals),
            sets));
    }

    private void ReadPropBatches(MetaView view, ReadOnlySpan<byte> instanced, MetaFieldLayout list, MapResourceContent content)
    {
        if (!view.TryArray(instanced, list, out int block, out int offset, out int count) || count == 0)
        {
            return;
        }

        StructLayout? layout = view.Layout(MapSchema.PropBatch);
        StructLayout? instanceLayout = view.Layout(MapSchema.PropInstance);
        EntityFields? fields = layout is null ? null : FieldsOf(layout);
        ReadOnlySpan<byte> data = view.Data(block);
        if (layout is null || fields is null || instanceLayout is null || instanceLayout.Size < 0x40 || offset + (count * layout.Size) > data.Length)
        {
            content.Problem("The prop batches cannot be read with this schema.");
            return;
        }

        MetaFieldLayout? instances = layout.Field(MapSchema.InstanceList);
        (int Min, int Max)? box = BoxOffsets(view, layout);
        int tint = instanceLayout.Field(MapSchema.Tint)?.Offset ?? -1;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = data.Slice(offset + (i * layout.Size), layout.Size);
            WorldEntity prefix = fields.Read(record);
            var batch = new PropBatch
            {
                Position = prefix.Position,
                ArchetypeHash = prefix.ArchetypeHash,
                Archetype = -1,
                LodDistance = prefix.LodDistance,
                Flags = prefix.Flags,
                LodLevel = prefix.LodLevel,
                Slot = _entities.Count + i,
                FirstInstance = _instances.Count,
            };
            if (box is { } b)
            {
                batch.Min = ReadVector3(record[b.Min..]);
                batch.Max = ReadVector3(record[b.Max..]);
            }

            if (instances is { } list2 && view.TryArray(record, list2, out int instanceBlock, out int instanceOffset, out int instanceCount) && instanceCount > 0)
            {
                ReadOnlySpan<byte> instanceData = view.Data(instanceBlock);
                int available = instanceData.Length < instanceOffset ? 0 : (instanceData.Length - instanceOffset) / instanceLayout.Size;
                if (available < instanceCount)
                {
                    content.Problem(instanceData.IsEmpty
                        ? $"The instances of a prop batch are in a part that was not found ({instanceCount} instances)."
                        : $"A prop batch's {instanceCount} instances run past their block.");
                    instanceCount = Math.Max(0, available);
                }

                for (int k = 0; k < instanceCount; k++)
                {
                    ReadOnlySpan<byte> r = instanceData.Slice(instanceOffset + (k * instanceLayout.Size), instanceLayout.Size);
                    PropInstance instance = ReadInstance(r, tint, out bool good);
                    if (!good)
                    {
                        content.BadInstanceMatrices++;
                    }

                    if (box is not null && !Inside(instance.Position, batch.Min, batch.Max, 1f))
                    {
                        content.InstancesOutsideBatch++;
                    }

                    _instances.Add(instance);
                }

                batch.InstanceCount = instanceCount;
            }

            _batches.Add(batch);
        }
    }

    private void ReadGrassBatches(MetaView view, ReadOnlySpan<byte> instanced, MetaFieldLayout list, MapResourceContent content)
    {
        if (!view.TryArray(instanced, list, out int block, out int offset, out int count) || count == 0)
        {
            return;
        }

        StructLayout? layout = view.Layout(MapSchema.GrassBatch);
        EntityFields? fields = layout is null ? null : FieldsOf(layout);
        ReadOnlySpan<byte> data = view.Data(block);
        if (layout is null || fields is null || offset + (count * layout.Size) > data.Length)
        {
            content.Problem("The grass batches cannot be read with this schema.");
            return;
        }

        MetaFieldLayout? instances = layout.Field(MapSchema.InstanceList);
        (int Min, int Max)? box = BoxOffsets(view, layout);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = data.Slice(offset + (i * layout.Size), layout.Size);
            WorldEntity prefix = fields.Read(record);
            var batch = new GrassBatch { ArchetypeHash = prefix.ArchetypeHash, LodDistance = prefix.LodDistance };
            if (box is { } b)
            {
                batch.Min = ReadVector3(record[b.Min..]);
                batch.Max = ReadVector3(record[b.Max..]);
            }

            if (instances is { } field && view.TryArray(record, field, out _, out _, out int instanceCount))
            {
                batch.InstanceCount = instanceCount;
                content.GrassInstances += instanceCount;
            }

            _grass.Add(batch);
        }
    }

    private void ReadMapTypes(MetaView view, int block, MapResourceContent content)
    {
        StructLayout? layout = view.Layout(MapSchema.MapTypes);
        ReadOnlySpan<byte> record = view.Data(block);
        if (layout is null || record.Length < layout.Size)
        {
            content.Problem("CMapTypes is not in the schema or its block is short.");
            return;
        }

        if (content.File.Space != MapSpace.World)
        {
            content.File.NameHash = U32(record, layout, MapSchema.Name);
        }

        if (layout.Field(MapSchema.Archetypes) is not { } archetypes
            || !view.TryArray(record, archetypes, out int arrayBlock, out int arrayOffset, out int count) || count == 0)
        {
            return;
        }

        ReadOnlySpan<byte> pointers = view.Data(arrayBlock);
        for (int i = 0; i < count; i++)
        {
            int at = arrayOffset + (i * 8);
            if (at + 8 > pointers.Length)
            {
                content.Problem($"The archetypes array runs past its block after {i} of {count}.");
                break;
            }

            if (!view.TryResolve(BinaryPrimitives.ReadUInt64LittleEndian(pointers[at..]), out int archetypeBlock, out int archetypeOffset))
            {
                content.Problem($"Archetype {i} points nowhere.");
                continue;
            }

            uint type = view.Blocks[archetypeBlock - 1].Type;
            StructLayout? archetypeLayout = view.Layout(type);
            ReadOnlySpan<byte> data = view.Data(archetypeBlock);
            if (archetypeLayout is null || archetypeOffset + archetypeLayout.Size > data.Length)
            {
                content.Problem($"An archetype of struct 0x{type:X8} cannot be read.");
                continue;
            }

            ReadOnlySpan<byte> definition = data.Slice(archetypeOffset, archetypeLayout.Size);
            _archetypes.Add(ReadArchetype(definition, archetypeLayout, type));
            if (type == MapSchema.MloArchetypeDef)
            {
                ReadInterior(view, definition, archetypeLayout, _archetypes.Count - 1, content);
            }
        }
    }

    private static ArchetypeDef ReadArchetype(ReadOnlySpan<byte> record, StructLayout layout, uint type) => new()
    {
        NameHash = U32(record, layout, MapSchema.Name),
        Hash74 = U32(record, layout, MapSchema.ArchetypeHash74),
        PhysicsDictionary = U32(record, layout, MapSchema.PhysicsDictionary),
        ClipDictionary = U32(record, layout, MapSchema.ClipDictionary),
        AssetName = U32(record, layout, MapSchema.AssetName),
        Hash8C = U32(record, layout, MapSchema.ArchetypeHash8C),
        LodDistance = F32(record, layout, MapSchema.LodDist),
        HdTextureDistance = F32(record, layout, MapSchema.HdTextureDist),
        BoundsMin = Vec3(record, layout, MapSchema.BbMin),
        BoundsMax = Vec3(record, layout, MapSchema.BbMax),
        SphereCentre = Vec3(record, layout, MapSchema.BsCentre),
        SphereRadius = F32(record, layout, MapSchema.BsRadius),
        Flags = U32(record, layout, MapSchema.Flags),
        SpecialAttribute = U32(record, layout, MapSchema.SpecialAttribute),
        AssetType = (byte)U32(record, layout, MapSchema.AssetType),
        Kind = type == MapSchema.MloArchetypeDef ? ArchetypeKind.Interior : type == MapSchema.TimeArchetypeDef ? ArchetypeKind.Time : ArchetypeKind.Base,
        MapFile = -1,
        Drawable = -1,
    };

    private void ReadInterior(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, int archetype, MapResourceContent content)
    {
        WorldEntity[] entities = layout.Field(MapSchema.Entities) is { } field ? ReadEntityPointers(view, record, field, content) : [];
        var sets = new List<(uint, WorldEntity[])>();
        if (layout.Field(MapSchema.EntitySets) is { } setField
            && view.TryArray(record, setField, out int setBlock, out int setOffset, out int setCount) && setCount > 0
            && view.Layout(MapSchema.MloEntitySet) is { } setLayout)
        {
            ReadOnlySpan<byte> data = view.Data(setBlock);
            for (int i = 0; i < setCount && setOffset + ((i + 1) * setLayout.Size) <= data.Length; i++)
            {
                ReadOnlySpan<byte> set = data.Slice(setOffset + (i * setLayout.Size), setLayout.Size);
                WorldEntity[] members = setLayout.Field(MapSchema.Entities) is { } members2 ? ReadEntityPointers(view, set, members2, content) : [];
                sets.Add((U32(set, setLayout, MapSchema.Name), members));
            }
        }

        int rooms = layout.Field(MapSchema.Rooms) is { } r && view.TryArray(record, r, out _, out _, out int roomCount) ? roomCount : 0;
        int portals = layout.Field(MapSchema.Portals) is { } p && view.TryArray(record, p, out _, out _, out int portalCount) ? portalCount : 0;
        _interiors.Add(new RawInterior(archetype, entities, [.. sets], rooms, portals));
    }

    private WorldEntity[] ReadEntityPointers(MetaView view, ReadOnlySpan<byte> record, MetaFieldLayout field, MapResourceContent content)
    {
        if (!view.TryArray(record, field, out int block, out int offset, out int count) || count == 0)
        {
            return [];
        }

        var list = new List<WorldEntity>(count);
        ReadOnlySpan<byte> pointers = view.Data(block);
        for (int i = 0; i < count && offset + ((i + 1) * 8) <= pointers.Length; i++)
        {
            if (view.TryResolve(BinaryPrimitives.ReadUInt64LittleEndian(pointers[(offset + (i * 8))..]), out int entityBlock, out int entityOffset))
            {
                ReadEntity(view, entityBlock, entityOffset, view.Blocks[entityBlock - 1].Type, content, list, out _);
            }
        }

        return [.. list];
    }

    private static PropInstance ReadInstance(ReadOnlySpan<byte> r, int tint, out bool good)
    {
        // Three vec4s: in each, x, y and z are where one of the model's axes goes (scaled), and w
        // is one component of the translation. Taking the rows as the turned axes is what makes
        // the instances fill their batch's box (checked on the full install; the transposed
        // reading does not), and it makes +0x30 and +0x38 one over the XY and Z scales.
        var c0 = new Vector3(F(r, 0), F(r, 4), F(r, 8));
        var c1 = new Vector3(F(r, 16), F(r, 20), F(r, 24));
        var c2 = new Vector3(F(r, 32), F(r, 36), F(r, 40));
        float s0 = c0.Length(), s1 = c1.Length(), s2 = c2.Length();
        var instance = new PropInstance
        {
            Position = new Vector3(F(r, 12), F(r, 28), F(r, 44)),
            ScaleX = (Half)s0,
            ScaleY = (Half)s1,
            ScaleZ = (Half)s2,
            Tint = tint >= 0 && tint + 4 <= r.Length ? BinaryPrimitives.ReadUInt32LittleEndian(r[tint..]) : 0,
        };

        good = s0 > 1e-6f && s1 > 1e-6f && s2 > 1e-6f && float.IsFinite(s0 + s1 + s2) && float.IsFinite(instance.Position.X + instance.Position.Y + instance.Position.Z);
        Quaternion rotation = Quaternion.Identity;
        if (good)
        {
            Vector3 x = c0 / s0, y = c1 / s1, z = c2 / s2;

            // System.Numerics transforms row vectors, so its rows are where the axes go, as stored.
            var matrix = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
            good = MathF.Abs(Vector3.Dot(x, y)) < 0.01f && MathF.Abs(Vector3.Dot(x, z)) < 0.01f && MathF.Abs(Vector3.Dot(y, z)) < 0.01f
                && Vector3.Dot(Vector3.Cross(x, y), z) > 0;
            rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
        }

        instance.Qx = (short)MathF.Round(rotation.X * 32767);
        instance.Qy = (short)MathF.Round(rotation.Y * 32767);
        instance.Qz = (short)MathF.Round(rotation.Z * 32767);
        instance.Qw = (short)MathF.Round(rotation.W * 32767);
        return instance;
    }

    internal static (int, int)? BoxOffsets(MetaView view, StructLayout layout)
    {
        if (layout.Field(MapSchema.BatchAabb) is { Type: MetaTypes.Struct } box && view.Layout(box.Reference) is { } boxLayout
            && boxLayout.Field(Min) is { } min && boxLayout.Field(Max) is { } max)
        {
            return (box.Offset + min.Offset, box.Offset + max.Offset);
        }

        return null;
    }

    private static readonly uint Min = Core.Hashing.Joaat.Hash("min"u8);
    private static readonly uint Max = Core.Hashing.Joaat.Hash("max"u8);

    private EntityFields? FieldsOf(StructLayout layout)
    {
        if (!_entityFields.TryGetValue(layout, out EntityFields? fields))
        {
            fields = EntityFields.TryCreate(layout);
            _entityFields[layout] = fields;
        }

        return fields;
    }

    private static bool Inside(Vector3 p, Vector3 min, Vector3 max, float margin) =>
        p.X >= min.X - margin && p.Y >= min.Y - margin && p.Z >= min.Z - margin
        && p.X <= max.X + margin && p.Y <= max.Y + margin && p.Z <= max.Z + margin;

    private static float F(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);

    internal static Vector3 ReadVector3(ReadOnlySpan<byte> data) => new(F(data, 0), F(data, 4), F(data, 8));

    private static uint U32(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 4 <= record.Length ? BinaryPrimitives.ReadUInt32LittleEndian(record[f.Offset..]) : 0;

    private static ulong U64(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 8 <= record.Length ? BinaryPrimitives.ReadUInt64LittleEndian(record[f.Offset..]) : 0;

    private static float F32(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 4 <= record.Length ? F(record, f.Offset) : 0;

    private static Vector3 Vec3(ReadOnlySpan<byte> record, StructLayout layout, uint field) =>
        layout.Field(field) is { } f && f.Offset + 12 <= record.Length ? ReadVector3(record[f.Offset..]) : default;

    /// <summary>Where an entity-like struct (CEntityDef and the structs built on it) keeps each field.</summary>
    private sealed class EntityFields
    {
        private int _position, _rotation, _archetype, _flags, _scaleXY, _scaleZ, _lodDist, _childLodDist;
        private (int Offset, byte Type) _parentIndex, _parentInstance, _numChildren, _lodLevel;

        public static EntityFields? TryCreate(StructLayout layout)
        {
            if (layout.Field(MapSchema.Position) is not { } position || layout.Field(MapSchema.Rotation) is not { } rotation
                || layout.Field(MapSchema.ArchetypeName) is not { } archetype)
            {
                return null;
            }

            return new EntityFields
            {
                _position = position.Offset,
                _rotation = rotation.Offset,
                _archetype = archetype.Offset,
                _flags = Offset(layout, MapSchema.Flags),
                _scaleXY = Offset(layout, MapSchema.ScaleXY),
                _scaleZ = Offset(layout, MapSchema.ScaleZ),
                _lodDist = Offset(layout, MapSchema.LodDist),
                _childLodDist = Offset(layout, MapSchema.ChildLodDist),
                _parentIndex = Integer(layout, MapSchema.ParentIndex),
                _parentInstance = Integer(layout, MapSchema.ParentInstance),
                _numChildren = Integer(layout, MapSchema.NumChildren),
                _lodLevel = Integer(layout, MapSchema.LodLevel),
            };
        }

        public WorldEntity Read(ReadOnlySpan<byte> r)
        {
            var stored = new Quaternion(F(r, _rotation), F(r, _rotation + 4), F(r, _rotation + 8), F(r, _rotation + 12));
            return new WorldEntity
            {
                Position = ReadVector3(r[_position..]),

                // Stored as the inverse of the entity's rotation.
                Rotation = Quaternion.Conjugate(stored),
                ArchetypeHash = BinaryPrimitives.ReadUInt32LittleEndian(r[_archetype..]),
                Flags = _flags < 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(r[_flags..]),
                ScaleXY = _scaleXY < 0 ? 1 : F(r, _scaleXY),
                ScaleZ = _scaleZ < 0 ? 1 : F(r, _scaleZ),
                LodDistance = _lodDist < 0 ? -1 : F(r, _lodDist),
                ChildLodDistance = _childLodDist < 0 ? 0 : F(r, _childLodDist),
                ParentSlot = (short)Math.Clamp(ReadInteger(r, _parentIndex, -1), short.MinValue, short.MaxValue),
                ParentSlotInstance = (short)Math.Clamp(ReadInteger(r, _parentInstance, -1), short.MinValue, short.MaxValue),
                NumChildren = (ushort)Math.Clamp(ReadInteger(r, _numChildren, 0), 0, ushort.MaxValue),
                LodLevel = (LodLevel)Math.Clamp(ReadInteger(r, _lodLevel, 0), 0, 255),
                Archetype = -1,
                MapFile = -1,
                Parent = -1,
                ParentInstance = -1,
                Interior = -1,
            };
        }

        private static int Offset(StructLayout layout, uint name) => layout.Field(name)?.Offset ?? -1;

        private static (int, byte) Integer(StructLayout layout, uint name) =>
            layout.Field(name) is { } field ? (field.Offset, field.Type) : (-1, (byte)0);

        private static long ReadInteger(ReadOnlySpan<byte> r, (int Offset, byte Type) field, long missing) => field.Offset < 0 ? missing : field.Type switch
        {
            MetaTypes.Int8 => (sbyte)r[field.Offset],
            MetaTypes.UInt8 or MetaTypes.Enum8 or MetaTypes.Bool or MetaTypes.Flags8 => r[field.Offset],
            MetaTypes.Int16 => BinaryPrimitives.ReadInt16LittleEndian(r[field.Offset..]),
            MetaTypes.UInt16 or MetaTypes.Enum16 or MetaTypes.Flags16 => BinaryPrimitives.ReadUInt16LittleEndian(r[field.Offset..]),
            MetaTypes.Int32 => BinaryPrimitives.ReadInt32LittleEndian(r[field.Offset..]),
            MetaTypes.UInt32 or MetaTypes.Enum32 or MetaTypes.Flags => BinaryPrimitives.ReadUInt32LittleEndian(r[field.Offset..]),
            _ => missing,
        };
    }
}
