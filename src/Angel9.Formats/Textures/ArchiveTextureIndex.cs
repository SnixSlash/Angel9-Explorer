using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Textures;

/// <summary>
/// The texture dictionaries in one archive, indexed so models can find textures kept outside
/// their own resource. Building reads the first block of every resource that may be a texture
/// dictionary and the system part of each one that is; pixels are read only once a texture is wanted, and the last
/// few dictionaries read are kept.
/// </summary>
public sealed class ArchiveTextureIndex : ITextureLookup
{
    private const int KeptDictionaries = 16;

    private readonly IByteSource _source;
    private readonly ArchiveIndex _index;
    private readonly ArchiveEntry[] _dictionaries;
    private readonly TextureMap<(int Dictionary, int Texture)> _map;
    private readonly Lock _gate = new();
    private readonly LinkedList<(int Dictionary, TextureDictionary Value)> _kept = new();

    private ArchiveTextureIndex(IByteSource source, ArchiveIndex index, string name, ArchiveEntry[] dictionaries, TextureMap<(int, int)> map, int textures)
    {
        _source = source;
        _index = index;
        Name = name;
        _dictionaries = dictionaries;
        _map = map;
        TextureCount = textures;
    }

    public string Name { get; }

    public int DictionaryCount => _dictionaries.Length;

    public int TextureCount { get; }

    /// <summary>Finds the archive's texture dictionaries, using every core but one.</summary>
    /// <param name="name">How the archive is named in notes.</param>
    public static ArchiveTextureIndex Build(IByteSource source, ArchiveIndex index, string name, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        // A scan with a namer says which resources are texture dictionaries; only those, and any it
        // could not tell, need reading.
        ArchiveEntry[] roots = [.. index.Entries.Where(entry => ResourceAssembler.LooksLikeRoot(entry)
            && entry.Content is Angel9.Core.ContentKind.TextureDictionary or Angel9.Core.ContentKind.NotChecked)];
        var found = new TextureInfo[]?[roots.Length];
        int done = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
        };
        Parallel.For(
            0,
            roots.Length,
            options,
            () => new EntryDecoder(source, readBufferSize: 64 * 1024),
            (i, _, decoder) =>
            {
                found[i] = TryRead(source, index, roots[i], decoder, cancellationToken);
                int count = Interlocked.Increment(ref done);
                if (count % 512 == 0)
                {
                    progress?.Report($"Indexing textures in {name}: {count:N0} of {roots.Length:N0} resources…");
                }

                return decoder;
            },
            _ => { });

        // Built in archive order, so the first dictionary with a texture wins, as it would for a single thread.
        var dictionaries = new List<ArchiveEntry>();
        var map = new TextureMap<(int, int)>();
        int textures = 0;
        for (int i = 0; i < roots.Length; i++)
        {
            if (found[i] is not { } list)
            {
                continue;
            }

            foreach (TextureInfo texture in list)
            {
                map.Add(texture, (dictionaries.Count, texture.Index));
                textures++;
            }

            dictionaries.Add(roots[i]);
        }

        return new ArchiveTextureIndex(source, index, name, [.. dictionaries], map, textures);
    }

    public TextureHit? Find(TextureRef reference)
    {
        if (!_map.TryFind(reference, out (int Dictionary, int Texture) at))
        {
            return null;
        }

        TextureDictionary dictionary = Open(at.Dictionary);
        return at.Texture < dictionary.Textures.Count
            ? new TextureHit(dictionary, dictionary.Textures[at.Texture], $"{_dictionaries[at.Dictionary].DisplayName} in {Name}")
            : null;
    }

    /// <summary>A texture dictionary's textures, or null for any other resource. Reads the first block before the rest.</summary>
    private static TextureInfo[]? TryRead(IByteSource source, ArchiveIndex index, ArchiveEntry root, EntryDecoder decoder, CancellationToken cancellationToken)
    {
        try
        {
            if (root.Chunks.Length == 0)
            {
                return null;
            }

            ReadOnlySpan<byte> head = decoder.DecodeChunk(root.Chunks[0]);
            if (head.Length < 0x40 || !TextureDictionary.LooksLikeDictionary(new ResourceData(head.ToArray(), [])))
            {
                return null;
            }

            ResourceData system = ResourceAssembler.Assemble(source, index, root, cancellationToken, includeGraphics: false);
            return TextureDictionary.TryRead(system) is { } dictionary ? [.. dictionary.Textures] : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private TextureDictionary Open(int index)
    {
        lock (_gate)
        {
            for (LinkedListNode<(int Dictionary, TextureDictionary Value)>? node = _kept.First; node is not null; node = node.Next)
            {
                if (node.Value.Dictionary == index)
                {
                    _kept.Remove(node);
                    _kept.AddFirst(node);
                    return node.Value.Value;
                }
            }
        }

        ResourceData data = ResourceAssembler.Assemble(_source, _index, _dictionaries[index]);
        TextureDictionary dictionary = TextureDictionary.TryRead(data)
            ?? throw new InvalidDataException($"{_dictionaries[index].DisplayName} no longer reads as a texture dictionary.");
        lock (_gate)
        {
            _kept.AddFirst((index, dictionary));
            while (_kept.Count > KeptDictionaries)
            {
                _kept.RemoveLast();
            }
        }

        return dictionary;
    }
}
