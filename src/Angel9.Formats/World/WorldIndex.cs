using System.Numerics;
using Angel9.Core.Archives;
using Microsoft.Win32.SafeHandles;

namespace Angel9.Formats.World;

/// <summary>An archive the world was read from, with the stamp that says which version.</summary>
public sealed record WorldArchive(string Path, FileStamp Stamp);

/// <summary>An axis-aligned box in world space (metres, Z up).</summary>
public readonly record struct WorldBox(Vector3 Min, Vector3 Max)
{
    /// <summary>A box over an area of the map, at every height.</summary>
    public static WorldBox Area(float x0, float y0, float x1, float y1) =>
        new(new Vector3(MathF.Min(x0, x1), MathF.Min(y0, y1), float.NegativeInfinity), new Vector3(MathF.Max(x0, x1), MathF.Max(y0, y1), float.PositiveInfinity));

    public bool Contains(Vector3 p) => p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X <= Max.X && p.Y <= Max.Y && p.Z <= Max.Z;

    /// <summary>True if a sphere reaches into the box.</summary>
    public bool Touches(Vector3 centre, float radius)
    {
        Vector3 nearest = Vector3.Clamp(centre, Min, Max);
        return Vector3.DistanceSquared(nearest, centre) <= radius * radius;
    }

    public bool Overlaps(Vector3 min, Vector3 max) =>
        min.X <= Max.X && max.X >= Min.X && min.Y <= Max.Y && max.Y >= Min.Y && min.Z <= Max.Z && max.Z >= Min.Z;
}

/// <summary>A measured figure about the world, kept with the index.</summary>
public sealed record WorldStat(string Key, double Value, string Label);

/// <summary>
/// GTA VI's map placements, decoded from the archives' metadata resources and held in arrays:
/// entities (with interior contents placed into the world), prop batches and their instances,
/// grass batches (counted), archetypes, interiors and map files, each archetype tied to the
/// archive entry of its model. Built by <see cref="WorldIndexBuilder"/>, kept by
/// <see cref="WorldCache"/>. Queries are thread-safe.
/// </summary>
public sealed class WorldIndex : IDisposable
{
    private readonly PropInstance[]? _instances;
    private readonly SafeFileHandle? _instanceFile;
    private readonly long _instanceOffset;
    private readonly Dictionary<uint, int> _archetypeByHash;
    private readonly Dictionary<uint, int> _drawableByHash;
    private readonly Dictionary<uint, int> _interiorByHash;
    private readonly Dictionary<uint, string> _nameByHash;
    private readonly int[] _byArchetype;
    private readonly uint[] _byArchetypeKeys;
    private readonly int[] _childStarts;
    private readonly int[] _children;

    internal WorldIndex(WorldData data, PropInstance[]? instances, SafeFileHandle? instanceFile, long instanceOffset)
    {
        Archives = data.Archives;
        MapFiles = data.MapFiles;
        Entities = data.Entities;
        Batches = data.Batches;
        GrassBatches = data.Grass;
        Archetypes = data.Archetypes;
        Interiors = data.Interiors;
        InteriorEntities = data.InteriorEntities;
        InteriorEntitySets = data.InteriorEntitySets;
        InteriorPlacements = data.InteriorPlacements;
        Drawables = data.Drawables;
        Names = data.Names;
        _nameByHash = new Dictionary<uint, string>(data.Names.Length);
        foreach (string name in data.Names)
        {
            _nameByHash.TryAdd(Core.Hashing.Joaat.HashName(name), name);
        }
        Stats = data.Stats;
        InstanceCount = data.InstanceCount;
        EntityGrid = data.EntityGrid;
        BatchGrid = data.BatchGrid;
        _instances = instances;
        _instanceFile = instanceFile;
        _instanceOffset = instanceOffset;

        _archetypeByHash = FirstByHash(data.Archetypes.Length, i => data.Archetypes[i].NameHash);
        _drawableByHash = DrawableCatalogue.Lookup(data.Drawables);
        _interiorByHash = FirstByHash(data.Interiors.Length, i => data.Interiors[i].NameHash);

        // Entities grouped by archetype, for "where is this model used".
        _byArchetype = new int[Entities.Length];
        _byArchetypeKeys = new uint[Entities.Length];
        for (int i = 0; i < Entities.Length; i++)
        {
            _byArchetype[i] = i;
            _byArchetypeKeys[i] = Entities[i].ArchetypeHash;
        }

        Array.Sort(_byArchetypeKeys, _byArchetype);

        // The LOD tree's children, from the parents.
        _childStarts = new int[Entities.Length + 1];
        foreach (ref readonly WorldEntity entity in Entities.AsSpan())
        {
            if (entity.Parent >= 0)
            {
                _childStarts[entity.Parent + 1]++;
            }
        }

        for (int i = 0; i < Entities.Length; i++)
        {
            _childStarts[i + 1] += _childStarts[i];
        }

        _children = new int[_childStarts[^1]];
        int[] next = _childStarts[..^1];
        for (int i = 0; i < Entities.Length; i++)
        {
            if (Entities[i].Parent is int parent and >= 0)
            {
                _children[next[parent]++] = i;
            }
        }
    }

    public IReadOnlyList<WorldArchive> Archives { get; }

    public MapFile[] MapFiles { get; }

    /// <summary>Everything placed in world space: map entities, interior placements and interior contents.</summary>
    public WorldEntity[] Entities { get; }

    public PropBatch[] Batches { get; }

    public GrassBatch[] GrassBatches { get; }

    public ArchetypeDef[] Archetypes { get; }

    public InteriorDef[] Interiors { get; }

    /// <summary>Interiors' entities in each interior's own space, as defined (not placed).</summary>
    public WorldEntity[] InteriorEntities { get; }

    public InteriorEntitySet[] InteriorEntitySets { get; }

    public InteriorPlacement[] InteriorPlacements { get; }

    /// <summary>Every model found in the archives, by name hash.</summary>
    public DrawableRef[] Drawables { get; }

    /// <summary>Model names read from the models themselves (lower case), for showing hashes as names.</summary>
    public string[] Names { get; }

    public IReadOnlyList<WorldStat> Stats { get; }

    /// <summary>Prop instances in all batches.</summary>
    public long InstanceCount { get; }

    /// <summary>True when the instances are in memory rather than read from the cache file when asked for.</summary>
    public bool InstancesLoaded => _instances is not null;

    internal SpatialGrid EntityGrid { get; }

    internal SpatialGrid BatchGrid { get; }

    /// <summary>A figure from <see cref="Stats"/>, or 0.</summary>
    public double Stat(string key) => Stats.FirstOrDefault(s => s.Key == key)?.Value ?? 0;

    /// <summary>Adds to <paramref name="into"/> the entities whose bounding sphere reaches into the box.</summary>
    /// <param name="filter">Keeps only the entities it accepts, if given.</param>
    /// <returns>How many were added.</returns>
    public int QueryEntities(WorldBox box, List<int> into, Func<WorldEntity, bool>? filter = null)
    {
        int before = into.Count;
        var candidates = new List<int>();
        EntityGrid.Candidates(box.Min.X, box.Min.Y, box.Max.X, box.Max.Y, candidates);
        foreach (int i in candidates)
        {
            ref readonly WorldEntity entity = ref Entities[i];
            if (box.Touches(entity.Position, entity.Radius) && (filter is null || filter(entity)))
            {
                into.Add(i);
            }
        }

        return into.Count - before;
    }

    /// <summary>Adds to <paramref name="into"/> the prop batches whose box overlaps this one.</summary>
    public int QueryBatches(WorldBox box, List<int> into)
    {
        int before = into.Count;
        var candidates = new List<int>();
        BatchGrid.Candidates(box.Min.X, box.Min.Y, box.Max.X, box.Max.Y, candidates);
        foreach (int i in candidates)
        {
            if (box.Overlaps(Batches[i].Min, Batches[i].Max))
            {
                into.Add(i);
            }
        }

        return into.Count - before;
    }

    /// <summary>The archetype defined under this name hash (the first, if several are), or −1.</summary>
    public int FindArchetype(uint nameHash) => _archetypeByHash.TryGetValue(nameHash, out int index) ? index : -1;

    /// <summary>The interior defined under this name hash, or −1.</summary>
    public int FindInterior(uint nameHash) => _interiorByHash.TryGetValue(nameHash, out int index) ? index : -1;

    /// <summary>The model found for a name hash, if any.</summary>
    public DrawableRef? FindDrawable(uint nameHash) => _drawableByHash.TryGetValue(nameHash, out int index) ? Drawables[index] : null;

    /// <summary>A model name for a hash, if one was read from the models; null otherwise.</summary>
    public string? NameOf(uint hash) => _nameByHash.GetValueOrDefault(hash);

    /// <summary>The model to draw for an entity: its archetype's, or one found by its archetype hash.</summary>
    public DrawableRef? DrawableOf(int entity)
    {
        ref readonly WorldEntity e = ref Entities[entity];
        if (e.Archetype >= 0 && Archetypes[e.Archetype].Drawable is int drawable and >= 0)
        {
            return Drawables[drawable];
        }

        return FindDrawable(e.ArchetypeHash);
    }

    /// <summary>The entities placing a model, by its name hash.</summary>
    public ReadOnlySpan<int> EntitiesOfArchetype(uint nameHash)
    {
        int start = LowerBound(_byArchetypeKeys, nameHash);
        int end = start;
        while (end < _byArchetypeKeys.Length && _byArchetypeKeys[end] == nameHash)
        {
            end++;
        }

        return _byArchetype.AsSpan(start, end - start);
    }

    /// <summary>The entities whose LOD parent is this one.</summary>
    public ReadOnlySpan<int> Children(int entity) => _children.AsSpan(_childStarts[entity], _childStarts[entity + 1] - _childStarts[entity]);

    /// <summary>The distance an entity is drawn to: its own, or its archetype's when it says −1.</summary>
    public float LodDistance(int entity)
    {
        ref readonly WorldEntity e = ref Entities[entity];
        return e.LodDistance >= 0 || e.Archetype < 0 ? e.LodDistance : Archetypes[e.Archetype].LodDistance;
    }

    /// <summary>A batch's instances, from memory or from the cache file.</summary>
    /// <exception cref="IOException">The cache file cannot be read.</exception>
    public PropInstance[] ReadInstances(int batch)
    {
        ref readonly PropBatch b = ref Batches[batch];
        var result = new PropInstance[b.InstanceCount];
        ReadInstances(b.FirstInstance, result);
        return result;
    }

    /// <summary>Copies instances from <paramref name="first"/> on into <paramref name="destination"/>.</summary>
    /// <exception cref="IOException">The cache file cannot be read.</exception>
    public void ReadInstances(long first, Span<PropInstance> destination)
    {
        if (first < 0 || first + destination.Length > InstanceCount)
        {
            throw new ArgumentOutOfRangeException(nameof(first));
        }

        if (_instances is not null)
        {
            _instances.AsSpan((int)first, destination.Length).CopyTo(destination);
            return;
        }

        if (_instanceFile is null)
        {
            throw new IOException("The instances are neither in memory nor in a cache file.");
        }

        Span<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(destination);
        long offset = _instanceOffset + (first * System.Runtime.CompilerServices.Unsafe.SizeOf<PropInstance>());
        int done = 0;
        while (done < bytes.Length)
        {
            int read = RandomAccess.Read(_instanceFile, bytes[done..], offset + done);
            if (read <= 0)
            {
                throw new IOException("The world cache file ends before its instances do.");
            }

            done += read;
        }
    }

    public void Dispose() => _instanceFile?.Dispose();

    private static Dictionary<uint, int> FirstByHash(int count, Func<int, uint> hash)
    {
        var lookup = new Dictionary<uint, int>(count);
        for (int i = 0; i < count; i++)
        {
            lookup.TryAdd(hash(i), i);
        }

        return lookup;
    }

    private static int LowerBound(uint[] keys, uint key)
    {
        int low = 0, high = keys.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (keys[middle] < key)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}

/// <summary>Everything an index holds except the prop instances, as built or loaded.</summary>
internal sealed class WorldData
{
    public IReadOnlyList<WorldArchive> Archives = [];
    public MapFile[] MapFiles = [];
    public WorldEntity[] Entities = [];
    public PropBatch[] Batches = [];
    public GrassBatch[] Grass = [];
    public ArchetypeDef[] Archetypes = [];
    public InteriorDef[] Interiors = [];
    public WorldEntity[] InteriorEntities = [];
    public InteriorEntitySet[] InteriorEntitySets = [];
    public InteriorPlacement[] InteriorPlacements = [];
    public DrawableRef[] Drawables = [];
    public string[] Names = [];
    public IReadOnlyList<WorldStat> Stats = [];
    public long InstanceCount;
    public SpatialGrid EntityGrid = SpatialGrid.Build([], []);
    public SpatialGrid BatchGrid = SpatialGrid.Build([], []);

    public static SpatialGrid GridOfEntities(WorldEntity[] entities)
    {
        var centres = new Vector2[entities.Length];
        float[] radii = new float[entities.Length];
        for (int i = 0; i < entities.Length; i++)
        {
            centres[i] = new Vector2(entities[i].Position.X, entities[i].Position.Y);
            radii[i] = entities[i].Radius;
        }

        return SpatialGrid.Build(centres, radii);
    }

    public static SpatialGrid GridOfBatches(PropBatch[] batches)
    {
        var centres = new Vector2[batches.Length];
        float[] radii = new float[batches.Length];
        for (int i = 0; i < batches.Length; i++)
        {
            Vector3 min = batches[i].Min, max = batches[i].Max;
            centres[i] = new Vector2((min.X + max.X) / 2, (min.Y + max.Y) / 2);
            radii[i] = new Vector2(max.X - min.X, max.Y - min.Y).Length() / 2;
        }

        return SpatialGrid.Build(centres, radii);
    }
}
