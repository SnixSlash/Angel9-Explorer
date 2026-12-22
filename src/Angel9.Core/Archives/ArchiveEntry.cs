using System.Collections.Immutable;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>One zlib stream belonging to an entry, or a stretch of bytes stored as they are.</summary>
/// <param name="Offset">Where the stream starts in the archive.</param>
/// <param name="Stored">The bytes are kept as they are (audio, video), not as a zlib stream; both sizes are then equal.</param>
public readonly record struct EntryChunk(long Offset, int StoredSize, int DecodedSize, bool Stored = false);

/// <summary>A file inside an archive, however the index that lists it was obtained.</summary>
public sealed class ArchiveEntry
{
    /// <param name="label">A readable name guessed from the content, if any.</param>
    /// <param name="content">What the content turned out to be, if it was looked at.</param>
    public ArchiveEntry(string name, FileKind kind, ImmutableArray<EntryChunk> chunks, string? label = null, ContentKind content = ContentKind.NotChecked)
    {
        if (chunks.IsDefaultOrEmpty)
        {
            throw new ArgumentException("An entry needs at least one chunk.", nameof(chunks));
        }

        Name = name;
        Kind = kind;
        Chunks = chunks;
        Label = string.IsNullOrEmpty(label) ? null : label;
        Content = content;
        Category = ContentKindExtensions.Category(kind, content);
        Offset = chunks[0].Offset;
        StoredSize = chunks[^1].Offset + chunks[^1].StoredSize - Offset;
        foreach (EntryChunk chunk in chunks)
        {
            DecodedSize += chunk.DecodedSize;
        }
    }

    /// <summary>Path inside the archive, with '/' between folders. For carved entries, the offset.</summary>
    public string Name { get; }

    /// <summary>
    /// A readable name guessed from the content (an XML root element, a texture name...),
    /// without extension. A guess: several entries can share one.
    /// </summary>
    public string? Label { get; }

    public FileKind Kind { get; }

    /// <summary>What the content is, finer than <see cref="Kind"/>: a drawable, a texture dictionary.</summary>
    public ContentKind Content { get; }

    public EntryCategory Category { get; }

    /// <summary>What to call the entry's type: "Drawable", "Texture dictionary", "XML".</summary>
    public string TypeName => ContentKindExtensions.TypeName(Kind, Content);

    public ImmutableArray<EntryChunk> Chunks { get; }

    public long Offset { get; }

    /// <summary>Bytes occupied in the archive, from the first chunk to the end of the last.</summary>
    public long StoredSize { get; }

    public long DecodedSize { get; }

    /// <summary>The label with the kind's extension when there is one, otherwise the name.</summary>
    public string DisplayName => Label is null ? Name : Label + Kind.Extension();

    /// <summary>What to call the entry on disk: unique, and readable when there is a label.</summary>
    public string FileName => Label is null ? Name : $"{Label}_{Name}";

    /// <summary>The same entry named and typed anew, for what is learnt after the scan (in memory only).</summary>
    public ArchiveEntry Relabel(string? label, ContentKind content) => new(Name, Kind, Chunks, label, content);
}

/// <summary>What a namer made of an entry's start.</summary>
/// <param name="Label">A name without extension, or null.</param>
public readonly record struct EntryHint(string? Label, ContentKind Content);

/// <summary>
/// Suggests a readable name for an entry, and says what it holds, from the start of its
/// decoded data. The scanner calls it once per entry with data it has already decoded, so
/// naming costs no extra reads.
/// </summary>
public interface IEntryNamer
{
    /// <summary>How many leading decoded bytes the namer wants to see.</summary>
    int HeadLength { get; }

    /// <summary>Changes whenever the suggestions would, so cached indexes are rebuilt.</summary>
    int Version { get; }

    EntryHint Describe(ReadOnlySpan<byte> head, FileKind kind);

    /// <summary>
    /// A second look, once the scan is done, at an entry whose start did not settle what it is
    /// or what to call it: the namer may read more of it from <paramref name="archive"/>.
    /// Returns null to keep what <see cref="Describe"/> said. Called from several threads at once.
    /// </summary>
    EntryHint? Refine(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, CancellationToken cancellationToken) => null;
}
