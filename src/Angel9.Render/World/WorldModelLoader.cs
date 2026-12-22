using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;
using Angel9.Formats.World;
using Angel9.Render.Scene;

namespace Angel9.Render.World;

/// <summary>An archive's bytes and its entry list, as the world's models are read from them.</summary>
public sealed class OpenWorldArchive(IByteSource source, ArchiveIndex index)
{
    private long[]? _offsets;

    public IByteSource Source { get; } = source;

    public ArchiveIndex Index { get; } = index;

    /// <summary>The entry at an offset, or null.</summary>
    public ArchiveEntry? EntryAt(long offset)
    {
        long[] offsets = _offsets ??= [.. Index.Entries.Select(e => e.Offset)];
        int at = Array.BinarySearch(offsets, offset);
        return at >= 0 ? Index.Entries[at] : null;
    }
}

/// <summary>Opens the archives a world was built from, by their index in <see cref="WorldIndex.Archives"/>.</summary>
public interface IWorldArchiveSource
{
    /// <summary>The archive, or null if it cannot be opened. Called from loader threads.</summary>
    OpenWorldArchive? Open(int archive);
}

/// <summary>
/// Opens each archive once, on first use, with its index from the scan cache (scanning it if
/// the cache has none). Thread-safe.
/// </summary>
public sealed class FileWorldArchives(WorldIndex world, ScanCache? scanCache) : IWorldArchiveSource, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, OpenWorldArchive?> _open = [];
    private readonly List<FileByteSource> _files = [];

    public OpenWorldArchive? Open(int archive)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(archive, out OpenWorldArchive? known))
            {
                return known;
            }

            OpenWorldArchive? opened = null;
            if ((uint)archive < (uint)world.Archives.Count)
            {
                FileByteSource? file = null;
                try
                {
                    file = new FileByteSource(world.Archives[archive].Path);
                    ArchiveIndex index = ArchiveIndexer.Load(file, scanCache, namer: new ContentNamer()).Index;
                    _files.Add(file);
                    opened = new OpenWorldArchive(file, index);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    file?.Dispose();
                }
            }

            _open[archive] = opened;
            return opened;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (FileByteSource file in _files)
            {
                file.Dispose();
            }

            _files.Clear();
            _open.Clear();
        }
    }
}

/// <summary>
/// Reads the models the world places, as GPU-ready content with every level of detail the
/// drawable has, materials with their textures found (in pools by asset key, or wherever the
/// lookup looks) but left as stored, and switch distances worked out from each level's
/// triangles. Drawable dictionaries hold many models, so assembled resources are kept a while
/// and shared. Thread-safe: many loader threads use one.
/// </summary>
public sealed class WorldModelLoader
{
    /// <summary>Pixels per metre at one metre for a 1080-pixel-high view at the fly camera's field of view.</summary>
    public const float PixelsPerUnitAtOne = 1300;

    /// <summary>Levels of detail read per model at most.</summary>
    public const int MaxLevels = 4;

    private readonly WorldIndex _world;
    private readonly IWorldArchiveSource _archives;
    private readonly ITextureLookup? _textures;
    private readonly Func<NameDictionary> _names;
    private readonly ResourceCache _resources;

    /// <param name="textures">Where materials' textures are looked for (pools and dictionaries); null for none.</param>
    /// <param name="names">Names for drawables that only have hashes (read when a model is loaded, so later lists count).</param>
    /// <param name="cacheBytes">Assembled resources kept for other models of the same dictionary.</param>
    public WorldModelLoader(WorldIndex world, IWorldArchiveSource archives, ITextureLookup? textures, Func<NameDictionary>? names = null, long cacheBytes = 192L << 20)
    {
        _world = world;
        _archives = archives;
        _textures = textures;
        _names = names ?? (() => NameDictionary.Empty);
        _resources = new ResourceCache(cacheBytes);
    }

    public TilingRules Rules { get; init; } = TilingRules.Default;

    /// <summary>The archives the models are read from (the grass is read from them too).</summary>
    public IWorldArchiveSource Archives => _archives;

    /// <summary>Models read so far, and the time spent reading them.</summary>
    public (long Count, TimeSpan Time) Loaded => (Interlocked.Read(ref _loaded), TimeSpan.FromTicks(Interlocked.Read(ref _loadTicks)));

    private long _loaded;
    private long _loadTicks;

    /// <summary>Reads the model of <paramref name="drawable"/>.</summary>
    /// <exception cref="InvalidDataException">The model cannot be read or has no geometry.</exception>
    /// <exception cref="IOException">The archive cannot be read.</exception>
    public ArchetypeContent Load(DrawableRef drawable, string name, CancellationToken cancellationToken)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        ModelResource resource = _resources.Get((drawable.Archive, drawable.EntryOffset), () => Read(drawable, cancellationToken))
            ?? throw new InvalidDataException($"{name}: the model entry cannot be read.");
        cancellationToken.ThrowIfCancellationRequested();
        DrawableInfo info = drawable.DictionaryIndex == DrawableRef.NotInDictionary
            ? resource.Drawables[0]
            : resource.Drawables.FirstOrDefault(d => d.Index == drawable.DictionaryIndex) ?? throw new InvalidDataException($"{name}: the dictionary has no drawable {drawable.DictionaryIndex}.");

        NameDictionary names = _names();
        var builder = new MeshBuilder { Edges = false, MergeParts = true };
        IReadOnlyList<ModelMaterial>? materials = null;
        var triangles = new List<int>();
        float radius = 1;
        InvalidDataException? first = null;
        foreach (int lod in info.Lods.Take(MaxLevels))
        {
            Model model;
            try
            {
                model = resource.Decode(info, lod, names, Rules, ModelResource.TexturesUndecoded, _textures);
            }
            catch (InvalidDataException ex)
            {
                first ??= ex;
                continue;
            }

            if (model.Meshes.Count == 0)
            {
                continue;
            }

            materials ??= model.Materials;
            if (triangles.Count == 0)
            {
                radius = model.Radius;
            }

            foreach (ModelMesh mesh in model.Meshes)
            {
                // World models keep other data in their vertex colours (occlusion, masks), so they never colour a part.
                builder.AddPart(mesh.Positions, mesh.Indices, mesh.Normals ?? [], mesh.TexCoords ?? [], [], mesh.Material, useColors: false);
            }

            builder.EndLod();
            triangles.Add(model.TriangleCount);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (triangles.Count == 0)
        {
            throw first ?? new InvalidDataException($"{name} has no geometry.");
        }

        MeshData built = builder.Build(name);
        float[] distances = SwitchDistances(radius, triangles);
        Interlocked.Increment(ref _loaded);
        Interlocked.Add(ref _loadTicks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
        return new ArchetypeContent(built, [.. (materials ?? []).Select(MaterialDesc.From)], distances);
    }

    /// <summary>
    /// The distance each level is drawn to: coarser levels take over once finer ones' triangles
    /// would be packed too tightly on screen. The last level has no limit: the placement data
    /// decides how far away a model is drawn at all.
    /// </summary>
    public static float[] SwitchDistances(float radius, IReadOnlyList<int> triangles)
    {
        float[] distances = LodPolicy.DistancesFor(Math.Max(radius, 0.05f), triangles, PixelsPerUnitAtOne, pixelsPerTriangle: 4);
        distances[^1] = float.PositiveInfinity;
        return distances;
    }

    private ModelResource? Read(DrawableRef drawable, CancellationToken cancellationToken)
    {
        if (_archives.Open(drawable.Archive) is not { } archive || archive.EntryAt(drawable.EntryOffset) is not { } entry)
        {
            return null;
        }

        ResourceData data = ResourceAssembler.Assemble(archive.Source, archive.Index, entry, cancellationToken);
        return ModelResource.TryRead(data, _names());
    }

    /// <summary>Assembled resources by archive and entry, least recently used dropped beyond a byte budget.</summary>
    private sealed class ResourceCache(long budget)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(int, long), LinkedListNode<(int, long)>> _nodes = [];
        private readonly Dictionary<(int, long), Lazy<ModelResource?>> _items = [];
        private readonly Dictionary<(int, long), long> _sizes = [];
        private readonly LinkedList<(int, long)> _order = new();
        private long _bytes;

        public ModelResource? Get((int, long) key, Func<ModelResource?> read)
        {
            Lazy<ModelResource?> item;
            lock (_gate)
            {
                if (_items.TryGetValue(key, out Lazy<ModelResource?>? known))
                {
                    item = known;
                    LinkedListNode<(int, long)> node = _nodes[key];
                    _order.Remove(node);
                    _order.AddFirst(node);
                }
                else
                {
                    item = new Lazy<ModelResource?>(read, LazyThreadSafetyMode.ExecutionAndPublication);
                    _items[key] = item;
                    _nodes[key] = _order.AddFirst(key);
                }
            }

            ModelResource? resource;
            try
            {
                resource = item.Value;
            }
            catch
            {
                Forget(key, item);
                throw;
            }

            lock (_gate)
            {
                if (_items.TryGetValue(key, out Lazy<ModelResource?>? current) && current == item && !_sizes.ContainsKey(key))
                {
                    long size = resource is null ? 64 : resource.Resource.System.Length + resource.Resource.Graphics.Length;
                    _sizes[key] = size;
                    _bytes += size;
                    while (_bytes > budget && _order.Last is { } last && last.Value != key)
                    {
                        Drop(last.Value);
                    }
                }
            }

            return resource;
        }

        private void Forget((int, long) key, Lazy<ModelResource?> item)
        {
            lock (_gate)
            {
                if (_items.TryGetValue(key, out Lazy<ModelResource?>? current) && current == item)
                {
                    Drop(key);
                }
            }
        }

        private void Drop((int, long) key)
        {
            _items.Remove(key);
            if (_nodes.Remove(key, out LinkedListNode<(int, long)>? node))
            {
                _order.Remove(node);
            }

            if (_sizes.Remove(key, out long size))
            {
                _bytes -= size;
            }
        }
    }
}
