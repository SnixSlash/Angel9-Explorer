namespace Angel9.Core.Archives;

public enum EntrySortColumn
{
    Name,
    Kind,
    Size,
    Stored,
    Offset,
    Chunks,
}

/// <summary>
/// Orders entries by one column. Sort keys are computed once per entry and sorted as plain
/// structs, which keeps a million entries well under a second. Ties are broken by offset,
/// so the result never depends on the order the entries came in.
/// </summary>
public static class EntrySorter
{
    // Types sort by the name the user sees ("Drawable", "XML"), not by their enum values.
    private static readonly int[,] TypeRanks = BuildTypeRanks();

    /// <summary>Sorts <paramref name="items"/> in place by the entry each one holds.</summary>
    public static void Sort<T>(T[] items, Func<T, ArchiveEntry> entryOf, EntrySortColumn column, bool descending = false)
    {
        if (column == EntrySortColumn.Name)
        {
            var names = new NameKey[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                ArchiveEntry entry = entryOf(items[i]);
                names[i] = new NameKey(entry.DisplayName, entry.Offset);
            }

            Array.Sort(names, items);
        }
        else
        {
            var keys = new NumberKey[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                ArchiveEntry entry = entryOf(items[i]);
                long primary = column switch
                {
                    EntrySortColumn.Kind => TypeRanks[(int)entry.Kind, (int)entry.Content],
                    EntrySortColumn.Size => entry.DecodedSize,
                    EntrySortColumn.Stored => entry.StoredSize,
                    EntrySortColumn.Chunks => entry.Chunks.Length,
                    _ => entry.Offset,
                };
                keys[i] = new NumberKey(primary, entry.Offset);
            }

            Array.Sort(keys, items);
        }

        if (descending)
        {
            Array.Reverse(items);
        }
    }

    private static int[,] BuildTypeRanks()
    {
        FileKind[] kinds = Enum.GetValues<FileKind>();
        ContentKind[] contents = Enum.GetValues<ContentKind>();
        // Pairs shown with the same name share a rank, so they sort together.
        string[] names = [.. kinds.SelectMany(kind => contents.Select(content => ContentKindExtensions.TypeName(kind, content)))
            .Distinct().Order(StringComparer.OrdinalIgnoreCase)];
        int[,] ranks = new int[kinds.Max(kind => (int)kind) + 1, contents.Max(content => (int)content) + 1];
        foreach (FileKind kind in kinds)
        {
            foreach (ContentKind content in contents)
            {
                ranks[(int)kind, (int)content] = Array.IndexOf(names, ContentKindExtensions.TypeName(kind, content));
            }
        }

        return ranks;
    }

    private readonly record struct NumberKey(long Primary, long Offset) : IComparable<NumberKey>
    {
        public int CompareTo(NumberKey other)
        {
            int result = Primary.CompareTo(other.Primary);
            return result != 0 ? result : Offset.CompareTo(other.Offset);
        }
    }

    private readonly record struct NameKey(string Name, long Offset) : IComparable<NameKey>
    {
        public int CompareTo(NameKey other)
        {
            int result = string.Compare(Name, other.Name, StringComparison.OrdinalIgnoreCase);
            if (result == 0)
            {
                result = string.CompareOrdinal(Name, other.Name);
            }

            return result != 0 ? result : Offset.CompareTo(other.Offset);
        }
    }
}
