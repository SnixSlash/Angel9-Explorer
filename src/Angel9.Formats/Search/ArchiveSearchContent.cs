using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Search;

/// <summary>How far reading an archive's searchable content has got.</summary>
public readonly record struct ContentProgress(int Done, int Total);

/// <summary>
/// What search finds inside an archive's resources rather than in an index Angel9 already has:
/// the textures of its texture dictionaries (by name, and by asset key or name hash) and the
/// strings of its text tables. Reading it takes one pass over those resources only; the
/// result is cached (<see cref="SearchCache"/>).
/// </summary>
/// <param name="Failed">Resources that looked like one of the two but could not be read.</param>
public sealed record ArchiveSearchContent(string ArchivePath, FileStamp Stamp, SearchSegment Textures, SearchSegment Strings, int Dictionaries, int Tables, int Failed)
{
    /// <summary>Changes whenever what is read would.</summary>
    public const int Version = 1;

    private const int TextureShift = 12; // TextureDictionary.MaxTextures = 4096
    private const int RowShift = 18;

    /// <summary>A dictionary texture item's dictionary name and its texture number.</summary>
    public static (string Dictionary, int Texture) TextureAt(SearchSegment segment, int item)
    {
        int info = segment.InfoAt(item);
        int dictionary = info >>> TextureShift;
        return (dictionary < segment.Sources.Count ? segment.Sources[dictionary] : string.Empty, info & ((1 << TextureShift) - 1));
    }

    /// <summary>A string item's table name and row (rows past 262,143 read as that).</summary>
    public static (string Table, int Row) StringAt(SearchSegment segment, int item)
    {
        int info = segment.InfoAt(item);
        int table = info >>> RowShift;
        return (table < segment.Sources.Count ? segment.Sources[table] : string.Empty, info & ((1 << RowShift) - 1));
    }

    /// <summary>
    /// Reads every texture dictionary's texture list (system part only) and every text table of
    /// the archive, in parallel. Unreadable resources are counted, not fatal.
    /// </summary>
    public static ArchiveSearchContent Read(IByteSource source, string archivePath, FileStamp stamp, ArchiveIndex index, IProgress<ContentProgress>? progress = null, CancellationToken cancellationToken = default, int maxThreads = 0)
    {
        ArchiveEntry[] wanted = [.. index.Entries.Where(e => e.Kind == FileKind.Resource && e.Content is ContentKind.TextureDictionary or ContentKind.TextTable)];
        var textures = new TextureInfo[]?[wanted.Length];
        var strings = new IReadOnlyList<string>?[wanted.Length];
        int failed = 0, done = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxThreads > 0 ? maxThreads : Math.Max(1, Environment.ProcessorCount - 1),
        };
        Parallel.For(0, wanted.Length, options, i =>
        {
            ArchiveEntry entry = wanted[i];
            try
            {
                if (entry.Content == ContentKind.TextureDictionary)
                {
                    ResourceData system = ResourceAssembler.Assemble(source, index, entry, cancellationToken, includeGraphics: false);
                    textures[i] = TextureDictionary.TryRead(system) is { } dictionary ? [.. dictionary.Textures] : null;
                }
                else
                {
                    ResourceData data = MetaResource.Assemble(source, index, entry, cancellationToken);
                    strings[i] = MetaResource.TryRead(data) is { } document ? TextTable.TryRead(document) : null;
                }

                if (textures[i] is null && strings[i] is null)
                {
                    Interlocked.Increment(ref failed);
                }
            }
            catch (InvalidDataException)
            {
                Interlocked.Increment(ref failed);
            }

            int count = Interlocked.Increment(ref done);
            if (count % 256 == 0)
            {
                progress?.Report(new ContentProgress(count, wanted.Length));
            }
        });

        string path = Path.GetFullPath(archivePath);
        var dictionaryNames = new List<string>();
        var tableNames = new List<string>();
        var textureItems = new SearchSegmentBuilder(SearchKind.DictionaryTexture, path, dictionaryNames);
        var stringItems = new SearchSegmentBuilder(SearchKind.Text, path, tableNames);
        for (int i = 0; i < wanted.Length; i++)
        {
            if (textures[i] is { } list)
            {
                int number = dictionaryNames.Count;
                dictionaryNames.Add(wanted[i].DisplayName);
                foreach (TextureInfo texture in list)
                {
                    ulong hash = texture.AssetKey ?? (texture.NameHash is { } h ? h : Murmur3.AssetKey(texture.Name.ToLowerInvariant()));
                    textureItems.Add(texture.Name, wanted[i].Offset, (number << TextureShift) | (texture.Index & ((1 << TextureShift) - 1)), hash);
                }
            }
            else if (strings[i] is { } rows)
            {
                int number = tableNames.Count;
                tableNames.Add(wanted[i].DisplayName);
                for (int row = 0; row < rows.Count; row++)
                {
                    if (!string.IsNullOrWhiteSpace(rows[row]))
                    {
                        stringItems.Add(rows[row], wanted[i].Offset, (number << RowShift) | Math.Min(row, (1 << RowShift) - 1));
                    }
                }
            }
        }

        progress?.Report(new ContentProgress(wanted.Length, wanted.Length));
        return new ArchiveSearchContent(path, stamp, textureItems.Build(), stringItems.Build(), dictionaryNames.Count, tableNames.Count, failed);
    }
}
