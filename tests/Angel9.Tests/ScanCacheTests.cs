using System.Collections.Immutable;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Tests;

public sealed class ScanCacheTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-cache-tests-").FullName;

    private string CacheDirectory => Path.Combine(_directory, "cache");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteArchive(string name = "test.rpf", int seed = 1)
    {
        SyntheticArchive archive = TestData.BuildArchive(
            TestData.Compressible(150_000, seed),
            TestData.ResourceLike(3_000, seed + 1),
            TestData.Random(700, seed + 2),
            []);
        string path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, archive.Bytes);
        return path;
    }

    /// <summary>The identity of a file on disk, as the indexer takes it.</summary>
    private static ArchiveIdentity Id(string path)
    {
        using var source = new FileByteSource(path);
        return ArchiveIdentity.Of(source, FileStamp.Of(path));
    }

    /// <summary>An identity for an archive that is not on disk: each name its own.</summary>
    private static ArchiveIdentity Fake(string name, long length = 1) =>
        new(new FileStamp(length, DateTime.UnixEpoch), (ulong)name.GetHashCode(StringComparison.Ordinal) * 2654435761UL);

    private static void AssertSameEntries(ArchiveIndex expected, ArchiveIndex actual)
    {
        Assert.Equal(expected.Source, actual.Source);
        Assert.Equal(expected.IsComplete, actual.IsComplete);
        Assert.Equal(expected.Entries.Count, actual.Entries.Count);
        for (int i = 0; i < expected.Entries.Count; i++)
        {
            Assert.Equal(expected.Entries[i].Name, actual.Entries[i].Name);
            Assert.Equal(expected.Entries[i].Kind, actual.Entries[i].Kind);
            Assert.Equal(expected.Entries[i].Chunks, actual.Entries[i].Chunks);
            Assert.Equal(expected.Entries[i].Label, actual.Entries[i].Label);
            Assert.Equal(expected.Entries[i].Content, actual.Entries[i].Content);
        }
    }

    [Fact]
    public void Saved_index_loads_back_unchanged()
    {
        string path = WriteArchive();
        ArchiveIndex scanned;
        using (var source = new FileByteSource(path))
        {
            scanned = CarvingScanner.Scan(source);
        }

        var cache = new ScanCache(CacheDirectory);
        FileStamp stamp = FileStamp.Of(path);
        DateTime before = DateTime.UtcNow;

        Assert.True(cache.TrySave(Id(path), path, CarveOptions.Default, scanned));
        CachedIndex? loaded = cache.TryLoad(Id(path), CarveOptions.Default);

        Assert.NotNull(loaded);
        AssertSameEntries(scanned, loaded.Index);
        Assert.InRange(loaded.ScannedAtUtc, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(1, cache.Measure().Count);
    }

    [Fact]
    public void Real_names_and_large_offsets_round_trip()
    {
        ArchiveEntry[] entries =
        [
            new("x64/data/vehicles.meta", FileKind.Xml, [new EntryChunk(0x1_2345_6780, 100, 65_536), new EntryChunk(0x1_2345_67F0, 50, 10)]),
            new(CarvingScanner.DefaultName(0x20, FileKind.Unknown), FileKind.Unknown, [new EntryChunk(0x20, 8, 0)]),
            new("ünïcødé/名前.bin", FileKind.Resource, [new EntryChunk(0xFF_FFFF_FFF0, int.MaxValue, int.MaxValue)]),
        ];
        var index = new ArchiveIndex(entries, IndexSource.Carved, IsComplete: true);
        var cache = new ScanCache(CacheDirectory);
        var stamp = new FileStamp(123, new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc));

        Assert.True(cache.TrySave(Fake("archive.rpf"), "archive.rpf", CarveOptions.Default, index));

        AssertSameEntries(index, cache.TryLoad(Fake("archive.rpf"), CarveOptions.Default)!.Index);
    }

    [Fact]
    public void A_different_size_time_content_or_option_is_a_miss()
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        ArchiveIdentity id = Id(path);
        FileStamp stamp = id.Stamp;
        var index = new ArchiveIndex([], IndexSource.Carved, IsComplete: true);
        cache.TrySave(id, path, CarveOptions.Default, index);

        Assert.NotNull(cache.TryLoad(id, CarveOptions.Default));
        Assert.Null(cache.TryLoad(id with { Stamp = stamp with { Length = stamp.Length + 1 } }, CarveOptions.Default));
        Assert.Null(cache.TryLoad(id with { Stamp = stamp with { LastWriteTimeUtc = stamp.LastWriteTimeUtc.AddTicks(1) } }, CarveOptions.Default));
        Assert.Null(cache.TryLoad(id with { Fingerprint = id.Fingerprint + 1 }, CarveOptions.Default));
        Assert.Null(cache.TryLoad(id, CarveOptions.Default with { Alignment = 32 }));
        Assert.Null(cache.TryLoad(id, CarveOptions.Default with { ChunkSize = 1024 }));
        Assert.Null(cache.TryLoad(id, CarveOptions.Default with { MaxStreamDecodedSize = 1024 }));
        Assert.Null(cache.TryLoad(id, CarveOptions.Default, namerVersion: 3));

        // A stale entry is left alone; it is replaced by the next save.
        Assert.Equal(1, cache.Measure().Count);
    }

    [Fact]
    public void The_fingerprint_samples_the_start_middle_and_end()
    {
        Assert.Equal([0L, 8192, 16384], ArchiveIdentity.SampleOffsets(20_480));
        Assert.Equal([0L], ArchiveIdentity.SampleOffsets(100));
        Assert.Empty(ArchiveIdentity.SampleOffsets(0));

        // A byte changed in the middle block changes it; one between the blocks does not (size and time guard that).
        byte[] data = new byte[1 << 20];
        new Random(5).NextBytes(data);
        ulong original = ArchiveIdentity.FingerprintOf(new MemorySource(data));
        data[(1 << 19) + 10] ^= 1;
        Assert.NotEqual(original, ArchiveIdentity.FingerprintOf(new MemorySource(data)));
        data[(1 << 19) + 10] ^= 1;
        data[100_000] ^= 1;
        Assert.Equal(original, ArchiveIdentity.FingerprintOf(new MemorySource(data)));
    }

    private sealed class MemorySource(byte[] data) : IByteSource
    {
        public long Length => data.Length;

        public int Read(long offset, Span<byte> destination)
        {
            int count = (int)Math.Min(destination.Length, Math.Max(0, data.Length - offset));
            data.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }
    }

    [Fact]
    public void A_moved_or_copied_archive_keeps_its_scan()
    {
        string path = WriteArchive(Path.Combine("old", "game", "levels.rpf"));
        var cache = new ScanCache(CacheDirectory);
        using (var source = new FileByteSource(path))
        {
            Assert.False(ArchiveIndexer.Load(source, cache).FromCache);
        }

        // Moved to another folder (the time stays, as a move or copy keeps it), and copied under another name.
        string moved = Path.Combine(_directory, "moved", "game", "levels.rpf");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(path, moved);
        string copy = Path.Combine(_directory, "copy.rpf");
        File.Copy(moved, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(moved));
        foreach (string where in new[] { moved, copy })
        {
            using var source = new FileByteSource(where);
            IndexResult result = ArchiveIndexer.Load(source, cache);
            Assert.True(result.FromCache, where);
            Assert.Equal(4, result.Index.Entries.Count);
        }

        Assert.Equal(1, cache.Measure().Count);
    }

    /// <summary>A cache file as Edge9 and Angel9 wrote it until 2026-12 (format 4, keyed by the archive's path).</summary>
    private static void WritePathKeyed(string cacheDirectory, string archive, FileStamp stamp, ArchiveIndex index, DateTime scannedAt, int namerVersion = 0)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("R9IX"u8);
            writer.Write(4);
            writer.Write(CarvingScanner.Version);
            writer.Write(namerVersion);
            writer.Write(Path.GetFullPath(archive));
            writer.Write(stamp.Length);
            writer.Write(stamp.LastWriteTimeUtc.Ticks);
            writer.Write(CarveOptions.Default.Alignment);
            writer.Write(CarveOptions.Default.ChunkSize);
            writer.Write(CarveOptions.Default.MaxStreamDecodedSize);
            writer.Write(scannedAt.Ticks);
            writer.Write((byte)index.Source);
            writer.Write(index.Entries.Count);
            foreach (ArchiveEntry entry in index.Entries)
            {
                writer.Write((byte)entry.Kind);
                writer.Write((byte)1); // has a name
                writer.Write((byte)entry.Content);
                writer.Write(entry.Name);
                writer.Write7BitEncodedInt(entry.Chunks.Length);
                long previous = 0;
                foreach (EntryChunk chunk in entry.Chunks)
                {
                    writer.Write7BitEncodedInt64(chunk.Offset - previous);
                    writer.Write7BitEncodedInt(chunk.StoredSize);
                    writer.Write7BitEncodedInt(chunk.DecodedSize);
                    previous = chunk.Offset;
                }
            }
        }

        uint checksum = Angel9.Core.Compression.Adler32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        stream.Write(BitConverter.GetBytes(checksum));
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllBytes(Path.Combine(cacheDirectory, Guid.NewGuid().ToString("N")[..32] + ".rpf9idx"), stream.ToArray());
    }

    [Fact]
    public void Scans_saved_by_path_before_are_taken_over_in_place_or_after_a_move()
    {
        var index = new ArchiveIndex([new ArchiveEntry("x64/levels.meta", FileKind.Xml, [new EntryChunk(16, 10, 20)])], IndexSource.Carved, IsComplete: true);
        DateTime scannedAt = new(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc);

        // Where it was scanned, still there.
        string here = WriteArchive("here.rpf");
        WritePathKeyed(CacheDirectory, here, FileStamp.Of(here), index, scannedAt);

        // The same archive scanned before in a folder it has left: a redundant copy, deleted once the archive is taken over.
        WritePathKeyed(CacheDirectory, Path.Combine(_directory, "before the move", "here.rpf"), FileStamp.Of(here), index, scannedAt);

        // Scanned in a folder the game has since left, under the same file name.
        string moved = WriteArchive(Path.Combine("new place", "levels.rpf"), seed: 2);
        WritePathKeyed(CacheDirectory, Path.Combine(_directory, "old place", "levels.rpf"), FileStamp.Of(moved), index, scannedAt);

        // Same size and time but another name, or another scanner's labels: not taken.
        string other = WriteArchive("other.rpf", seed: 2);
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(moved));
        string stale = WriteArchive("stale.rpf", seed: 3);
        WritePathKeyed(CacheDirectory, stale, FileStamp.Of(stale), index, scannedAt, namerVersion: 99);
        Assert.Equal(4, new ScanCache(CacheDirectory).Measure().Count);

        var cache = new ScanCache(CacheDirectory);
        Assert.Null(cache.TryLoad(Id(other), CarveOptions.Default, archivePath: other));
        foreach (string path in new[] { here, moved })
        {
            CachedIndex taken = cache.TryLoad(Id(path), CarveOptions.Default, archivePath: path)!;
            Assert.Equal(scannedAt, taken.ScannedAtUtc); // when it was really scanned
            AssertSameEntries(index, taken.Index);
        }

        Assert.Null(cache.TryLoad(Id(stale), CarveOptions.Default, archivePath: stale));

        // Rewritten under their identities: found again without a path, and the old files are gone.
        var again = new ScanCache(CacheDirectory);
        Assert.NotNull(again.TryLoad(Id(here), CarveOptions.Default));
        Assert.NotNull(again.TryLoad(Id(moved), CarveOptions.Default));
        Assert.Equal(3, again.Measure().Count); // two taken over (one file each), the copy from the old folder gone, the stale one left for trimming
    }

    [Fact]
    public void Incomplete_index_is_not_saved()
    {
        var cache = new ScanCache(CacheDirectory);
        var index = new ArchiveIndex([], IndexSource.Carved, IsComplete: false);

        Assert.False(cache.TrySave(Fake("a.rpf"), "a.rpf", CarveOptions.Default, index));
        Assert.Equal(0, cache.Measure().Count);
    }

    [Theory]
    [InlineData(0)]      // magic
    [InlineData(40)]     // somewhere in the header
    [InlineData(-10)]    // in the entries
    [InlineData(-1)]     // checksum
    public void Damaged_file_is_a_miss_and_is_deleted(int position)
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        FileStamp stamp = FileStamp.Of(path);
        using (var source = new FileByteSource(path))
        {
            cache.TrySave(Id(path), path, CarveOptions.Default, CarvingScanner.Scan(source));
        }

        string file = Directory.GetFiles(CacheDirectory).Single();
        byte[] data = File.ReadAllBytes(file);
        data[position < 0 ? data.Length + position : position] ^= 0x5A;
        File.WriteAllBytes(file, data);

        Assert.Null(cache.TryLoad(Id(path), CarveOptions.Default));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Truncated_file_is_a_miss()
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        FileStamp stamp = FileStamp.Of(path);
        cache.TrySave(Id(path), path, CarveOptions.Default, new ArchiveIndex([], IndexSource.Carved, IsComplete: true));
        string file = Directory.GetFiles(CacheDirectory).Single();
        File.WriteAllBytes(file, File.ReadAllBytes(file)[..3]);

        Assert.Null(cache.TryLoad(Id(path), CarveOptions.Default));
    }

    [Fact]
    public void Trimming_removes_the_least_recently_used_first()
    {
        var index = new ArchiveIndex(
            [.. Enumerable.Range(0, 200).Select(i => new ArchiveEntry($"name{i}", FileKind.Xml, [new EntryChunk(i * 64L, 10, 20)]))],
            IndexSource.Carved,
            IsComplete: true);
        var stamp = new FileStamp(1, DateTime.UnixEpoch);
        var unbounded = new ScanCache(CacheDirectory);
        unbounded.TrySave(Fake("old.rpf"), "old.rpf", CarveOptions.Default, index);
        long oneFile = unbounded.Measure().Bytes;
        unbounded.TrySave(Fake("used.rpf"), "used.rpf", CarveOptions.Default, index);
        foreach (string file in Directory.GetFiles(CacheDirectory))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        }

        unbounded.TryLoad(Fake("used.rpf"), CarveOptions.Default); // marks it as recently used

        var bounded = new ScanCache(CacheDirectory, maxBytes: (oneFile * 2) + (oneFile / 2));
        bounded.TrySave(Fake("new.rpf"), "new.rpf", CarveOptions.Default, index);

        Assert.Null(bounded.TryLoad(Fake("old.rpf"), CarveOptions.Default));
        Assert.NotNull(bounded.TryLoad(Fake("used.rpf"), CarveOptions.Default));
        Assert.NotNull(bounded.TryLoad(Fake("new.rpf"), CarveOptions.Default));
    }

    [Fact]
    public void Clear_and_remove_delete_entries()
    {
        var cache = new ScanCache(CacheDirectory);
        var stamp = new FileStamp(1, DateTime.UnixEpoch);
        var index = new ArchiveIndex([], IndexSource.Carved, IsComplete: true);
        cache.TrySave(Fake("a.rpf"), "a.rpf", CarveOptions.Default, index);
        cache.TrySave(Fake("b.rpf"), "b.rpf", CarveOptions.Default, index);
        cache.TrySave(Fake("c.rpf"), "c.rpf", CarveOptions.Default, index);

        cache.Remove(Fake("a.rpf"));
        Assert.Null(cache.TryLoad(Fake("a.rpf"), CarveOptions.Default));
        Assert.Equal(2, cache.Measure().Count);
        Assert.Equal(2, cache.Clear());
        Assert.Equal((0, 0L), cache.Measure());
    }

    [Fact]
    public void Missing_cache_folder_is_empty_not_an_error()
    {
        var cache = new ScanCache(Path.Combine(_directory, "does-not-exist"));

        Assert.Null(cache.TryLoad(Fake("a.rpf"), CarveOptions.Default));
        Assert.Equal((0, 0L), cache.Measure());
        Assert.Equal(0, cache.Clear());
    }

    [Fact]
    public void Indexer_scans_once_then_uses_the_cache()
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        using var source = new FileByteSource(path);

        IndexResult first = ArchiveIndexer.Load(source, cache);
        IndexResult second = ArchiveIndexer.Load(source, cache);

        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Equal(4, second.Index.Entries.Count);
        AssertSameEntries(first.Index, second.Index);
    }

    [Fact]
    public void Indexer_rescans_when_asked_or_when_the_file_changed()
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        using (var source = new FileByteSource(path))
        {
            ArchiveIndexer.Load(source, cache);
            Assert.False(ArchiveIndexer.Load(source, cache, rescan: true).FromCache);
            Assert.True(ArchiveIndexer.Load(source, cache).FromCache);
        }

        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        using (var source = new FileByteSource(path))
        {
            Assert.False(ArchiveIndexer.Load(source, cache).FromCache);
            Assert.True(ArchiveIndexer.Load(source, cache).FromCache);
        }

        // Same name, different content and size.
        File.WriteAllBytes(path, TestData.BuildArchive(TestData.Compressible(100, seed: 9)).Bytes);
        using (var source = new FileByteSource(path))
        {
            IndexResult result = ArchiveIndexer.Load(source, cache);
            Assert.False(result.FromCache);
            Assert.Single(result.Index.Entries);
        }
    }

    [Fact]
    public void Indexer_does_not_cache_a_stopped_scan()
    {
        string path = WriteArchive();
        var cache = new ScanCache(CacheDirectory);
        using var source = new FileByteSource(path);

        IndexResult stopped = ArchiveIndexer.Load(source, cache, cancellationToken: new CancellationToken(canceled: true));

        Assert.False(stopped.Index.IsComplete);
        Assert.Equal(0, cache.Measure().Count);
        Assert.False(ArchiveIndexer.Load(source, cache).FromCache);
    }

    [Fact]
    public void Indexer_without_a_cache_always_scans()
    {
        string path = WriteArchive();
        using var source = new FileByteSource(path);

        Assert.False(ArchiveIndexer.Load(source, cache: null).FromCache);
        Assert.False(ArchiveIndexer.Load(source, cache: null).FromCache);
    }

    [Fact]
    public void Default_folder_is_outside_the_repository()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.StartsWith(Path.Combine(local, "Angel9"), ScanCache.DefaultDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Default_names_are_rebuilt_not_stored()
    {
        // A million carved entries should cost a few bytes each, not a name each.
        ArchiveEntry[] entries =
            [.. Enumerable.Range(0, 10_000).Select(i => new ArchiveEntry(
                CarvingScanner.DefaultName(i * 32L, FileKind.Unknown), FileKind.Unknown, [new EntryChunk(i * 32L, 12, 4)]))];
        var cache = new ScanCache(CacheDirectory);
        cache.TrySave(Fake("a.rpf"), "a.rpf", CarveOptions.Default, new ArchiveIndex(entries, IndexSource.Carved, true));

        Assert.InRange(cache.Measure().Bytes, 1, 10_000 * 10);
        Assert.Equal(
            entries.Select(e => e.Name),
            cache.TryLoad(Fake("a.rpf"), CarveOptions.Default)!.Index.Entries.Select(e => e.Name));
    }

    [Fact]
    public void Entry_chunks_survive_as_immutable_arrays()
    {
        ImmutableArray<EntryChunk> chunks = [new EntryChunk(16, 10, 65_536), new EntryChunk(32, 10, 5)];
        var cache = new ScanCache(CacheDirectory);
        var stamp = new FileStamp(1, DateTime.UnixEpoch);
        cache.TrySave(Fake("a.rpf"), "a.rpf", CarveOptions.Default, new ArchiveIndex([new ArchiveEntry("x", FileKind.Xml, chunks)], IndexSource.Carved, true));

        ArchiveEntry loaded = cache.TryLoad(Fake("a.rpf"), CarveOptions.Default)!.Index.Entries[0];

        Assert.Equal(16, loaded.Offset);
        Assert.Equal(65_541, loaded.DecodedSize);
        Assert.Equal(26, loaded.StoredSize);
    }
}
