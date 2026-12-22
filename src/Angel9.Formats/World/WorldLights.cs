using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Formats.World;

/// <summary>What shape a light has (the light's <c>lightType</c>).</summary>
public enum MapLightType : byte
{
    Point = 1,
    Spot = 2,
    Capsule = 4,
}

/// <summary>
/// A light the map data hangs on a model or an entity (<c>CLightAttrDef</c> in a
/// <c>CExtensionDefLightEffect</c>), in its owner's space: metres, Z up. 52 bytes.
/// </summary>
/// <param name="Color">0xRRGGBB.</param>
/// <param name="Falloff">How far it reaches, in metres.</param>
/// <param name="ConeOuter">A spot's outer cone angle in degrees.</param>
/// <param name="Hours">Bit h set: on at hour h. All 24 set: always on.</param>
/// <param name="Bone">
/// The bone it hangs on (joaat of its lower-case name) while it is still relative to that bone;
/// 0 once placed in its model's space (the index does that with the model's skeleton).
/// </param>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct MapLight(Vector3 Position, Vector3 Direction, uint Color, float Intensity, float Falloff, float ConeOuter, uint Hours, MapLightType Type, byte Flashiness, ushort Reserved = 0, uint Bone = 0)
{
    public const int Size = 52;

    /// <summary>Every hour of the day.</summary>
    public const uint AllHours = 0xFFFFFF;

    /// <summary>On at <paramref name="hour"/> (0 to 23).</summary>
    public bool IsOnAt(int hour) => (Hours & (1u << Math.Clamp(hour, 0, 23))) != 0;
}

/// <summary>
/// A far light a map file places in world space (<c>DistantLODLightsSOA</c>): the glow of a lamp
/// whose model is not drawn at that distance. 24 bytes.
/// </summary>
/// <param name="Color">0xRRGGBB.</param>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct DistantLight(Vector3 Position, uint Color, float Intensity, MapLightType Type, byte Category, ushort Reserved = 0)
{
    public const int Size = 24;
}

/// <summary>
/// The world's lights: those hung on archetypes (placed wherever the model is), those hung on
/// single map entities, and the far lights map files carry for distance. Read from the map
/// resources that hold any (about one in twelve) and cached beside the world. Structs and fields
/// are found by the joaat of the GTA V names in each resource's schema (checked on the full
/// install, see docs/format-notes.md).
/// </summary>
public sealed class WorldLights
{
    private const string Extension = ".e9lights";
    private const int FormatVersion = 3;
    private static ReadOnlySpan<byte> Magic => "E9LT"u8;

    private readonly Dictionary<uint, (int First, int Count)> _byArchetype;
    private readonly Dictionary<int, (int First, int Count)> _byEntity;

    public WorldLights(MapLight[] lights, Dictionary<uint, (int First, int Count)> byArchetype, Dictionary<int, (int First, int Count)> byEntity, DistantLight[] distant)
    {
        Lights = lights;
        _byArchetype = byArchetype;
        _byEntity = byEntity;
        Distant = distant;
    }

    public static WorldLights Empty { get; } = new([], [], [], []);

    /// <summary>Every light hung on an archetype or an entity, in its owner's space.</summary>
    public MapLight[] Lights { get; }

    /// <summary>The far lights, in world space.</summary>
    public DistantLight[] Distant { get; }

    /// <summary>Archetypes with lights.</summary>
    public int ArchetypeCount => _byArchetype.Count;

    /// <summary>Entities with lights of their own.</summary>
    public int EntityCount => _byEntity.Count;

    /// <summary>The lights a model carries wherever it is placed (by archetype name hash).</summary>
    public ReadOnlySpan<MapLight> OfArchetype(uint archetypeHash) =>
        _byArchetype.TryGetValue(archetypeHash, out (int First, int Count) range) ? Lights.AsSpan(range.First, range.Count) : [];

    /// <summary>The lights one entity (an index into <see cref="WorldIndex.Entities"/>) carries itself.</summary>
    public ReadOnlySpan<MapLight> OfEntity(int entity) =>
        _byEntity.TryGetValue(entity, out (int First, int Count) range) ? Lights.AsSpan(range.First, range.Count) : [];

    /// <summary>The cache file for the world built from <paramref name="world"/>'s archives.</summary>
    public static string CacheFile(WorldCache cache, WorldIndex world) =>
        Path.ChangeExtension(cache.FileFor([.. world.Archives.Select(a => a.Path)]), Extension);

    /// <summary>The world's lights from the cache, or read and then cached.</summary>
    public static WorldLights LoadOrBuild(WorldIndex world, WorldCache? cache, ScanCache? scanCache, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        string? file = cache is null ? null : CacheFile(cache, world);
        if (file is not null && TryLoad(file, world) is { } cached)
        {
            return cached;
        }

        WorldLights lights = Build(world, scanCache, progress, cancellationToken);
        if (file is not null)
        {
            try
            {
                Save(lights, file, world);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Read again next time.
            }
        }

        return lights;
    }

    /// <summary>
    /// Reads the lights of every map resource the world was built from. Only resources whose
    /// block table lists a light extension or far lights are read in full.
    /// </summary>
    public static WorldLights Build(WorldIndex world, ScanCache? scanCache, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        MapFile[] files = world.MapFiles;
        var byArchive = files.Select((f, i) => (File: f, Index: i)).GroupBy(f => f.File.Archive).ToArray();
        var archetypeLights = new ConcurrentDictionary<uint, MapLight[]>();
        var entityLights = new ConcurrentDictionary<int, MapLight[]>();
        var distant = new ConcurrentBag<(int File, DistantLight[] Lights)>();
        int done = 0;
        foreach (var group in byArchive)
        {
            if ((uint)group.Key >= (uint)world.Archives.Count)
            {
                continue;
            }

            using var source = new FileByteSource(world.Archives[group.Key].Path);
            ArchiveIndex index = ArchiveIndexer.Load(source, scanCache, namer: new ContentNamer()).Index;
            long[] offsets = [.. index.Entries.Select(e => e.Offset)];
            var items = group.ToArray();
            Parallel.ForEach(
                Partitioner.Create(0, items.Length, 256),
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) },
                () => (Reader: new ResourceReader(source), View: new MetaView(), Types: new List<uint>(), Lights: new List<MapLight>()),
                (range, _, local) =>
                {
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        (MapFile file, int fileIndex) = items[i];
                        int at = Array.BinarySearch(offsets, file.EntryOffset);
                        if (at < 0)
                        {
                            continue;
                        }

                        try
                        {
                            ReadResource(world, file, fileIndex, index, index.Entries[at], local.Reader, local.View, local.Types, local.Lights, archetypeLights, entityLights, distant, cancellationToken);
                        }
                        catch (InvalidDataException)
                        {
                            // One unreadable resource costs only its own lights.
                        }
                    }

                    int now = Interlocked.Add(ref done, range.Item2 - range.Item1);
                    progress?.Report((double)now / Math.Max(1, files.Length));
                    return local;
                },
                _ => { });
        }

        ResolveBones(world, scanCache, archetypeLights, entityLights, cancellationToken);

        // Laid out in a stable order, whichever thread read what.
        var lights = new List<MapLight>();
        var byArchetype = new Dictionary<uint, (int, int)>();
        foreach ((uint hash, MapLight[] set) in archetypeLights.OrderBy(a => a.Key))
        {
            byArchetype[hash] = (lights.Count, set.Length);
            lights.AddRange(set);
        }

        var byEntity = new Dictionary<int, (int, int)>();
        foreach ((int entity, MapLight[] set) in entityLights.OrderBy(e => e.Key))
        {
            byEntity[entity] = (lights.Count, set.Length);
            lights.AddRange(set);
        }

        DistantLight[] far = [.. distant.OrderBy(d => d.File).SelectMany(d => d.Lights)];
        return new WorldLights([.. lights], byArchetype, byEntity, far);
    }

    /// <summary>
    /// Lights hung on a bone (a street lamp's head) are stored relative to it: they are moved into
    /// their model's space by the bone's rest pose, read from the model's skeleton. Those whose
    /// model, skeleton or bone is not found keep their bone and are left out when placed.
    /// </summary>
    private static void ResolveBones(WorldIndex world, ScanCache? scanCache, ConcurrentDictionary<uint, MapLight[]> archetypeLights, ConcurrentDictionary<int, MapLight[]> entityLights, CancellationToken cancellationToken)
    {
        var wanted = new HashSet<uint>(archetypeLights.Where(a => a.Value.Any(l => l.Bone != 0)).Select(a => a.Key));
        foreach ((int entity, MapLight[] set) in entityLights)
        {
            if (set.Any(l => l.Bone != 0))
            {
                wanted.Add(world.Entities[entity].ArchetypeHash);
            }
        }

        var poses = new ConcurrentDictionary<uint, Dictionary<uint, Matrix4x4>>();
        foreach (var group in wanted.Select(h => (Hash: h, Drawable: world.FindDrawable(h))).Where(d => d.Drawable is not null).GroupBy(d => d.Drawable!.Value.Archive))
        {
            if ((uint)group.Key >= (uint)world.Archives.Count)
            {
                continue;
            }

            using var source = new FileByteSource(world.Archives[group.Key].Path);
            ArchiveIndex index = ArchiveIndexer.Load(source, scanCache, namer: new ContentNamer()).Index;
            long[] offsets = [.. index.Entries.Select(e => e.Offset)];
            Parallel.ForEach(group, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) }, item =>
            {
                DrawableRef drawable = item.Drawable!.Value;
                int at = Array.BinarySearch(offsets, drawable.EntryOffset);
                if (at < 0)
                {
                    return;
                }

                try
                {
                    ModelResource? model = ModelResource.TryRead(ResourceAssembler.Assemble(source, index, index.Entries[at], cancellationToken));
                    DrawableInfo? info = model is null ? null : drawable.DictionaryIndex == DrawableRef.NotInDictionary ? model.Drawables.FirstOrDefault() : model.Drawables.FirstOrDefault(d => d.Index == drawable.DictionaryIndex);
                    if (info is null || model!.SkeletonOf(info) is not { } skeleton)
                    {
                        return;
                    }

                    Matrix4x4[] global = skeleton.GlobalTransforms(skeleton.RestPose());
                    var byTag = new Dictionary<uint, Matrix4x4>();
                    foreach (SkeletonBone bone in skeleton.Bones)
                    {
                        byTag.TryAdd(bone.Hash, global[bone.Index]);
                    }

                    poses[item.Hash] = byTag;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    // That model's bone lights stay unplaced.
                }
            });
        }

        MapLight[] Resolve(uint hash, MapLight[] set) => poses.TryGetValue(hash, out Dictionary<uint, Matrix4x4>? byTag)
            ? [.. set.Select(l => l.Bone != 0 && byTag.TryGetValue(l.Bone, out Matrix4x4 m)
                ? l with { Position = Vector3.Transform(l.Position, m), Direction = Vector3.TransformNormal(l.Direction, m), Bone = 0 }
                : l)]
            : set;

        foreach (uint hash in archetypeLights.Keys.ToArray())
        {
            archetypeLights[hash] = Resolve(hash, archetypeLights[hash]);
        }

        foreach (int entity in entityLights.Keys.ToArray())
        {
            entityLights[entity] = Resolve(world.Entities[entity].ArchetypeHash, entityLights[entity]);
        }
    }

    private static void ReadResource(
        WorldIndex world,
        MapFile file,
        int fileIndex,
        ArchiveIndex index,
        ArchiveEntry entry,
        ResourceReader reader,
        MetaView view,
        List<uint> types,
        List<MapLight> scratch,
        ConcurrentDictionary<uint, MapLight[]> archetypeLights,
        ConcurrentDictionary<int, MapLight[]> entityLights,
        ConcurrentBag<(int, DistantLight[])> distant,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> head = reader.ReadFirstBlock(entry);
        bool known = MetaView.TryReadBlockTypes(head, types);
        if (known && !types.Contains(LightSchema.LightEffect) && !types.Contains(LightSchema.Vector3Struct))
        {
            return;
        }

        (ResourceData data, _) = MetaResource.Assemble(reader, index, entry, includeGraphics: false, cancellationToken);
        if (!view.Open(data))
        {
            return;
        }

        // Archetypes' lights, wherever the model is placed (the first definition of a name wins).
        if (Find(view, LightSchema.MapTypes) is { } typesBlock && view.Layout(LightSchema.MapTypes) is { } typesLayout
            && typesLayout.Field(LightSchema.Archetypes) is { } archetypes)
        {
            ReadOnlySpan<byte> record = view.Data(typesBlock)[..typesLayout.Size];
            foreach ((int block, int offset, uint type) in Pointers(view, record, archetypes))
            {
                if (view.Layout(type) is not { } layout || offset + layout.Size > view.Data(block).Length)
                {
                    continue;
                }

                ReadOnlySpan<byte> definition = view.Data(block).Slice(offset, layout.Size);
                scratch.Clear();
                ReadExtensions(view, definition, layout, scratch);
                if (scratch.Count > 0 && layout.Field(LightSchema.Name) is { } name)
                {
                    archetypeLights.TryAdd(BinaryPrimitives.ReadUInt32LittleEndian(definition[name.Offset..]), [.. scratch]);
                }
            }
        }

        if (Find(view, LightSchema.MapData) is not { } mapBlock || view.Layout(LightSchema.MapData) is not { } mapLayout || file.Space != MapSpace.World)
        {
            return;
        }

        ReadOnlySpan<byte> map = view.Data(mapBlock)[..mapLayout.Size];

        // Entities' own lights: the entities array in the order the world numbered them.
        if (mapLayout.Field(LightSchema.Entities) is { } entities)
        {
            var seen = new Dictionary<(int, int), int>();
            foreach ((int block, int offset, uint type) in Pointers(view, map, entities))
            {
                if (!seen.TryAdd((block, offset), seen.Count))
                {
                    continue;
                }

                int entity = file.FirstEntity + seen[(block, offset)];
                if (view.Layout(type) is not { } layout || offset + layout.Size > view.Data(block).Length || seen.Count > file.EntityCount)
                {
                    continue;
                }

                scratch.Clear();
                ReadExtensions(view, view.Data(block).Slice(offset, layout.Size), layout, scratch);
                if (scratch.Count > 0 && (uint)entity < (uint)world.Entities.Length)
                {
                    entityLights.TryAdd(entity, [.. scratch]);
                }
            }
        }

        if (mapLayout.Field(LightSchema.DistantLights) is { Type: MetaTypes.Struct } soa && view.Layout(soa.Reference) is { } soaLayout
            && soa.Offset + soaLayout.Size <= map.Length)
        {
            DistantLight[] far = ReadDistant(view, map.Slice(soa.Offset, soaLayout.Size), soaLayout);
            if (far.Length > 0)
            {
                distant.Add((fileIndex, far));
            }
        }
    }

    /// <summary>Reads every light of the light extensions in a record's <c>extensions</c> array.</summary>
    internal static void ReadExtensions(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, List<MapLight> into)
    {
        if (layout.Field(LightSchema.Extensions) is not { } extensions)
        {
            return;
        }

        foreach ((int block, int offset, uint type) in Pointers(view, record, extensions))
        {
            if (type != LightSchema.LightEffect || view.Layout(type) is not { } effectLayout || offset + effectLayout.Size > view.Data(block).Length)
            {
                continue;
            }

            ReadOnlySpan<byte> effect = view.Data(block).Slice(offset, effectLayout.Size);
            Vector3 origin = effectLayout.Field(LightSchema.OffsetPosition) is { } at && at.Offset + 12 <= effect.Length
                ? new Vector3(F(effect, at.Offset), F(effect, at.Offset + 4), F(effect, at.Offset + 8))
                : Vector3.Zero;
            foreach (MetaFieldLayout field in effectLayout.Fields)
            {
                // Both arrays of lights the extension has (instances and one unnamed).
                if (field.Type is not (MetaTypes.Array or MetaTypes.ArrayCountFirst) || effectLayout.ElementOf(field) is not { Type: MetaTypes.Struct } element
                    || element.Reference != LightSchema.LightAttr || view.Layout(LightSchema.LightAttr) is not { } lightLayout
                    || !view.TryArray(effect, field, out int lightBlock, out int lightOffset, out int count))
                {
                    continue;
                }

                LightFields fields = LightFields.Of(lightLayout);
                ReadOnlySpan<byte> data = view.Data(lightBlock);
                for (int i = 0; i < count && lightOffset + ((i + 1) * lightLayout.Size) <= data.Length; i++)
                {
                    MapLight light = fields.Read(data.Slice(lightOffset + (i * lightLayout.Size), lightLayout.Size));
                    into.Add(light with { Position = origin + light.Position });
                }
            }
        }
    }

    private static DistantLight[] ReadDistant(MetaView view, ReadOnlySpan<byte> soa, StructLayout layout)
    {
        if (layout.Field(LightSchema.Position) is not { } positions || !view.TryArray(soa, positions, out int positionBlock, out int positionOffset, out int count) || count == 0
            || layout.ElementOf(positions) is not { Type: MetaTypes.Struct } element || view.Layout(element.Reference) is not { Size: >= 12 } vector)
        {
            return [];
        }

        ReadOnlySpan<byte> positionData = view.Data(positionBlock);
        uint[]? colours = U32s(view, soa, layout, LightSchema.DistantColor, count);
        float[]? intensities = F32s(view, soa, layout, LightSchema.Intensity, count);
        byte[]? kinds = U8s(view, soa, layout, LightSchema.LightType, count);
        byte category = layout.Field(LightSchema.Category) is { } c && c.Offset < soa.Length ? soa[c.Offset] : (byte)0;
        var lights = new List<DistantLight>(count);
        for (int i = 0; i < count; i++)
        {
            int at = positionOffset + (i * vector.Size);
            if (at + 12 > positionData.Length)
            {
                break;
            }

            var position = new Vector3(F(positionData, at), F(positionData, at + 4), F(positionData, at + 8));
            lights.Add(new DistantLight(position, (colours?[i] ?? 0xFFFFFF) & 0xFFFFFF, intensities?[i] ?? 1, (MapLightType)(kinds?[i] ?? 1), category));
        }

        return [.. lights];
    }

    private static uint[]? U32s(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, uint name, int count)
    {
        if (layout.Field(name) is not { } field || !view.TryArray(record, field, out int block, out int offset, out int n) || n < count)
        {
            return null;
        }

        ReadOnlySpan<byte> data = view.Data(block);
        return offset + (count * 4) > data.Length ? null : MemoryMarshal.Cast<byte, uint>(data.Slice(offset, count * 4)).ToArray();
    }

    private static float[]? F32s(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, uint name, int count)
    {
        uint[]? raw = U32s(view, record, layout, name, count);
        return raw is null ? null : [.. raw.Select(BitConverter.UInt32BitsToSingle)];
    }

    private static byte[]? U8s(MetaView view, ReadOnlySpan<byte> record, StructLayout layout, uint name, int count)
    {
        if (layout.Field(name) is not { } field || !view.TryArray(record, field, out int block, out int offset, out int n) || n < count)
        {
            return null;
        }

        ReadOnlySpan<byte> data = view.Data(block);
        return offset + count > data.Length ? null : data.Slice(offset, count).ToArray();
    }

    /// <summary>The records an array of pointers leads to: block, offset, and the struct its block holds.</summary>
    private static List<(int Block, int Offset, uint Type)> Pointers(MetaView view, ReadOnlySpan<byte> record, MetaFieldLayout field)
    {
        var found = new List<(int, int, uint)>();
        if (!view.TryArray(record, field, out int block, out int offset, out int count) || count == 0)
        {
            return found;
        }

        ReadOnlySpan<byte> pointers = view.Data(block);
        for (int i = 0; i < count && offset + ((i + 1) * 8) <= pointers.Length; i++)
        {
            if (view.TryResolve(BinaryPrimitives.ReadUInt64LittleEndian(pointers[(offset + (i * 8))..]), out int target, out int at))
            {
                found.Add((target, at, view.Blocks[target - 1].Type));
            }
        }

        return found;
    }

    private static int? Find(MetaView view, uint type)
    {
        for (int i = 0; i < view.Blocks.Count; i++)
        {
            if (view.Blocks[i].Type == type && view.Blocks[i].Size > 0)
            {
                return i + 1;
            }
        }

        return null;
    }

    private static float F(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);

    // ---- Cache ----

    private static WorldLights? TryLoad(string file, WorldIndex world)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            using FileStream stream = File.OpenRead(file);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion || reader.ReadInt32() != world.Archives.Count)
            {
                return null;
            }

            foreach (WorldArchive archive in world.Archives)
            {
                if (reader.ReadInt64() != archive.Stamp.Length || reader.ReadInt64() != archive.Stamp.LastWriteTimeUtc.Ticks)
                {
                    return null;
                }
            }

            MapLight[] lights = ReadArray<MapLight>(reader);
            var byArchetype = new Dictionary<uint, (int, int)>();
            for (int n = reader.ReadInt32(); n > 0; n--)
            {
                byArchetype[reader.ReadUInt32()] = (reader.ReadInt32(), reader.ReadInt32());
            }

            var byEntity = new Dictionary<int, (int, int)>();
            for (int n = reader.ReadInt32(); n > 0; n--)
            {
                byEntity[reader.ReadInt32()] = (reader.ReadInt32(), reader.ReadInt32());
            }

            DistantLight[] distant = ReadArray<DistantLight>(reader);
            return new WorldLights(lights, byArchetype, byEntity, distant);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException)
        {
            return null;
        }
    }

    private static void Save(WorldLights lights, string file, WorldIndex world)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + ".tmp";
        using (FileStream stream = File.Create(temporary))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(world.Archives.Count);
            foreach (WorldArchive archive in world.Archives)
            {
                writer.Write(archive.Stamp.Length);
                writer.Write(archive.Stamp.LastWriteTimeUtc.Ticks);
            }

            WriteArray(writer, lights.Lights);
            writer.Write(lights._byArchetype.Count);
            foreach ((uint hash, (int first, int count)) in lights._byArchetype)
            {
                writer.Write(hash);
                writer.Write(first);
                writer.Write(count);
            }

            writer.Write(lights._byEntity.Count);
            foreach ((int entity, (int first, int count)) in lights._byEntity)
            {
                writer.Write(entity);
                writer.Write(first);
                writer.Write(count);
            }

            WriteArray(writer, lights.Distant);
        }

        File.Move(temporary, file, overwrite: true);
    }

    private static T[] ReadArray<T>(BinaryReader reader)
        where T : unmanaged
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > 64_000_000)
        {
            throw new InvalidDataException("The light cache is damaged.");
        }

        var items = new T[count];
        Span<byte> bytes = MemoryMarshal.AsBytes(items.AsSpan());
        if (reader.Read(bytes) != bytes.Length)
        {
            throw new EndOfStreamException();
        }

        return items;
    }

    private static void WriteArray<T>(BinaryWriter writer, T[] items)
        where T : unmanaged
    {
        writer.Write(items.Length);
        writer.Write(MemoryMarshal.AsBytes(items.AsSpan()));
    }

    /// <summary>Where <c>CLightAttrDef</c> keeps what Angel9 reads, from the resource's schema.</summary>
    private sealed record LightFields(int Position, int Direction, int Color, int Intensity, int Falloff, int ConeOuter, int Hours, int Type, int Flashiness, int Bone)
    {
        private static readonly ConcurrentDictionary<StructLayout, LightFields> Known = new();

        public static LightFields Of(StructLayout layout) => Known.GetOrAdd(layout, l => new LightFields(
            Offset(l, LightSchema.Posn),
            Offset(l, LightSchema.Direction),
            Offset(l, LightSchema.Colour),
            Offset(l, LightSchema.Intensity),
            Offset(l, LightSchema.Falloff),
            Offset(l, LightSchema.ConeOuterAngle),
            Offset(l, LightSchema.TimeFlags),
            Offset(l, LightSchema.LightType),
            Offset(l, LightSchema.Flashiness),
            Offset(l, LightSchema.BoneTag)));

        public MapLight Read(ReadOnlySpan<byte> r) => new(
            Vector(r, Position),
            Vector(r, Direction),
            Color < 0 ? 0xFFFFFF : (uint)((r[Color] << 16) | (r[Color + 1] << 8) | r[Color + 2]),
            Float(r, Intensity, 1),
            Float(r, Falloff, 5),
            Float(r, ConeOuter, 90),
            Hours < 0 ? MapLight.AllHours : BinaryPrimitives.ReadUInt32LittleEndian(r[Hours..]) & MapLight.AllHours,
            Type < 0 ? MapLightType.Point : (MapLightType)r[Type],
            Flashiness < 0 ? (byte)0 : r[Flashiness],
            Bone: Bone < 0 ? 0u : BinaryPrimitives.ReadUInt32LittleEndian(r[Bone..]));

        private static int Offset(StructLayout layout, uint name) => layout.Field(name)?.Offset ?? -1;

        private static Vector3 Vector(ReadOnlySpan<byte> r, int at) => at < 0 ? Vector3.Zero : new(F(r, at), F(r, at + 4), F(r, at + 8));

        private static float Float(ReadOnlySpan<byte> r, int at, float missing) => at < 0 ? missing : F(r, at);
    }
}

/// <summary>Struct and field names of lights in map resources: the joaat of the GTA V names.</summary>
internal static class LightSchema
{
    public static readonly uint MapData = H("CMapData");
    public static readonly uint MapTypes = H("CMapTypes");
    public static readonly uint LightEffect = H("CExtensionDefLightEffect");
    public static readonly uint LightAttr = H("CLightAttrDef");
    public static readonly uint Archetypes = H("archetypes");
    public static readonly uint Entities = H("entities");
    public static readonly uint Extensions = H("extensions");
    public static readonly uint Name = H("name");
    public static readonly uint Posn = H("posn");
    public static readonly uint OffsetPosition = H("offsetPosition");
    public static readonly uint Direction = H("direction");
    public static readonly uint Colour = H("colour");
    public static readonly uint Intensity = H("intensity");
    public static readonly uint Falloff = H("falloff");
    public static readonly uint ConeOuterAngle = H("coneOuterAngle");
    public static readonly uint TimeFlags = H("timeFlags");
    public static readonly uint LightType = H("lightType");
    public static readonly uint Flashiness = H("flashiness");

    /// <summary>The bone a light hangs on (unnamed): the joaat of the bone's lower-case name, as the skeleton keeps it.</summary>
    public const uint BoneTag = 0xCA4BA271;
    public static readonly uint DistantLights = H("DistantLODLightsSOA");
    public static readonly uint Position = H("position");
    public static readonly uint Category = H("category");

    /// <summary>The far lights' colour array (unnamed; GTA V called it RGBI).</summary>
    public const uint DistantColor = 0x94720DEC;

    /// <summary>The 12-byte vector struct far lights' positions use (unnamed).</summary>
    public const uint Vector3Struct = 0xE2CBCFD4;

    private static uint H(string name) => Joaat.Hash(Encoding.UTF8.GetBytes(name));
}
