using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Naming;

namespace Angel9.Tests;

public class ContentNamerTests
{
    private static readonly ContentNamer Namer = new();

    private static string? Suggest(string text, FileKind kind = FileKind.Xml) => Namer.Suggest(Encoding.UTF8.GetBytes(text), kind);

    [Theory]
    [InlineData("<?xml version=\"1.0\"?>\n<CMapData fileName=\"x64/levels/city/downtown_01.ymap\">", "downtown_01")]
    [InlineData("<?xml version=\"1.0\"?>\n<Item name=\"Police Car\" />", "police_car")]
    [InlineData("<?xml version=\"1.0\"?>\n<Item name=\"5F3A9C21\"><x/></Item>", "item")]
    [InlineData("<?xml version=\"1.0\"?>\n<CVehicleModelInfo__InitDataList>", "vehicles")]
    [InlineData("<?xml version=\"1.0\"?>\n<!-- generated -->\n<CScenarioInfoManager>", "scenario_info_manager")]
    [InlineData("<?xml version=\"1.0\"?>\n<CWaterHTTPDataSet>", "water_http_data_set")]
    [InlineData("<?xml version=\"1.0\"?>\n<a>", null)]
    public void Names_xml_from_attributes_or_the_root(string xml, string? expected) =>
        Assert.Equal(expected, Suggest(xml));

    [Fact]
    public void Names_text_by_its_first_line()
    {
        Assert.Equal("vehicle_layouts_v2", Suggest("Vehicle Layouts v2\nmore text", FileKind.Unknown));
        Assert.Null(Suggest("ab\n", FileKind.Unknown));
        Assert.Null(Namer.Suggest([0x00, 0x01, 0x02, (byte)'a', (byte)'b', (byte)'c'], FileKind.Unknown));
    }

    [Fact]
    public void Names_texture_dictionaries_by_their_textures()
    {
        (byte[] shared, _) = TextureTestData.BuildDictionary(
            [TextureTestData.Gradient("adder_paint_diffuse", 8, 8, 1), TextureTestData.Gradient("adder_paint_normal", 8, 8, 1)]);
        (byte[] single, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("rim_chrome", 8, 8, 1)]);
        (byte[] unrelated, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("abc", 8, 8, 1), TextureTestData.Gradient("xyz", 8, 8, 1)]);
        (byte[] keyed, _) = TextureTestData.BuildDictionary([TextureTestData.SolidBlocks(null, 8, 8, 1, key: 0x1234)]);

        Assert.Equal("adder_paint", Namer.Suggest(shared, FileKind.Resource));
        Assert.Equal("rim_chrome", Namer.Suggest(single, FileKind.Resource));
        Assert.Null(Namer.Suggest(unrelated, FileKind.Resource)); // no shared name; the type says what it is
        Assert.Null(Namer.Suggest(keyed, FileKind.Resource));
        Assert.Equal(ContentKind.TextureDictionary, Namer.Describe(shared, FileKind.Resource).Content);
    }

    [Fact]
    public void Other_resources_and_cut_off_dictionaries_get_no_name()
    {
        (byte[] system, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("abc_paint", 8, 8, 1)]);

        Assert.Null(Namer.Suggest(system[..0x60], FileKind.Resource)); // tables lie past the decoded start
        Assert.Null(Namer.Suggest(new byte[64], FileKind.Resource));

        // Still known to be a texture dictionary, from its header; other data is "other" unless it was cut short.
        Assert.Equal(ContentKind.TextureDictionary, Namer.Describe(system[..0x60], FileKind.Resource).Content);
        Assert.Equal(ContentKind.Other, Namer.Describe(new byte[64], FileKind.Resource).Content);
        Assert.Equal(ContentKind.NotChecked, Namer.Describe(new byte[Namer.HeadLength], FileKind.Resource).Content);
        Assert.Equal(ContentKind.Text, Namer.Describe("Hello there\nsecond line"u8, FileKind.Unknown).Content);
    }

    [Theory]
    [InlineData("Hello World", "hello_world")]
    [InlineData("a/b\\c.d-e", "a_b_c_d_e")]
    [InlineData("__x__", null)]
    [InlineData("ÄÖÜ!!", null)]
    public void Sanitizes_labels(string name, string? expected) => Assert.Equal(expected, ContentNamer.Sanitize(name));

    [Fact]
    public void Long_labels_are_cut_at_a_word()
    {
        string label = ContentNamer.Sanitize(string.Join('_', Enumerable.Repeat("segment", 20)))!;

        Assert.True(label.Length <= ContentNamer.MaxLabelLength);
        Assert.EndsWith("segment", label);
    }
}

public sealed class LabelledScanTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-labels-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static byte[] Xml(string root) => Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?>\n<{root}>\n</{root}>\n");

    [Fact]
    public void The_scanner_labels_entries_and_leaves_others_alone()
    {
        SyntheticArchive archive = TestData.BuildArchive(Xml("CVehicleColors"), TestData.Random(500, seed: 1), Xml("CHandlingDataMgr"));

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), namer: new ContentNamer());

        Assert.Equal(["vehicle_colors", null, "handling"], index.Entries.Select(e => e.Label));
        ArchiveEntry first = index.Entries[0];
        Assert.Equal("vehicle_colors.xml", first.DisplayName);
        Assert.Equal($"vehicle_colors_{first.Name}", first.FileName);
        Assert.Equal(index.Entries[1].Name, index.Entries[1].DisplayName);
    }

    [Fact]
    public void Labels_in_multi_chunk_entries_come_from_the_first_chunk()
    {
        byte[] big = [.. Xml("CTimeCycleMods"), .. TestData.Compressible(200_000, seed: 2)];
        SyntheticArchive archive = TestData.BuildArchive(big);

        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), namer: new ContentNamer());

        ArchiveEntry entry = Assert.Single(index.Entries);
        Assert.Equal(4, entry.Chunks.Length);
        Assert.Equal("time_cycle", entry.Label);
    }

    [Fact]
    public void Filter_and_sort_use_the_label()
    {
        SyntheticArchive archive = TestData.BuildArchive(Xml("CZebraList"), Xml("CAlphaList"));
        ArchiveIndex index = CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), namer: new ContentNamer());
        ArchiveEntry[] items = [.. index.Entries];

        EntrySorter.Sort(items, e => e, EntrySortColumn.Name);

        Assert.Equal(["alpha_list.xml", "zebra_list.xml"], items.Select(e => e.DisplayName));
        Assert.Single(index.Entries, EntryQuery.Parse("zebra").Matches);
        Assert.Equal(2, index.Entries.Count(EntryQuery.Parse(index.Entries[0].Name[..6]).Matches));
    }

    [Fact]
    public void Extraction_uses_the_readable_file_name()
    {
        SyntheticArchive archive = TestData.BuildArchive(Xml("CGameDataMgr"));
        var source = new MemoryByteSource(archive.Bytes);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());

        EntryExtractor.Extract(source, index.Entries, _directory);

        Assert.True(File.Exists(Path.Combine(_directory, index.Entries[0].FileName)));
        Assert.StartsWith("game_data_", index.Entries[0].FileName);
    }

    [Fact]
    public void Labels_are_cached_and_a_new_namer_version_rescans()
    {
        string path = Path.Combine(_directory, "a.rpf");
        File.WriteAllBytes(path, TestData.BuildArchive(Xml("CVehicleColors")).Bytes);
        var cache = new ScanCache(Path.Combine(_directory, "cache"));
        using var source = new FileByteSource(path);

        ArchiveIndexer.Load(source, cache, namer: new ContentNamer());
        IndexResult cached = ArchiveIndexer.Load(source, cache, namer: new ContentNamer());
        IndexResult otherVersion = ArchiveIndexer.Load(source, cache, namer: new VersionTwo());
        IndexResult unlabelled = ArchiveIndexer.Load(source, cache);

        Assert.True(cached.FromCache);
        Assert.Equal("vehicle_colors", cached.Index.Entries[0].Label);
        Assert.False(otherVersion.FromCache);
        Assert.Equal("renamed", otherVersion.Index.Entries[0].Label);
        Assert.False(unlabelled.FromCache);
        Assert.Null(unlabelled.Index.Entries[0].Label);
    }

    private sealed class VersionTwo : IEntryNamer
    {
        public int HeadLength => 16;

        public int Version => 99;

        public EntryHint Describe(ReadOnlySpan<byte> head, FileKind kind) => new("renamed", ContentKind.Other);
    }
}
