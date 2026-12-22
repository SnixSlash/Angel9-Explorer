using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Tests;

public sealed class EntryReadingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static (SyntheticArchive Archive, MemoryByteSource Source, ArchiveIndex Index) Build()
    {
        SyntheticArchive archive = TestData.BuildArchive(
            TestData.Compressible(200_000, seed: 1),
            TestData.Random(500, seed: 2),
            TestData.Compressible(70_000, seed: 3));
        var source = new MemoryByteSource(archive.Bytes);
        return (archive, source, CarvingScanner.Scan(source));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(65_500, 100)]       // straddles the first chunk boundary
    [InlineData(65_536, 65_536)]    // exactly the second chunk
    [InlineData(1_000, 190_000)]    // most of the entry
    [InlineData(199_990, 100)]      // runs off the end
    [InlineData(200_000, 10)]       // starts at the end
    public void Entry_source_reads_any_range(int offset, int count)
    {
        (SyntheticArchive archive, MemoryByteSource source, ArchiveIndex index) = Build();
        byte[] payload = archive.Members[0].Payload;
        var entrySource = new EntryByteSource(source, index.Entries[0]);

        byte[] buffer = new byte[count];
        int read = entrySource.Read(offset, buffer);

        int expected = Math.Clamp(payload.Length - offset, 0, count);
        Assert.Equal(payload.Length, entrySource.Length);
        Assert.Equal(expected, read);
        Assert.Equal(payload.AsSpan(Math.Min(offset, payload.Length), expected), buffer.AsSpan(0, read));
    }

    [Fact]
    public void Entry_source_reads_backwards_and_forwards()
    {
        (SyntheticArchive archive, MemoryByteSource source, ArchiveIndex index) = Build();
        byte[] payload = archive.Members[0].Payload;
        var entrySource = new EntryByteSource(source, index.Entries[0]);
        byte[] buffer = new byte[64];

        foreach (int offset in new[] { 150_000, 10, 70_000, 199_000, 0, 131_072 })
        {
            int read = entrySource.Read(offset, buffer);
            Assert.Equal(payload.AsSpan(offset, read), buffer.AsSpan(0, read));
        }
    }

    [Fact]
    public void Extract_writes_each_entry_under_its_name()
    {
        (SyntheticArchive archive, MemoryByteSource source, ArchiveIndex index) = Build();

        ExtractSummary summary = EntryExtractor.Extract(source, index.Entries, _directory);

        Assert.Equal(new ExtractSummary(3, 0, 0, false, []), summary with { Errors = [] });
        Assert.Empty(summary.Errors);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(archive.Members[i].Payload, File.ReadAllBytes(Path.Combine(_directory, index.Entries[i].Name)));
        }

        Assert.Empty(Directory.GetFiles(_directory, "*.partial"));
    }

    [Fact]
    public void Extract_skips_existing_files_unless_told_to_overwrite()
    {
        (SyntheticArchive archive, MemoryByteSource source, ArchiveIndex index) = Build();
        string existing = Path.Combine(_directory, index.Entries[1].Name);
        File.WriteAllText(existing, "mine");

        ExtractSummary kept = EntryExtractor.Extract(source, index.Entries, _directory);

        Assert.Equal((2, 1, 0), (kept.Extracted, kept.Skipped, kept.Failed));
        Assert.Equal("mine", File.ReadAllText(existing));

        ExtractSummary replaced = EntryExtractor.Extract(source, index.Entries, _directory, overwrite: true);

        Assert.Equal((3, 0, 0), (replaced.Extracted, replaced.Skipped, replaced.Failed));
        Assert.Equal(archive.Members[1].Payload, File.ReadAllBytes(existing));
    }

    [Fact]
    public void Extract_reports_a_damaged_entry_and_carries_on()
    {
        (SyntheticArchive archive, _, ArchiveIndex index) = Build();
        byte[] damaged = (byte[])archive.Bytes.Clone();
        EntryChunk victim = index.Entries[1].Chunks[0];
        damaged[victim.Offset + victim.StoredSize - 1] ^= 0xFF; // break the checksum

        ExtractSummary summary = EntryExtractor.Extract(new MemoryByteSource(damaged), index.Entries, _directory);

        Assert.Equal((2, 0, 1, false), (summary.Extracted, summary.Skipped, summary.Failed, summary.Cancelled));
        Assert.Contains(index.Entries[1].Name, Assert.Single(summary.Errors));
        Assert.False(File.Exists(Path.Combine(_directory, index.Entries[1].Name)));
        Assert.Empty(Directory.GetFiles(_directory, "*.partial"));
    }

    [Fact]
    public void Extract_stops_when_cancelled()
    {
        (_, MemoryByteSource source, ArchiveIndex index) = Build();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ExtractSummary summary = EntryExtractor.Extract(source, index.Entries, _directory, cancellationToken: cancellation.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(0, summary.Extracted);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void Extract_keeps_folders_from_entry_names()
    {
        (SyntheticArchive archive, MemoryByteSource source, ArchiveIndex index) = Build();
        var renamed = new ArchiveEntry("models/vehicles/adder.bin", index.Entries[1].Kind, index.Entries[1].Chunks);

        EntryExtractor.Extract(source, [renamed], _directory);

        Assert.Equal(
            archive.Members[1].Payload,
            File.ReadAllBytes(Path.Combine(_directory, "models", "vehicles", "adder.bin")));
    }

    [Theory]
    [InlineData("a/b.txt", "a|b.txt")]
    [InlineData("a\\b.txt", "a|b.txt")]
    [InlineData("../../evil.txt", "evil.txt")]
    [InlineData("/abs/olute", "abs|olute")]
    [InlineData("C:\\Windows\\x", "C_|Windows|x")]
    [InlineData("a/./b/../c", "a|b|c")]
    [InlineData("trailing. /dots...", "trailing|dots")]
    [InlineData("bad<>:\"|?*name", "bad_______name")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("com1.tar.gz", "_com1.tar.gz")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("", "_")]
    [InlineData("..", "_")]
    public void SafePath_keeps_results_inside_the_root(string entryName, string expectedSegments)
    {
        string expected = Path.Combine([_directory, .. expectedSegments.Split('|')]);

        Assert.Equal(expected, SafePath.Combine(_directory, entryName));
    }

    [Fact]
    public void SafePath_replaces_control_characters_and_long_names()
    {
        Assert.Equal("a_b", SafePath.SanitizeSegment("a\tb"));
        Assert.Equal(180, SafePath.SanitizeSegment(new string('x', 500)).Length);
    }
}
