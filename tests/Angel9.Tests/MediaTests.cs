using System.Buffers.Binary;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Tests;

/// <summary>Audio (AWC) and video (Bink 2) kept in archives as they are, found by their headers.</summary>
public sealed class MediaTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-media-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>A Bink 2 file: the header the scanner reads, then filler frames.</summary>
    internal static byte[] Bink2(int length, int seed)
    {
        byte[] data = TestData.Random(length, seed);
        "KB2n"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)(length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 115);   // frames
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 4000); // largest frame
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 115);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), 1920);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), 1080);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), 30);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), 1);
        return data;
    }

    /// <summary>
    /// An AWC container: header, stream table (id, chunk count), chunk records (type, size,
    /// offset), then the chunks. Flags as seen in real files: first-chunk indices and a table of
    /// stream-count + 1 words.
    /// </summary>
    internal static byte[] Awc(params int[] chunkSizes)
    {
        const uint Flags = 0xFF21_0001;
        int streams = chunkSizes.Length;
        int headerLength = 16 + (streams * 2) + ((streams + 1) * 4) + (streams * 4) + (streams * 8);
        int total = headerLength + chunkSizes.Sum();
        byte[] data = TestData.Random(total, seed: streams);
        Span<byte> h = data;
        "ADAT"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)streams);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)headerLength);
        int at = 16;
        for (int i = 0; i < streams; i++, at += 2)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(h[at..], (ushort)i); // one chunk per stream
        }

        at += (streams + 1) * 4;
        for (int i = 0; i < streams; i++, at += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[at..], (uint)(0x1000 + i) | (1u << 29));
        }

        int offset = headerLength;
        for (int i = 0; i < streams; i++, at += 8)
        {
            ulong record = (0x55UL << 56) | ((ulong)(uint)chunkSizes[i] << 28) | (uint)offset;
            BinaryPrimitives.WriteUInt64LittleEndian(h[at..], record);
            offset += chunkSizes[i];
        }

        return data;
    }

    /// <summary>zlib members and stored media, each after 16 zero bytes, the media at 4 KiB boundaries.</summary>
    private static (byte[] Bytes, long Video, long Audio) BuildArchive(byte[] video, byte[] audio)
    {
        var stream = new MemoryStream();
        stream.Write(TestData.BuildArchive(TestData.Compressible(5_000, seed: 1)).Bytes);
        long video0 = Stored(stream, video);
        stream.Write(TestData.BuildArchive(TestData.Compressible(7_000, seed: 2)).Bytes[0x1000..]);
        long audio0 = Stored(stream, audio);
        stream.Write(TestData.BuildArchive(TestData.Compressible(3_000, seed: 3)).Bytes[0x1000..]);
        return (stream.ToArray(), video0, audio0);

        static long Stored(MemoryStream stream, byte[] data)
        {
            stream.Write(new byte[(int)((4096 - ((stream.Position + 16) % 4096)) % 4096) + 16]);
            long at = stream.Position;
            stream.Write(data);
            stream.Write(new byte[(int)((16 - (stream.Position % 16)) % 16)]);
            return at;
        }
    }

    [Fact]
    public void Headers_give_the_length_of_bink_and_awc()
    {
        byte[] video = Bink2(10_000, seed: 5);
        byte[] audio = Awc(3_000, 500, 7_000);
        var source = new MemoryByteSource(TestData.Concat(new byte[16], video, audio, new byte[100]));

        Assert.True(StoredMedia.TryMeasure(source, 16, out FileKind videoKind, out long videoLength));
        Assert.Equal((FileKind.Video, 10_000L), (videoKind, videoLength));
        Assert.True(StoredMedia.TryMeasure(source, 16 + video.Length, out FileKind audioKind, out long audioLength));
        Assert.Equal((FileKind.Audio, (long)audio.Length), (audioKind, audioLength));

        // Not media, or cut short.
        Assert.False(StoredMedia.TryMeasure(source, 0, out _, out _));
        Assert.False(StoredMedia.TryMeasure(new MemoryByteSource(video[..9_000]), 0, out _, out _));
        byte[] broken = Awc(100, 200);
        broken[12] ^= 8; // a header length that no longer matches the tables
        Assert.False(StoredMedia.TryMeasure(new MemoryByteSource(broken), 0, out _, out _));
    }

    [Fact]
    public void The_scanner_lists_stored_media_between_zlib_members()
    {
        byte[] video = Bink2(40_000, seed: 6);
        byte[] audio = Awc(20_000, 1_000);
        (byte[] bytes, long videoAt, long audioAt) = BuildArchive(video, audio);
        var source = new MemoryByteSource(bytes);

        ArchiveIndex index = CarvingScanner.Scan(source);

        Assert.Equal(5, index.Entries.Count);
        Assert.Equal([FileKind.Video, FileKind.Audio], [index.Entries[1].Kind, index.Entries[3].Kind]);
        ArchiveEntry videoEntry = index.Entries.Single(e => e.Kind == FileKind.Video);
        ArchiveEntry audioEntry = index.Entries.Single(e => e.Kind == FileKind.Audio);
        Assert.Equal((videoAt, (long)video.Length), (videoEntry.Offset, videoEntry.DecodedSize));
        Assert.Equal((audioAt, (long)audio.Length), (audioEntry.Offset, audioEntry.DecodedSize));
        Assert.All(videoEntry.Chunks, c => Assert.True(c.Stored));
        Assert.Equal(EntryCategory.AudioVideo, videoEntry.Category);
        Assert.Equal(".bk2", Path.GetExtension(videoEntry.FileName));
        Assert.Equal(".awc", Path.GetExtension(audioEntry.FileName));

        // Read back exactly, whole and at an offset.
        using (var copy = new MemoryStream())
        {
            new EntryDecoder(source).CopyTo(videoEntry, copy);
            Assert.Equal(video, copy.ToArray());
        }

        byte[] middle = new byte[100];
        Assert.Equal(100, new EntryByteSource(source, audioEntry).Read(10_000, middle));
        Assert.Equal(audio.AsSpan(10_000, 100).ToArray(), middle);
    }

    [Fact]
    public void Large_media_is_split_into_pieces_that_read_back_in_order()
    {
        int length = CarvingScanner.StoredPieceSize + 123_457;
        byte[] video = Bink2(length, seed: 7);
        (byte[] bytes, _, _) = BuildArchive(video, Awc(100));
        var source = new MemoryByteSource(bytes);

        ArchiveEntry entry = CarvingScanner.Scan(source).Entries.Single(e => e.Kind == FileKind.Video);

        Assert.Equal(2, entry.Chunks.Length);
        Assert.Equal(length, entry.DecodedSize);
        byte[] across = new byte[64];
        new EntryByteSource(source, entry).Read(CarvingScanner.StoredPieceSize - 32, across);
        Assert.Equal(video.AsSpan(CarvingScanner.StoredPieceSize - 32, 64).ToArray(), across);
    }

    [Fact]
    public void Stored_media_survives_the_scan_cache_and_extracts_whole()
    {
        byte[] video = Bink2(30_000, seed: 8);
        byte[] audio = Awc(9_000);
        (byte[] bytes, _, _) = BuildArchive(video, audio);
        string path = Path.Combine(_directory, "movies.rpf");
        File.WriteAllBytes(path, bytes);
        var cache = new ScanCache(Path.Combine(_directory, "cache"));
        using var source = new FileByteSource(path);

        IndexResult scanned = ArchiveIndexer.Load(source, cache);
        IndexResult cached = ArchiveIndexer.Load(source, cache);

        Assert.True(cached.FromCache);
        Assert.Equal(scanned.Index.Entries.Select(e => (e.Kind, e.Chunks.Length, e.Chunks.All(c => c.Stored))), cached.Index.Entries.Select(e => (e.Kind, e.Chunks.Length, e.Chunks.All(c => c.Stored))));
        ExtractSummary summary = EntryExtractor.Extract(source, cached.Index.Entries, Path.Combine(_directory, "out"));
        Assert.Equal(0, summary.Failed);
        ArchiveEntry videoEntry = cached.Index.Entries.Single(e => e.Kind == FileKind.Video);
        Assert.Equal(video, File.ReadAllBytes(Path.Combine(_directory, "out", videoEntry.FileName)));
    }
}
