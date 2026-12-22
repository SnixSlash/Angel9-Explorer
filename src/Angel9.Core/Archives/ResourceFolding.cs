using System.Collections.Immutable;

namespace Angel9.Core.Archives;

/// <summary>
/// Joins each resource's blocks into one entry. Carving finds every block of a resource as a
/// zlib stream of its own; in real archives the blocks of one resource follow each other with
/// at most 15 bytes of padding, while the next item starts at least 16 bytes later. On the real
/// archives checked, this rule gave the block count the resource's page map asks for in over
/// 99% of resources; the rest have blocks missing (download holes), or in a handful of cases one
/// extra stream.
/// </summary>
public static class ResourceFolding
{
    /// <summary>Largest gap between one block's end and the next block's start.</summary>
    public const int MaxBlockGap = 15;

    /// <summary>
    /// Returns the entries with the streams that follow a resource closely added to it. Other
    /// entries are kept as they are. Folding a folded list changes nothing.
    /// </summary>
    /// <param name="entries">In offset order, as a scan gives them.</param>
    public static IReadOnlyList<ArchiveEntry> Fold(IReadOnlyList<ArchiveEntry> entries)
    {
        var result = new List<ArchiveEntry>(entries.Count);
        ArchiveEntry? current = null;
        ImmutableArray<EntryChunk>.Builder? joined = null;
        long end = 0;
        foreach (ArchiveEntry entry in entries)
        {
            long gap = entry.Offset - end;
            if (current is { Kind: FileKind.Resource } && gap is >= 0 and <= MaxBlockGap)
            {
                if (joined is null)
                {
                    joined = ImmutableArray.CreateBuilder<EntryChunk>(current.Chunks.Length + entry.Chunks.Length);
                    joined.AddRange(current.Chunks);
                }

                joined.AddRange(entry.Chunks);
            }
            else
            {
                Flush();
                current = entry;
            }

            end = entry.Chunks[^1].Offset + entry.Chunks[^1].StoredSize;
        }

        Flush();
        return result;

        void Flush()
        {
            if (current is null)
            {
                return;
            }

            result.Add(joined is null
                ? current
                : new ArchiveEntry(current.Name, current.Kind, joined.ToImmutable(), current.Label, current.Content));
            joined = null;
        }
    }
}
