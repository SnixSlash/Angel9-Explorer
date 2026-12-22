using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Search;

namespace Angel9.Formats.Scripts;

/// <summary>
/// What a script archive (script.rpf, story000_script.rpf) holds, found after the scan: its
/// script-data trees (with a label each), its object graph, and its protected files (the compiled
/// scripts, which the game encrypts), listed only by where they are. Built in well under a second
/// and held in memory, one per scanned index.
/// </summary>
public sealed class ScriptCatalogue
{
    private static readonly ConditionalWeakTable<ArchiveIndex, Lazy<ScriptCatalogue>> Built = new();

    private readonly Dictionary<long, string> _labels;

    private ScriptCatalogue(ScriptArchiveLayout layout, IReadOnlyList<long> data, IReadOnlyList<long> graphs, IReadOnlyList<ArchiveEntry> protectedEntries, Dictionary<long, string> labels, int unreadable)
    {
        Layout = layout;
        DataEntries = data;
        GraphEntries = graphs;
        ProtectedEntries = protectedEntries;
        _labels = labels;
        Unreadable = unreadable;
    }

    public static ScriptCatalogue Empty { get; } = new(ScriptArchiveLayout.None, [], [], [], [], 0);

    public ScriptArchiveLayout Layout { get; }

    /// <summary>Offsets of the PSIN entries that hold script-data trees.</summary>
    public IReadOnlyList<long> DataEntries { get; }

    /// <summary>Offsets of the entries that hold an object graph.</summary>
    public IReadOnlyList<long> GraphEntries { get; }

    /// <summary>The protected files as entries of their own (stored as they are), in archive order.</summary>
    public IReadOnlyList<ArchiveEntry> ProtectedEntries { get; }

    /// <summary>Script-data entries whose tree could not be read (they keep their offset as a name).</summary>
    public int Unreadable { get; }

    public bool IsEmpty => DataEntries.Count == 0 && GraphEntries.Count == 0 && ProtectedEntries.Count == 0;

    /// <summary>Script archives are named for it: script.rpf and the packs' *_script.rpf.</summary>
    public static bool IsScriptArchive(string path) =>
        Path.GetFileNameWithoutExtension(path).EndsWith("script", StringComparison.OrdinalIgnoreCase);

    /// <summary>The label a protected file is listed under (they have no names Angel9 can read).</summary>
    public static string ProtectedLabel(int number) => $"protected_{number:D3}";

    /// <summary>The label of a script-data tree or object graph, or null for any other entry.</summary>
    public string? LabelOf(long offset) => _labels.GetValueOrDefault(offset);

    /// <summary>The catalogue of a scanned index, built once and shared (by the file's view and by search).</summary>
    public static ScriptCatalogue For(IByteSource source, ArchiveIndex index, NameDictionary names) =>
        Built.GetValue(index, _ => new Lazy<ScriptCatalogue>(() => Build(source, index, names))).Value;

    public static ScriptCatalogue Build(IByteSource source, ArchiveIndex index, NameDictionary? names = null, CancellationToken cancellationToken = default)
    {
        names ??= NameDictionary.Empty;
        ScriptArchiveLayout layout = ScriptArchiveLayout.Read(source, index, cancellationToken);
        var decoder = new EntryDecoder(source);
        var data = new List<long>();
        var graphs = new List<long>();
        var labels = new Dictionary<long, string>();
        int unreadable = 0;
        foreach (ArchiveEntry entry in index.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Kind == FileKind.Psin)
            {
                // The block directory is at the start, so the first chunk tells.
                if (!HasScriptDataBlock(decoder.DecodeChunk(entry.Chunks[0])))
                {
                    continue;
                }

                data.Add(entry.Offset);
                try
                {
                    using var bytes = new MemoryStream();
                    decoder.CopyTo(entry, bytes, cancellationToken);
                    if (PsinFile.Read(bytes.ToArray()).Document is { } document && ScriptDataTree.TryRead(document) is { } tree)
                    {
                        labels[entry.Offset] = ScriptDataSummary.Title(tree, names);
                    }
                }
                catch (InvalidDataException)
                {
                    unreadable++;
                }
            }
            else if (entry.Kind is FileKind.Unknown or FileKind.ZlibStream && entry.DecodedSize > 0x40 && !entry.Chunks[0].Stored
                && ScriptObjectGraph.LooksLikeGraph(decoder.DecodeChunk(entry.Chunks[0])))
            {
                graphs.Add(entry.Offset);
                labels[entry.Offset] = "object_graph";
            }
        }

        var protectedEntries = new List<ArchiveEntry>(layout.ProtectedFiles.Count);
        for (int i = 0; i < layout.ProtectedFiles.Count; i++)
        {
            protectedEntries.Add(ProtectedEntry(layout.ProtectedFiles[i], i + 1));
        }

        return new ScriptCatalogue(layout, data, graphs, protectedEntries, labels, unreadable);
    }

    /// <summary>A protected file as an entry: its bytes as stored, in one piece.</summary>
    public static ArchiveEntry ProtectedEntry(ProtectedFile file, int number) =>
        new($"{file.Offset:X10}", FileKind.Unknown, ImmutableArray.Create(new EntryChunk(file.Offset, (int)file.Length, (int)file.Length, Stored: true)),
            ProtectedLabel(number), ContentKind.ProtectedScript);

    /// <summary>
    /// The script entries for search, by their labels (the scan lists them by offset): every
    /// script-data tree, the object graph and the protected files.
    /// </summary>
    public SearchSegment SearchSegment(string archivePath)
    {
        var builder = new SearchSegmentBuilder(SearchKind.Entry, Path.GetFullPath(archivePath), capacity: _labels.Count + ProtectedEntries.Count);
        foreach (long offset in DataEntries)
        {
            Add(offset, FileKind.Psin, ContentKind.ScriptData);
        }

        foreach (long offset in GraphEntries)
        {
            Add(offset, FileKind.Unknown, ContentKind.ScriptObjectGraph);
        }

        foreach (ArchiveEntry entry in ProtectedEntries)
        {
            Add(entry.Offset, FileKind.Unknown, ContentKind.ProtectedScript);
        }

        return builder.Build();

        void Add(long offset, FileKind kind, ContentKind content)
        {
            string label = LabelOf(offset) ?? ProtectedEntries.FirstOrDefault(e => e.Offset == offset)?.Label ?? $"{offset:X10}";
            builder.Add(label, offset, Search.SearchSegment.PackEntry(kind, content, EntryCategory.Scripts), Joaat.HashName(label));
        }
    }

    /// <summary>The search segment of a script archive's catalogue; none if the archive cannot be read now (closed meanwhile).</summary>
    public static SearchSegment[] SearchSegments(IByteSource source, ArchiveIndex index, NameDictionary names, string archivePath)
    {
        try
        {
            var withWords = new NameDictionary(names);
            ScriptNames.AddTo(withWords);
            return [For(source, index, withWords).SearchSegment(archivePath)];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Whether a PSIN file's block directory has a script-data root record.</summary>
    public static bool HasScriptDataBlock(ReadOnlySpan<byte> psinStart)
    {
        if (psinStart.Length < 16 || !psinStart.StartsWith("PSIN"u8))
        {
            return false;
        }

        // Rows of u32 type, u32 size, 8 filler bytes from +8, ended by eight 0x70 bytes.
        for (int at = 8; at + 16 <= psinStart.Length; at += 16)
        {
            if (psinStart.Slice(at, 8).IndexOfAnyExcept((byte)0x70) < 0)
            {
                return false;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(psinStart[at..]) == ScriptDataTree.RootStruct)
            {
                return true;
            }
        }

        return false;
    }
}
