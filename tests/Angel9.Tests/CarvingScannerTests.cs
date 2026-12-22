using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Tests;

public class CarvingScannerTests
{
    private static readonly byte[] Xml =
        TestData.Concat("<?xml version=\"1.0\"?>\n"u8.ToArray(), TestData.Compressible(5_000, seed: 1));

    private static SyntheticArchive BuildTypical() => TestData.BuildArchive(
        Xml,
        TestData.ResourceLike(200_000, seed: 2),        // 4 chunks
        TestData.Random(1_000, seed: 3),
        TestData.Compressible(64 * 1024 * 2, seed: 4),  // exactly 2 full chunks
        TestData.Compressible(300, seed: 5),
        []);

    [Fact]
    public void Finds_every_member_with_its_offset_chunks_and_size()
    {
        SyntheticArchive archive = BuildTypical();

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes));

        Assert.True(index.IsComplete);
        Assert.Equal(IndexSource.Carved, index.Source);
        Assert.Equal(archive.Members.Count, index.Entries.Count);
        for (int i = 0; i < archive.Members.Count; i++)
        {
            SyntheticMember member = archive.Members[i];
            ArchiveEntry entry = index.Entries[i];
            Assert.Equal(member.Offset, entry.Offset);
            Assert.Equal(member.Chunks, entry.Chunks.Length);
            Assert.Equal(member.Payload.Length, entry.DecodedSize);
        }
    }

    [Fact]
    public void Classifies_and_names_entries_from_their_decoded_content()
    {
        SyntheticArchive archive = BuildTypical();

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes));

        Assert.Equal(
            [FileKind.Xml, FileKind.Resource, FileKind.Unknown, FileKind.Unknown, FileKind.Unknown, FileKind.Unknown],
            index.Entries.Select(entry => entry.Kind));
        Assert.Equal($"{archive.Members[0].Offset:X10}.xml", index.Entries[0].Name);
        Assert.Equal($"{archive.Members[1].Offset:X10}.rsc", index.Entries[1].Name);
        Assert.Equal($"{archive.Members[2].Offset:X10}.bin", index.Entries[2].Name);
    }

    [Fact]
    public void Entries_decode_back_to_the_original_data()
    {
        SyntheticArchive archive = BuildTypical();
        var source = new MemoryByteSource(archive.Bytes);
        ArchiveIndex index = CarvingScanner.Scan(source);
        var decoder = new EntryDecoder(source);

        for (int i = 0; i < archive.Members.Count; i++)
        {
            using var decoded = new MemoryStream();
            decoder.CopyTo(index.Entries[i], decoded);
            Assert.Equal(archive.Members[i].Payload, decoded.ToArray());
        }
    }

    [Fact]
    public void Stored_size_covers_all_chunks_and_the_padding_between_them()
    {
        SyntheticArchive archive = TestData.BuildArchive(TestData.Compressible(150_000, seed: 6));

        ArchiveEntry entry = Assert.Single(CarvingScanner.Scan(new MemoryByteSource(archive.Bytes)).Entries);

        EntryChunk last = entry.Chunks[^1];
        Assert.Equal(3, entry.Chunks.Length);
        Assert.Equal(last.Offset + last.StoredSize - entry.Offset, entry.StoredSize);
        Assert.All(entry.Chunks, chunk => Assert.Equal(0, chunk.Offset % 16));
        Assert.Equal([65536, 65536, 150_000 - 131_072], entry.Chunks.Select(chunk => chunk.DecodedSize));
    }

    [Fact]
    public void Full_chunk_followed_by_non_zero_padding_ends_the_entry()
    {
        // Two full chunks that would normally be joined, but the gap between them is not zero.
        byte[] first = TestData.ZlibCompress(TestData.Compressible(65536, seed: 7));
        byte[] gap = new byte[(16 - first.Length % 16) % 16 + 16];
        gap[0] = 0xFF;
        byte[] second = TestData.ZlibCompress(TestData.Compressible(65536, seed: 8));

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(TestData.Concat(first, gap, second)));

        Assert.Equal(2, index.Entries.Count);
    }

    [Fact]
    public void Stream_off_the_alignment_grid_is_not_found()
    {
        byte[] stream = TestData.ZlibCompress(TestData.Compressible(1_000, seed: 9));
        byte[] source = TestData.Concat(new byte[8], stream, new byte[64]);

        Assert.Empty(CarvingScanner.Scan(new MemoryByteSource(source)).Entries);
        Assert.Single(CarvingScanner.Scan(new MemoryByteSource(source), new CarveOptions { Alignment = 8 }).Entries);
    }

    [Fact]
    public void Random_data_yields_nothing()
    {
        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(TestData.Random(2 << 20, seed: 10)));

        Assert.True(index.IsComplete);
        Assert.Empty(index.Entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    public void Tiny_sources_are_handled(int length)
    {
        Assert.Empty(CarvingScanner.Scan(new MemoryByteSource(new byte[length])).Entries);
    }

    [Fact]
    public void Stream_larger_than_the_limit_is_skipped()
    {
        byte[] big = TestData.ZlibCompress(new byte[500_000]);
        byte[] small = TestData.ZlibCompress(TestData.Compressible(100, seed: 11));
        byte[] source = TestData.Concat(big, new byte[(16 - big.Length % 16) % 16 + 16], small);

        ArchiveIndex index = CarvingScanner.Scan(
            new MemoryByteSource(source), new CarveOptions { MaxStreamDecodedSize = 100_000 });

        ArchiveEntry entry = Assert.Single(index.Entries);
        Assert.Equal(100, entry.DecodedSize);
    }

    [Fact]
    public void Cancelling_returns_what_was_found_so_far()
    {
        SyntheticArchive archive = BuildTypical();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), cancellationToken: cancellation.Token);

        Assert.False(index.IsComplete);
        Assert.Empty(index.Entries);
    }

    [Fact]
    public void Reports_progress_up_to_the_end()
    {
        SyntheticArchive archive = BuildTypical();
        var reports = new List<CarveProgress>();

        CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), progress: new SynchronousProgress(reports.Add));

        Assert.NotEmpty(reports);
        Assert.Equal(new CarveProgress(archive.Bytes.Length, archive.Bytes.Length, archive.Members.Count), reports[^1]);
        Assert.True(reports.Zip(reports.Skip(1)).All(pair => pair.First.Position <= pair.Second.Position));
    }

    private sealed class SynchronousProgress(Action<CarveProgress> report) : IProgress<CarveProgress>
    {
        public void Report(CarveProgress value) => report(value);
    }
}
