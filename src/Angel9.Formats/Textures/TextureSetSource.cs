using Angel9.Core.IO;

namespace Angel9.Formats.Textures;

/// <summary>
/// Several texture pools seen as one source: all their textures in pool order, each read from
/// the pool it belongs to. For browsing a category of pools (terrain, props) or all of a game's.
/// </summary>
public sealed class TextureSetSource : ITextureSource, IDisposable
{
    private readonly List<FileByteSource> _files;
    private readonly Dictionary<TextureInfo, (TexturePool Pool, string Name)> _owners;

    private TextureSetSource(List<FileByteSource> files, IReadOnlyList<TextureInfo> textures, Dictionary<TextureInfo, (TexturePool, string)> owners, IReadOnlyList<string> notes, int pools)
    {
        _files = files;
        Textures = textures;
        _owners = owners;
        Notes = notes;
        PoolCount = pools;
    }

    public IReadOnlyList<TextureInfo> Textures { get; }

    /// <summary>Pools that could not be opened, one line each.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>How many pools opened.</summary>
    public int PoolCount { get; }

    /// <summary>Opens each pool, several at once. One that fails is left out and noted.</summary>
    /// <param name="pools">Each pool's path and the name to give it.</param>
    public static TextureSetSource Open(IReadOnlyList<(string Path, string Name)> pools, CancellationToken cancellationToken = default)
    {
        var opened = new (FileByteSource? File, TexturePool? Pool, string? Error)[pools.Count];
        try
        {
            Parallel.For(0, pools.Count, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 }, i =>
            {
                FileByteSource? file = null;
                try
                {
                    file = new FileByteSource(pools[i].Path);
                    opened[i] = (file, TexturePool.Open(file), null);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    file?.Dispose();
                    opened[i] = (null, null, $"{pools[i].Name}: {ex.Message}");
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Stopped part way: close what was opened, so no file stays open after this returns.
            foreach ((FileByteSource? file, _, _) in opened)
            {
                file?.Dispose();
            }

            throw;
        }

        var files = new List<FileByteSource>();
        var textures = new List<TextureInfo>();
        var owners = new Dictionary<TextureInfo, (TexturePool, string)>(ReferenceEqualityComparer.Instance);
        var notes = new List<string>();
        for (int i = 0; i < pools.Count; i++)
        {
            if (opened[i] is { File: { } file, Pool: { } pool })
            {
                files.Add(file);
                foreach (TextureInfo texture in pool.Textures)
                {
                    textures.Add(texture);
                    owners[texture] = (pool, pools[i].Name);
                }
            }
            else
            {
                notes.Add(opened[i].Error!);
            }
        }

        return new TextureSetSource(files, textures, owners, notes, files.Count);
    }

    /// <summary>The name of the pool a texture of this set comes from.</summary>
    public string? PoolOf(TextureInfo texture) => _owners.TryGetValue(texture, out var owner) ? owner.Name : null;

    public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules) =>
        _owners.TryGetValue(texture, out var owner)
            ? owner.Pool.ReadLevel(texture, mip, slice, rules)
            : throw new ArgumentException("The texture is not part of this set.", nameof(texture));

    public void Dispose()
    {
        foreach (FileByteSource file in _files)
        {
            file.Dispose();
        }
    }
}
