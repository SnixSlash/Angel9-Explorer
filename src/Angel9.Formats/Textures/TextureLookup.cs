using System.Text.RegularExpressions;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Models;

namespace Angel9.Formats.Textures;

/// <summary>A texture found for a material, and where it came from.</summary>
/// <param name="Origin">The file (and entry) it was found in, for notes.</param>
public sealed record TextureHit(ITextureSource Source, TextureInfo Texture, string Origin);

/// <summary>Finds textures by what a material stores: an asset key, a name hash or a name.</summary>
public interface ITextureLookup
{
    TextureHit? Find(TextureRef reference);
}

/// <summary>
/// Textures indexed the way materials refer to them: by 64-bit asset key, by 32-bit name hash
/// and by name. A real name also gives its asset key (MurmurHash3) and hash (joaat).
/// </summary>
internal sealed class TextureMap<T>
{
    private readonly Dictionary<ulong, T> _byKey = [];
    private readonly Dictionary<uint, T> _byHash = [];
    private readonly Dictionary<string, T> _byName = new(StringComparer.OrdinalIgnoreCase);

    public void Add(TextureInfo texture, T value)
    {
        if (texture.AssetKey is { } key && key != 0)
        {
            _byKey.TryAdd(key, value);
        }

        if (texture.NameHash is { } hash && hash != 0)
        {
            _byHash.TryAdd(hash, value);
        }

        if (!PlaceholderNames.IsPlaceholder(texture.Name))
        {
            _byKey.TryAdd(Murmur3.AssetKey(texture.Name), value);
            _byHash.TryAdd(Joaat.HashName(texture.Name), value);
            _byName.TryAdd(texture.Name, value);
        }
    }

    public bool TryFind(TextureRef reference, out T value)
    {
        value = default!;
        return (reference.AssetKey is { } key && _byKey.TryGetValue(key, out value!))
            || (reference.NameHash is { } hash && _byHash.TryGetValue(hash, out value!))
            || (reference.Name is { } name && _byName.TryGetValue(name, out value!));
    }
}

/// <summary>Names readers make up when a texture has none ("texture_003", "texture_1A2B…").</summary>
internal static partial class PlaceholderNames
{
    public static bool IsPlaceholder(string name) => name.Length == 0 || Placeholder().IsMatch(name);

    [GeneratedRegex("^texture_[0-9A-Fa-f]{3,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}

/// <summary>A lookup over one texture source, such as a <c>.ttpf</c> pool or a texture dictionary.</summary>
public sealed class SourceTextureLookup : ITextureLookup, IDisposable
{
    private readonly TextureMap<TextureInfo> _map = new();
    private readonly IDisposable? _owned;

    /// <param name="owned">Disposed with the lookup, for example the file a pool was opened from.</param>
    public SourceTextureLookup(ITextureSource source, string origin, IDisposable? owned = null)
    {
        Source = source;
        Origin = origin;
        _owned = owned;
        foreach (TextureInfo texture in source.Textures)
        {
            _map.Add(texture, texture);
        }
    }

    public ITextureSource Source { get; }

    public string Origin { get; }

    /// <summary>Opens a <c>.ttpf</c> pool file; the lookup owns the open file.</summary>
    /// <param name="origin">How the pool is named in notes; its file name by default.</param>
    /// <exception cref="InvalidDataException">Not a texture pool.</exception>
    public static SourceTextureLookup OpenPool(string path, string? origin = null)
    {
        var file = new FileByteSource(path);
        try
        {
            return new SourceTextureLookup(TexturePool.Open(file), origin ?? Path.GetFileName(path), file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public TextureHit? Find(TextureRef reference) =>
        _map.TryFind(reference, out TextureInfo texture) ? new TextureHit(Source, texture, Origin) : null;

    public void Dispose() => _owned?.Dispose();
}

/// <summary>A lookup together with something it needs kept open, such as the archive file it reads.</summary>
public sealed class OwnedTextureLookup(ITextureLookup inner, IDisposable owned) : ITextureLookup, IDisposable
{
    public ITextureLookup Inner { get; } = inner;

    public TextureHit? Find(TextureRef reference) => Inner.Find(reference);

    public void Dispose()
    {
        (Inner as IDisposable)?.Dispose();
        owned.Dispose();
    }
}

/// <summary>
/// Every texture source a model's materials may come from: archives' texture dictionaries and
/// texture pools. Sources can be added ready or as work to do later, so opening files stays
/// quick and the indexing happens only once a model needs it. Thread-safe.
/// </summary>
public sealed class TextureLibrary : ITextureLookup, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<Item> _items = [];
    private readonly CancellationTokenSource _disposed = new();
    private Task? _building;

    /// <summary>Indexes one source; may report what it is doing, and may throw IOException or InvalidDataException.</summary>
    public delegate ITextureLookup Builder(IProgress<string>? progress, CancellationToken cancellationToken);

    /// <summary>Sources that are indexed, and how many still wait.</summary>
    public (int Ready, int Pending) Counts
    {
        get
        {
            lock (_gate)
            {
                return (_items.Count(i => i.Lookup is not null), _items.Count(i => i.Build is not null));
            }
        }
    }

    public bool HasPending => Counts.Pending > 0;

    /// <summary>Sources that could not be indexed, with the reason.</summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            lock (_gate)
            {
                return [.. _items.Where(i => i.Problem is not null).Select(i => $"{i.Name}: {i.Problem}")];
            }
        }
    }

    /// <summary>One line per source: what it is and how many textures it holds, or why it could not be read.</summary>
    public IReadOnlyList<string> Summary
    {
        get
        {
            lock (_gate)
            {
                return [.. _items.Select(i => i.Lookup is { } lookup ? $"{i.Name}: {Describe(lookup)}" : i.Problem is { } problem ? $"{i.Name}: {problem}" : $"{i.Name}: not indexed yet")];
            }
        }
    }

    private static string Describe(ITextureLookup lookup) => lookup switch
    {
        ArchiveTextureIndex archive => $"{archive.TextureCount:N0} textures in {archive.DictionaryCount:N0} texture dictionaries",
        SourceTextureLookup source => $"{source.Source.Textures.Count:N0} textures",
        OwnedTextureLookup owned => Describe(owned.Inner),
        _ => "textures",
    };

    /// <summary>
    /// A pool's name for notes: from the folder above its <c>data</c> folder on
    /// ("story000/data/ttdb/maps/ttdb_maps.ttpf"), since several pools share a file name.
    /// </summary>
    public static string PoolName(string path)
    {
        string[] parts = Path.GetFullPath(path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int data = Array.FindLastIndex(parts, p => p.Equals("data", StringComparison.OrdinalIgnoreCase));
        return data > 0 ? string.Join('/', parts[(data - 1)..]) : Path.GetFileName(path);
    }

    /// <summary>How many folders up from an archive <see cref="NearbyPools"/> looks for a <c>data/ttdb</c> folder.</summary>
    public const int PoolSearchDepth = 4;

    /// <summary>
    /// The <c>.ttpf</c> pools that may hold an archive's textures, nearest first: those beside
    /// it, then those under a <c>data/ttdb</c> folder beside it or beside a folder above it. The
    /// game keeps a pack's pools in <c>pack/&lt;name&gt;/data/ttdb</c> and the shared ones in
    /// <c>data/ttdb</c> at its root (seen in real files).
    /// </summary>
    public static IReadOnlyList<string> NearbyPools(string path)
    {
        string full = Path.GetFullPath(path);
        var found = new List<string>();
        try
        {
            string? folder = Path.GetDirectoryName(full);
            if (folder is not null)
            {
                found.AddRange(Directory.EnumerateFiles(folder, "*.ttpf").Order(StringComparer.OrdinalIgnoreCase));
            }

            for (int up = 0; folder is not null && up <= PoolSearchDepth; up++, folder = Path.GetDirectoryName(folder))
            {
                string ttdb = Path.Combine(folder, "data", "ttdb");
                if (Directory.Exists(ttdb))
                {
                    found.AddRange(Directory.EnumerateFiles(ttdb, "*.ttpf", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Whatever was found before the folder could not be read.
        }

        return [.. found.Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !string.Equals(p, full, StringComparison.OrdinalIgnoreCase))];
    }

    public bool Contains(object owner)
    {
        lock (_gate)
        {
            return _items.Any(i => Equals(i.Owner, owner));
        }
    }

    /// <summary>Adds a ready source, replacing any earlier one of the same owner.</summary>
    public void Add(object owner, string name, ITextureLookup lookup)
    {
        Remove(owner);
        lock (_gate)
        {
            _items.Add(new Item(owner, name) { Lookup = lookup });
        }
    }

    /// <summary>Adds a source to index later, replacing any earlier one of the same owner.</summary>
    public void AddLater(object owner, string name, Builder build)
    {
        Remove(owner);
        lock (_gate)
        {
            _items.Add(new Item(owner, name) { Build = build });
        }
    }

    /// <summary>Takes out the owner's source; a lookup that owns files is disposed.</summary>
    public void Remove(object owner)
    {
        List<Item> removed;
        lock (_gate)
        {
            removed = [.. _items.Where(i => Equals(i.Owner, owner))];
            _items.RemoveAll(i => Equals(i.Owner, owner));
        }

        foreach (Item item in removed)
        {
            (item.Lookup as IDisposable)?.Dispose();
        }
    }

    /// <summary>Indexes every source still waiting, one after another, in the background.</summary>
    /// <remarks>Calls made while indexing is under way share it.</remarks>
    public Task BuildPendingAsync(IProgress<string>? progress = null)
    {
        lock (_gate)
        {
            if (_building is { IsCompleted: false } running)
            {
                return running;
            }

            return _building = Task.Run(() => BuildPending(progress));
        }
    }

    public TextureHit? Find(TextureRef reference)
    {
        ITextureLookup[] lookups;
        lock (_gate)
        {
            lookups = [.. _items.Select(i => i.Lookup).OfType<ITextureLookup>()];
        }

        foreach (ITextureLookup lookup in lookups)
        {
            try
            {
                if (lookup.Find(reference) is { } hit)
                {
                    return hit;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                // A file that changed or closed meanwhile: look elsewhere.
            }
        }

        return null;
    }

    /// <summary>Stops indexing, waits for the source being indexed, and closes the sources' files.</summary>
    public void Dispose()
    {
        _disposed.Cancel();
        Task? building;
        lock (_gate)
        {
            building = _building;
        }

        // A source being indexed is opened by then; it is closed below with the others.
        try
        {
            building?.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // It failed or was cancelled; nothing is left open.
        }

        List<Item> items;
        lock (_gate)
        {
            items = [.. _items];
            _items.Clear();
        }

        foreach (Item item in items)
        {
            (item.Lookup as IDisposable)?.Dispose();
        }
    }

    private void BuildPending(IProgress<string>? progress)
    {
        while (!_disposed.IsCancellationRequested)
        {
            Item? next;
            lock (_gate)
            {
                next = _items.FirstOrDefault(i => i.Build is not null);
            }

            if (next?.Build is not { } build)
            {
                return;
            }

            ITextureLookup? lookup = null;
            string? problem = null;
            try
            {
                progress?.Report($"Indexing textures in {next.Name}…");
                lookup = build(progress, _disposed.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                problem = ex.Message;
            }

            bool kept;
            lock (_gate)
            {
                kept = _items.Contains(next);
                if (kept)
                {
                    next.Build = null;
                    next.Lookup = lookup;
                    next.Problem = problem;
                }
            }

            if (!kept)
            {
                (lookup as IDisposable)?.Dispose(); // removed while it was being indexed
            }
        }
    }

    private sealed class Item(object owner, string name)
    {
        public object Owner { get; } = owner;

        public string Name { get; } = name;

        public ITextureLookup? Lookup { get; set; }

        public Builder? Build { get; set; }

        public string? Problem { get; set; }
    }
}
