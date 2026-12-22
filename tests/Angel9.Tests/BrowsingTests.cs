using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>One entry per resource, and what each entry is: types, categories, filtering and sorting by them.</summary>
public sealed class BrowsingTests
{
    private static ArchiveEntry Entry(string name, FileKind kind, long offset, int stored, ContentKind content = ContentKind.NotChecked, string? label = null) =>
        new(name, kind, [new EntryChunk(offset, stored, stored * 4)], label, content);

    [Fact]
    public void A_resources_blocks_fold_into_its_first_entry()
    {
        // Big enough for several 64 KiB blocks in each part.
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary(
            [TextureTestData.Gradient("rock_diffuse", 256, 256, 1), TextureTestData.Gradient("rock_normal", 256, 256, 1)]);
        (byte[] other, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("moss", 8, 8, 1)]);
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive([(system, graphics), (other, [])]);
        var source = new MemoryByteSource(bytes);

        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());

        Assert.Equal(offsets, index.Entries.Select(e => e.Offset));
        ArchiveEntry first = index.Entries[0];
        Assert.Equal(TextureTestData.Blocks(system.Length) + TextureTestData.Blocks(graphics.Length), first.Chunks.Length);
        Assert.Equal(system.Length + graphics.Length, first.DecodedSize);
        Assert.Equal(ContentKind.TextureDictionary, first.Content);
        Assert.Equal("rock", first.Label);
        Assert.Equal("Texture dictionary", first.TypeName);
        Assert.Equal(EntryCategory.Textures, first.Category);

        // The folded entry still assembles, and its decoded bytes are both parts in order.
        ResourceData resource = ResourceAssembler.Assemble(source, index, first);
        Assert.Equal(system, resource.System.ToArray());
        Assert.Equal(graphics, resource.Graphics.ToArray());
        Assert.Empty(resource.Notes);
    }

    [Fact]
    public void A_second_look_names_models_whose_names_lie_past_the_first_block()
    {
        var crate = new SyntheticDrawable("prop_crate.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([ModelTestData.Drawable(crate)]);
        var source = new MemoryByteSource(bytes);
        var namer = new ContentNamer();
        ArchiveIndex index = CarvingScanner.Scan(source, namer: namer);
        ArchiveEntry scanned = Assert.Single(index.Entries);
        Assert.Equal("prop_crate", scanned.Label);

        // As if the first block had not reached the name, or had been too short to tell.
        var unnamed = new ArchiveEntry(scanned.Name, FileKind.Resource, scanned.Chunks, null, ContentKind.Drawable);
        var unchecked_ = new ArchiveEntry(scanned.Name, FileKind.Resource, scanned.Chunks, null, ContentKind.NotChecked);

        Assert.Equal(new EntryHint("prop_crate", ContentKind.Drawable), namer.Refine(source, index, unnamed, default));
        Assert.Equal(new EntryHint("prop_crate", ContentKind.Drawable), namer.Refine(source, index, unchecked_, default));
        Assert.Null(namer.Refine(source, index, scanned, default)); // already named
        Assert.Null(namer.Refine(source, index, new ArchiveEntry("x", FileKind.Xml, scanned.Chunks), default));
    }

    [Fact]
    public void Folding_joins_only_streams_that_follow_a_resource_closely()
    {
        ArchiveEntry[] carved =
        [
            Entry("xml", FileKind.Xml, 0x100, 0x40),
            Entry("close-after-xml", FileKind.Unknown, 0x140, 0x10),   // close, but not after a resource
            Entry("root", FileKind.Resource, 0x1010, 0x1F5, ContentKind.Drawable, "barrel"),
            Entry("block", FileKind.Unknown, 0x1210, 0x30),            // 11 bytes after the root's end
            Entry("block2", FileKind.Resource, 0x1240, 0x20),          // right after, starting like a root
            Entry("next", FileKind.Resource, 0x1270, 0x20),            // 16 bytes after: a new resource
        ];

        IReadOnlyList<ArchiveEntry> folded = ResourceFolding.Fold(carved);

        Assert.Equal(["xml", "close-after-xml", "root", "next"], folded.Select(e => e.Name));
        ArchiveEntry root = folded[2];
        Assert.Equal([0x1010L, 0x1210L, 0x1240L], root.Chunks.Select(c => c.Offset));
        Assert.Equal("barrel", root.Label);
        Assert.Equal(ContentKind.Drawable, root.Content);
        Assert.Equal(0x1260 - 0x1010, root.StoredSize);

        // Folding again changes nothing.
        Assert.Equal(folded.Select(e => (e.Name, e.Chunks.Length)), ResourceFolding.Fold(folded).Select(e => (e.Name, e.Chunks.Length)));
    }

    [Theory]
    [InlineData(FileKind.Resource, ContentKind.Drawable, EntryCategory.Models, "Drawable")]
    [InlineData(FileKind.Resource, ContentKind.Fragment, EntryCategory.Models, "Fragment")]
    [InlineData(FileKind.Resource, ContentKind.DrawableDictionary, EntryCategory.Models, "Drawable dictionary")]
    [InlineData(FileKind.Resource, ContentKind.TextureDictionary, EntryCategory.Textures, "Texture dictionary")]
    [InlineData(FileKind.Resource, ContentKind.Metadata, EntryCategory.Metadata, "Metadata (0DRP)")]
    [InlineData(FileKind.Resource, ContentKind.TextTable, EntryCategory.Text, "Text table")]
    [InlineData(FileKind.Resource, ContentKind.Other, EntryCategory.Resources, "Resource")]
    [InlineData(FileKind.Resource, ContentKind.NotChecked, EntryCategory.Resources, "Resource")]
    [InlineData(FileKind.Psin, ContentKind.Other, EntryCategory.Metadata, "Metadata (PSIN)")]
    [InlineData(FileKind.Xml, ContentKind.Other, EntryCategory.Text, "XML")]
    [InlineData(FileKind.Unknown, ContentKind.Text, EntryCategory.Text, "Text")]
    [InlineData(FileKind.Audio, ContentKind.Other, EntryCategory.AudioVideo, "Audio (AWC)")]
    [InlineData(FileKind.Unknown, ContentKind.Other, EntryCategory.Other, "Unknown")]
    public void Entries_have_a_type_and_a_category(FileKind kind, ContentKind content, EntryCategory category, string type)
    {
        ArchiveEntry entry = Entry("x", kind, 0x10, 0x10, content);
        Assert.Equal(category, entry.Category);
        Assert.Equal(type, entry.TypeName);
    }

    [Theory]
    [InlineData("type:models", "drawable fragment")]
    [InlineData("type:model", "drawable fragment")]
    [InlineData("type:textures", "textures")]
    [InlineData("type:text", "table xml")]
    [InlineData("type:text_table", "table")]
    [InlineData("type:drawable", "drawable")]
    [InlineData("type:resources", "bounds")]
    [InlineData("-type:models type:resources", "bounds")]
    [InlineData("kind:drawable", "drawable")]
    [InlineData("kind:resource", "drawable fragment textures table bounds")]
    public void The_filter_understands_types_and_categories(string query, string expected)
    {
        ArchiveEntry[] entries =
        [
            Entry("drawable", FileKind.Resource, 0x10, 1, ContentKind.Drawable),
            Entry("fragment", FileKind.Resource, 0x20, 1, ContentKind.Fragment),
            Entry("textures", FileKind.Resource, 0x30, 1, ContentKind.TextureDictionary),
            Entry("table", FileKind.Resource, 0x40, 1, ContentKind.TextTable),
            Entry("bounds", FileKind.Resource, 0x50, 1, ContentKind.Other),
            Entry("xml", FileKind.Xml, 0x60, 1, ContentKind.Other),
        ];

        EntryQuery parsed = EntryQuery.Parse(query);
        Assert.Equal(expected.Split(' '), entries.Where(parsed.Matches).Select(e => e.Name));
    }

    [Fact]
    public void Sorting_by_type_groups_entries_by_the_name_shown()
    {
        ArchiveEntry[] entries =
        [
            Entry("xml2", FileKind.Xml, 0x10, 1, ContentKind.Other),
            Entry("drawable", FileKind.Resource, 0x20, 1, ContentKind.Drawable),
            Entry("xml1", FileKind.Xml, 0x30, 1, ContentKind.NotChecked),
            Entry("bounds", FileKind.Resource, 0x40, 1, ContentKind.Other),
            Entry("xml3", FileKind.Xml, 0x50, 1, ContentKind.Other),
        ];

        EntrySorter.Sort(entries, e => e, EntrySortColumn.Kind);

        // Drawable < Resource < XML, and the XML entries stay together, in offset order.
        Assert.Equal(["drawable", "bounds", "xml2", "xml1", "xml3"], entries.Select(e => e.Name));
    }

    [Fact]
    public void The_texture_index_reads_only_resources_that_may_be_texture_dictionaries()
    {
        (byte[] dictionary, byte[] pixels) = TextureTestData.BuildDictionary([TextureTestData.Gradient("moss", 8, 8, 1)]);
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive([(dictionary, pixels), (dictionary, pixels)]);
        var source = new MemoryByteSource(bytes);
        ArchiveIndex scanned = CarvingScanner.Scan(source, namer: new ContentNamer());

        // Say the second is a model: the index must not look inside it.
        ArchiveIndex index = scanned with
        {
            Entries = [scanned.Entries[0], new ArchiveEntry(scanned.Entries[1].Name, FileKind.Resource, scanned.Entries[1].Chunks, null, ContentKind.Drawable)],
        };

        ArchiveTextureIndex textures = ArchiveTextureIndex.Build(source, index, "test");

        Assert.Equal(1, textures.DictionaryCount);
        Assert.Equal(offsets[0], index.Entries[0].Offset);
    }
}
