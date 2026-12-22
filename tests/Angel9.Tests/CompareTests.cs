using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Formats.Compare;

namespace Angel9.Tests;

/// <summary>Comparing two versions of a game: fingerprints, matching entries, snapshots.</summary>
public sealed class CompareTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-compare-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static byte[] Xml(string name, string body) => Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?>\n<Item name=\"{name}\">\n  {body}\n</Item>\n");

    private string Game(string name, params (string Path, byte[] Bytes)[] files)
    {
        string folder = Path.Combine(_directory, name);
        foreach ((string path, byte[] bytes) in files)
        {
            string full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        return folder;
    }

    private static byte[] Archive(params byte[][] payloads) => TestData.BuildArchive(payloads).Bytes;

    private static readonly byte[] Big = TestData.Compressible(150_000, seed: 3); // three streams

    private static GameDiff Compare(IGameVersion a, IGameVersion b, bool trustDates = false) =>
        GameComparer.Compare(a, b, new CompareOptions(TrustDates: trustDates));

    [Fact]
    public void XxHash64_matches_the_reference_values()
    {
        Assert.Equal(0xEF46DB3751D8E999UL, XxHash64.Hash([]));
        Assert.Equal(0x44BC2CF5AD770999UL, XxHash64.Hash("abc"u8));
        Assert.Equal(0xFBCEA83C8A378BF1UL, XxHash64.Hash("Nobody inspects the spammish repetition"u8));
    }

    [Fact]
    public void Fingerprints_follow_content_not_place()
    {
        byte[] a = Archive(Xml("alpha", "1"), Big);
        byte[] b = Archive(TestData.Random(5000, seed: 9), Xml("alpha", "1"), Big); // the same two, further on
        byte[] c = Archive(Xml("alpha", "2"), Big[..^1]);

        VersionEntry[] Read(byte[] bytes, string name)
        {
            using var game = new GameFolderVersion(Game(name, ("x.rpf", bytes)), cache: null);
            return [.. game.Read(game.Files[0], FingerprintOptions.Default, null, default).Entries];
        }

        VersionEntry[] first = Read(a, "a"), moved = Read(b, "b"), other = Read(c, "c");
        Assert.Equal(first.Select(e => e.Fingerprint), moved.Skip(1).Select(e => e.Fingerprint));
        Assert.NotEqual(first[0].Offset, moved[1].Offset);
        Assert.NotEqual(first[0].Fingerprint, other[0].Fingerprint);
        Assert.NotEqual(first[1].Fingerprint, other[1].Fingerprint);
        Assert.Equal("alpha", first[0].Label);
    }

    [Fact]
    public void A_game_against_itself_is_identical()
    {
        string folder = Game("same", ("levels.rpf", Archive(Xml("alpha", "1"), Big)), ("pack/x/data.rpf", Archive(Xml("beta", "2"))));
        using var a = new GameFolderVersion(folder, cache: null);
        using var b = new GameFolderVersion(folder, cache: null);

        GameDiff diff = Compare(a, b);

        Assert.True(diff.Identical);
        Assert.Equal(["levels.rpf", "pack/x/data.rpf"], diff.Files.Select(f => f.RelativePath));
        Assert.Equal(3, diff.EntriesSame);
    }

    [Fact]
    public void Archives_and_entries_added_removed_changed_and_moved_are_told_apart()
    {
        string old = Game(
            "old",
            ("levels.rpf", Archive(Xml("alpha", "kept"), Xml("beta", "first"), Xml("gamma", "dropped"), Big)),
            ("same.rpf", Archive(Xml("same", "1"))),
            ("gone.rpf", Archive(Xml("gone", "1"))));
        string @new = Game(
            "new",
            ("levels.rpf", Archive(Xml("delta", "new one"), Xml("alpha", "kept"), Xml("beta", "second, longer"), Big)),
            ("same.rpf", Archive(Xml("same", "1"))),
            ("pack/added.rpf", Archive(Xml("added", "1"))));
        using var before = new GameFolderVersion(old, cache: null);
        using var after = new GameFolderVersion(@new, cache: null);

        GameDiff diff = Compare(before, after);

        Assert.False(diff.Identical);
        Dictionary<string, FileDiff> files = diff.Files.ToDictionary(f => f.RelativePath);
        Assert.Equal(DiffStatus.Removed, files["gone.rpf"].Status);
        Assert.Equal(DiffStatus.Added, files["pack/added.rpf"].Status);
        Assert.Equal(DiffStatus.Same, files["same.rpf"].Status);
        FileDiff levels = files["levels.rpf"];
        Assert.Equal(DiffStatus.Changed, levels.Status);
        Assert.Equal((2, 1, 1, 1), (levels.Same, levels.Changed, levels.Added, levels.Removed)); // alpha and Big moved; beta changed
        EntryDiff changed = levels.Entries.Single(e => e.Status == DiffStatus.Changed);
        Assert.Equal("beta.xml", changed.Name);
        Assert.True(changed.NewSize > changed.OldSize);
        Assert.Equal("delta.xml", levels.Entries.Single(e => e.Status == DiffStatus.Added).Name);
        Assert.Equal("gamma.xml", levels.Entries.Single(e => e.Status == DiffStatus.Removed).Name);
        Assert.Equal((1, 1, 1), (diff.FilesChanged, diff.FilesAdded, diff.FilesRemoved));
    }

    [Fact]
    public void A_snapshot_compares_like_the_folder_it_was_taken_of()
    {
        string old = Game("old", ("levels.rpf", Archive(Xml("alpha", "1"), Xml("beta", "1"))));
        string @new = Game("new", ("levels.rpf", Archive(Xml("alpha", "1"), Xml("beta", "22"))));
        string path = Path.Combine(_directory, "snaps", "old" + VersionSnapshot.Extension);
        using (var folder = new GameFolderVersion(old, cache: null))
        {
            VersionSnapshot.Save(folder, path, FingerprintOptions.Default);
        }

        Assert.True(VersionSnapshot.IsSnapshot(path));
        using VersionSnapshot snapshot = VersionSnapshot.Open(path);
        using var before = new GameFolderVersion(old, cache: null);
        using var after = new GameFolderVersion(@new, cache: null);
        Assert.Equal(Path.GetFullPath(old), snapshot.Source);

        Assert.True(Compare(snapshot, before).Identical);
        GameDiff fromSnapshot = Compare(snapshot, after);
        GameDiff fromFolder = Compare(before, after);
        Assert.Equal(fromFolder.Files.Single().Entries, fromSnapshot.Files.Single().Entries);
        Assert.Equal("beta.xml", Assert.Single(fromSnapshot.Files.Single().Entries).Name);
        Assert.Throws<InvalidDataException>(() => VersionSnapshot.Open(Path.Combine(old, "levels.rpf")));
    }

    [Fact]
    public void Trusting_dates_skips_files_of_the_same_size_and_date()
    {
        byte[] bytes = Archive(Xml("alpha", "1"));
        string a = Game("a", ("levels.rpf", bytes)), b = Game("b", ("levels.rpf", bytes));
        File.SetLastWriteTimeUtc(Path.Combine(b, "levels.rpf"), File.GetLastWriteTimeUtc(Path.Combine(a, "levels.rpf")));
        using var before = new GameFolderVersion(a, cache: null);
        using var after = new GameFolderVersion(b, cache: null);

        FileDiff skipped = Compare(before, after, trustDates: true).Files.Single();
        Assert.True(skipped.SkippedByDate);
        Assert.Equal(DiffStatus.Same, skipped.Status);
        Assert.False(Compare(before, after).Files.Single().SkippedByDate);
    }

    [Fact]
    public void Pool_textures_compare_by_name_and_content()
    {
        byte[] Pool(int size) => TextureTestData.BuildPool([
            new TextureTestData.PoolTexture(TextureTestData.SolidBlocks("road_d", 8, 8, 1, 0xAA), Page: 16),
            new TextureTestData.PoolTexture(TextureTestData.SolidBlocks("road_n", size, size, 1, 0xBB), Page: 32)]);
        using var before = new GameFolderVersion(Game("a", ("data/ttdb/maps.ttpf", Pool(8))), cache: null);
        using var after = new GameFolderVersion(Game("b", ("data/ttdb/maps.ttpf", Pool(16))), cache: null);
        using var again = new GameFolderVersion(Game("c", ("data/ttdb/maps.ttpf", Pool(8))), cache: null);

        Assert.True(Compare(before, again).Identical);
        FileDiff pool = Compare(before, after).Files.Single();
        Assert.True(pool.IsPool);
        Assert.Equal(DiffStatus.Changed, pool.Status);
        EntryDiff changed = pool.Entries.Single();
        Assert.Equal("Pool texture", changed.Type);
        Assert.NotEmpty(changed.Name);
    }

    [Fact]
    public void A_damaged_archive_is_reported_not_thrown()
    {
        using var before = new GameFolderVersion(Game("a", ("bad.ttpf", "RDS5 but nothing more"u8.ToArray())), cache: null);
        using var after = new GameFolderVersion(Game("b", ("bad.ttpf", "RDS5 but nothing more"u8.ToArray())), cache: null);

        FileDiff file = Compare(before, after).Files.Single();
        Assert.Equal(DiffStatus.Unreadable, file.Status);
        Assert.NotNull(file.Problem);
    }
}
