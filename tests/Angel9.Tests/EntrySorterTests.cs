using System.Diagnostics;
using Angel9.Core;
using Angel9.Core.Archives;

namespace Angel9.Tests;

public class EntrySorterTests
{
    private static ArchiveEntry Entry(string name, FileKind kind, long offset, int stored, int decoded, int chunks = 1) =>
        new(name, kind, [.. Enumerable.Range(0, chunks).Select(i => new EntryChunk(offset + (i * 16L), i == chunks - 1 ? stored - (i * 16) : 16, i == 0 ? decoded : 0))]);

    private static readonly ArchiveEntry[] Sample =
    [
        Entry("b.xml", FileKind.Xml, offset: 0x300, stored: 50, decoded: 400),
        Entry("A.bin", FileKind.Unknown, offset: 0x100, stored: 90, decoded: 100, chunks: 3),
        Entry("c.rsc", FileKind.Resource, offset: 0x200, stored: 50, decoded: 400, chunks: 2),
        Entry("a.awc", FileKind.Audio, offset: 0x400, stored: 10, decoded: 10),
    ];

    private static string[] Sorted(EntrySortColumn column, bool descending = false)
    {
        ArchiveEntry[] items = [.. Sample];
        EntrySorter.Sort(items, entry => entry, column, descending);
        return [.. items.Select(entry => entry.Name)];
    }

    [Fact]
    public void Name_sorts_ignoring_case() =>
        Assert.Equal(["a.awc", "A.bin", "b.xml", "c.rsc"], Sorted(EntrySortColumn.Name));

    [Fact]
    public void Kind_sorts_by_display_name() =>
        // "Audio (AWC)", "Resource", "Unknown", "XML"
        Assert.Equal(["a.awc", "c.rsc", "A.bin", "b.xml"], Sorted(EntrySortColumn.Kind));

    [Fact]
    public void Size_ties_are_broken_by_offset() =>
        Assert.Equal(["a.awc", "A.bin", "c.rsc", "b.xml"], Sorted(EntrySortColumn.Size));

    [Fact]
    public void Stored_size_sorts() =>
        Assert.Equal(["a.awc", "c.rsc", "b.xml", "A.bin"], Sorted(EntrySortColumn.Stored));

    [Fact]
    public void Offset_sorts() =>
        Assert.Equal(["A.bin", "c.rsc", "b.xml", "a.awc"], Sorted(EntrySortColumn.Offset));

    [Fact]
    public void Chunks_sorts() =>
        Assert.Equal(["b.xml", "a.awc", "c.rsc", "A.bin"], Sorted(EntrySortColumn.Chunks));

    [Fact]
    public void Descending_is_the_exact_reverse()
    {
        foreach (EntrySortColumn column in Enum.GetValues<EntrySortColumn>())
        {
            Assert.Equal(Sorted(column).Reverse(), Sorted(column, descending: true));
        }
    }

    [Fact]
    public void Sorts_wrapped_items_by_their_entry()
    {
        (int Id, ArchiveEntry Entry)[] rows = [.. Sample.Select((entry, i) => (i, entry))];

        EntrySorter.Sort(rows, row => row.Entry, EntrySortColumn.Offset);

        Assert.Equal([1, 2, 0, 3], rows.Select(row => row.Id));
    }

    [Fact]
    public void Equal_names_are_ordered_by_case_then_offset()
    {
        ArchiveEntry[] items = [Entry("x", FileKind.Xml, 0x20, 1, 1), Entry("X", FileKind.Xml, 0x10, 1, 1), Entry("x", FileKind.Xml, 0x10, 1, 1)];

        EntrySorter.Sort(items, entry => entry, EntrySortColumn.Name);

        Assert.Equal([("X", 0x10L), ("x", 0x10L), ("x", 0x20L)], items.Select(entry => (entry.Name, entry.Offset)));
    }

    [Fact]
    public void Many_entries_sort_quickly()
    {
        // Carved names are offsets, so a shuffled set exercises every column at realistic scale.
        var random = new Random(5);
        ArchiveEntry[] items =
        [
            .. Enumerable.Range(0, 300_000).Select(i =>
            {
                long offset = random.NextInt64(0, 1L << 36) & ~15L;
                var kind = (FileKind)random.Next(10);
                return new ArchiveEntry(CarvingScanner.DefaultName(offset, kind), kind, [new EntryChunk(offset, random.Next(16, 4096), random.Next(0, 1 << 20))]);
            }),
        ];

        foreach (EntrySortColumn column in Enum.GetValues<EntrySortColumn>())
        {
            var stopwatch = Stopwatch.StartNew();
            EntrySorter.Sort(items, entry => entry, column, descending: column == EntrySortColumn.Size);
            stopwatch.Stop();

            // Generous, so a slow machine does not fail it; a quadratic sort would.
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"{column} took {stopwatch.Elapsed}");
            for (int i = 1; i < items.Length; i++)
            {
                long previous = Key(items[i - 1], column);
                long current = Key(items[i], column);
                if (column == EntrySortColumn.Size)
                {
                    Assert.True(previous >= current);
                }
                else if (column != EntrySortColumn.Name && column != EntrySortColumn.Kind)
                {
                    Assert.True(previous <= current);
                }
            }
        }

        static long Key(ArchiveEntry entry, EntrySortColumn column) => column switch
        {
            EntrySortColumn.Size => entry.DecodedSize,
            EntrySortColumn.Stored => entry.StoredSize,
            EntrySortColumn.Chunks => entry.Chunks.Length,
            _ => entry.Offset,
        };
    }
}
