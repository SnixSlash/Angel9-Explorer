using Angel9.Core.IO;

namespace Angel9.Formats.Textures;

/// <summary>Where a texture is kept: a pool file and the texture's position in it.</summary>
public readonly record struct PoolLocation(string PoolPath, int Index)
{
    /// <summary>"maps/ttdb_maps_0_3 #000123", as a set of pools names it.</summary>
    public override string ToString() => $"{TextureLibrary.PoolName(PoolPath)} #{Index:D6}";
}

/// <summary>
/// Which texture pool holds the texture with a given asset key. Built by reading only the
/// pools' tables (a few seconds for a whole game's 57 pools), so a texture can be found
/// without opening every pool to browse it. Read-only once built.
/// </summary>
public sealed class PoolKeyIndex
{
    private readonly string[] _pools;
    private readonly Dictionary<ulong, (int Pool, int Index)> _byKey;

    private PoolKeyIndex(string[] pools, Dictionary<ulong, (int, int)> byKey, IReadOnlyList<string> problems)
    {
        _pools = pools;
        _byKey = byKey;
        Problems = problems;
    }

    public static PoolKeyIndex Empty { get; } = new([], [], []);

    /// <summary>The pools indexed, by full path.</summary>
    public IReadOnlyList<string> Pools => _pools;

    /// <summary>Textures with an asset key.</summary>
    public int Count => _byKey.Count;

    /// <summary>Pools that could not be read, one line each.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>Reads each pool's table; a key found in several pools keeps the first.</summary>
    public static PoolKeyIndex Build(IEnumerable<string> poolPaths, CancellationToken cancellationToken = default)
    {
        string[] pools = [.. poolPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)];
        var tables = new (ulong? Key, int Index)[pools.Length][];
        var problems = new string?[pools.Length];
        Parallel.For(0, pools.Length, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 }, i =>
        {
            try
            {
                using var file = new FileByteSource(pools[i]);
                tables[i] = [.. TexturePool.Open(file).Textures.Select(t => (t.AssetKey, t.Index))];
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                tables[i] = [];
                problems[i] = $"{Path.GetFileName(pools[i])}: {ex.Message}";
            }
        });

        var byKey = new Dictionary<ulong, (int, int)>(tables.Sum(t => t.Length));
        for (int p = 0; p < pools.Length; p++)
        {
            foreach ((ulong? key, int index) in tables[p])
            {
                if (key is { } value && value != 0)
                {
                    byKey.TryAdd(value, (p, index));
                }
            }
        }

        return new PoolKeyIndex(pools, byKey, [.. problems.OfType<string>()]);
    }

    /// <summary>Every indexed texture: its asset key, its pool (into <see cref="Pools"/>) and its position there, in pool order.</summary>
    public IEnumerable<(ulong Key, int Pool, int Index)> Textures => _byKey.Select(pair => (pair.Key, pair.Value.Pool, pair.Value.Index));

    /// <summary>The pool and position of the texture with this asset key, if an indexed pool holds it.</summary>
    public PoolLocation? Find(ulong key) =>
        _byKey.TryGetValue(key, out var at) ? new PoolLocation(_pools[at.Pool], at.Index) : null;
}
