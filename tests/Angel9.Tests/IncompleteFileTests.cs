using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Angel9.Core;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>What the first real files showed: unfinished downloads, byte order marks, look-alike resources.</summary>
public sealed class IncompleteFileTests
{
    [Fact]
    public void Xml_with_a_byte_order_mark_is_xml()
    {
        Assert.Equal(FileKind.Xml, FileSignature.Detect("﻿<?xml version=\"1.0\"?>"u8));
        Assert.Equal(FileKind.Xml, FileSignature.Detect("<?xml version=\"1.0\"?>"u8));

        // Named from the root element, not the declaration line.
        string? label = new ContentNamer().Suggest("﻿<?xml version=\"1.0\"?>\r\n<CDataFileMgr__ContentDef>\r\n</CDataFileMgr__ContentDef>"u8, FileKind.Xml);
        Assert.NotNull(label);
        Assert.Contains("content_def", label);
        Assert.DoesNotContain("xml_version", label);
    }

    [Theory]
    [InlineData("story.rpf", FileKind.Archive, true)]
    [InlineData("maps.TTPF", FileKind.TexturePool, true)]
    [InlineData("notes.bin", FileKind.Unknown, false)]
    public void A_file_starting_with_zeros_takes_its_kind_from_its_name(string name, FileKind kind, bool missing)
    {
        ProbeResult probe = FileProbe.Probe(name, 1 << 20, new byte[16]);
        Assert.Equal(kind, probe.Kind);
        Assert.Equal(missing, probe.HeaderMissing);
        Assert.Null(probe.Header);
        Assert.False(FileProbe.Probe("real.rpf", 1 << 20, "9FPR"u8).HeaderMissing);
    }

    private static readonly TextureTestData.PoolTexture[] PoolTextures =
    [
        new(TextureTestData.Gradient("a", 64, 64, 1), Page: 16),
        new(TextureTestData.Gradient("b", 128, 128, 1), Page: 32),
    ];

    [Fact]
    public void A_pool_cut_short_still_shows_what_it_has_and_says_why_the_rest_is_missing()
    {
        byte[] whole = TextureTestData.BuildPool(PoolTextures);
        TexturePool full = TexturePool.Open(new MemoryByteSource(whole));
        long secondStart = full.Chunks.First(c => c.VirtualOffset >= 32 * 4096).FileOffset;

        TexturePool pool = TexturePool.Open(new MemoryByteSource(whole[..(int)secondStart]));

        Assert.Contains(pool.Notes, n => n.Contains("looks incomplete", StringComparison.Ordinal));
        Assert.Equal(PoolTextures[0].Texture.Levels[0], TextureExport.DecodeRgba(pool, pool.Textures[0], 0, TilingRules.Default));
        string why = Assert.Throws<InvalidDataException>(() => TextureExport.DecodeRgba(pool, pool.Textures[1], 0, TilingRules.Default)).Message;
        Assert.Contains("has not been downloaded", why);
    }

    [Fact]
    public void A_pool_whose_header_is_zeros_says_so()
    {
        byte[] pool = TextureTestData.BuildPool(PoolTextures);
        Array.Clear(pool, 0, 256);
        string why = Assert.Throws<InvalidDataException>(() => TexturePool.Open(new MemoryByteSource(pool))).Message;
        Assert.Contains("header is all zeros", why);
    }

    [Fact]
    public void A_root_like_a_texture_dictionary_with_a_nonsense_first_record_is_not_one()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 16, 16, 1)]);
        var data = new ResourceData(system, graphics);
        Assert.True(TextureDictionary.LooksLikeDictionary(data));

        int record = data.Pointer(data.Pointer(0x30, 8), TextureDictionary.RecordSize);
        system[record + 0x3F] = 0; // no such format
        Assert.False(TextureDictionary.LooksLikeDictionary(new ResourceData(system, graphics)));
        system[record + 0x3F] = (byte)TextureTestData.Rgba8;
        BinaryPrimitives.WriteUInt16LittleEndian(system.AsSpan(record + 0x38), 0); // zero width
        Assert.False(TextureDictionary.LooksLikeDictionary(new ResourceData(system, graphics)));
    }

    [Fact]
    public void A_model_label_comes_from_name_text_when_the_name_pointer_lies_past_the_first_block()
    {
        SyntheticDrawable drawable = new("s09_w16_003_hd.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        byte[] system = ModelTestData.Drawable(drawable).System;
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(0xA8), 0x50FF_FFF0); // as if the name were in a later block

        Assert.Equal("s09_w16_003_hd", new ContentNamer().Suggest(system, FileKind.Resource));
    }

    [Fact]
    public void Metadata_blocks_can_sit_in_the_graphics_part()
    {
        byte[] system = MetaTestData.Resource();
        var plain = new ResourceData(system, []);
        string expected = Angel9.Formats.Metadata.MetaXmlWriter.Write(Angel9.Formats.Metadata.MetaResource.TryRead(plain)!, MetaTestData.Names()).Text;

        // Move every block's data into a graphics part and point at it there.
        int count = plain.U16(0x4C), table = plain.Pointer(0x38, count * 16);
        var graphics = new MemoryStream();
        for (int i = 0; i < count; i++)
        {
            int row = table + (i * 16), size = (int)plain.U32(row + 4);
            ulong pointer = plain.U64(row + 8);
            if (size == 0 || pointer == 0)
            {
                continue;
            }

            long at = graphics.Length;
            graphics.Write(system.AsSpan(plain.SystemOffset(pointer, size), size));
            graphics.Write(new byte[16 - (graphics.Length % 16)]);
            BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(row + 8), 0x6000_0000UL + (ulong)at);
        }

        var moved = new ResourceData(system, graphics.ToArray());
        Assert.Equal(expected, Angel9.Formats.Metadata.MetaXmlWriter.Write(Angel9.Formats.Metadata.MetaResource.TryRead(moved)!, MetaTestData.Names()).Text);
    }

    [Fact]
    public void A_block_inside_a_resource_that_starts_like_a_root_is_folded_into_it()
    {
        // Seen in real files: blocks inside a resource that begin like a root, and small resources
        // (metadata, bounds) at 16-byte boundaries rather than 4 KiB + 16.
        Angel9.Core.Archives.ArchiveEntry[] carved =
        [
            new("a", FileKind.Resource, [new(0x36720F010, 0x8E36, 65536)]),
            new("b", FileKind.Resource, [new(0x367217E50, 0x100, 4096)]), // 10 bytes after the block before
            new("c", FileKind.Resource, [new(0x367217F60, 0x80, 512)]),   // 16 bytes after: a resource of its own
        ];

        IReadOnlyList<Angel9.Core.Archives.ArchiveEntry> folded = Angel9.Core.Archives.ResourceFolding.Fold(carved);

        Assert.Equal(["a", "c"], folded.Select(e => e.Name));
        Assert.Equal(2, folded[0].Chunks.Length);
        Assert.All(folded, e => Assert.True(ResourceAssembler.LooksLikeRoot(e)));
        Assert.False(ResourceAssembler.LooksLikeRoot(new("d", FileKind.Unknown, [new(0x2010, 10, 10)])));
    }

    [Fact]
    public void The_bounds_note_says_how_far_meshes_reach_outside()
    {
        SyntheticDrawable slightly = new("slightly", [ModelTestData.One(ModelTestData.Triangle())]) { Bounds = (new(-4, 0, -1), new(4, 4.5f, 3)) };
        SyntheticDrawable wildly = new("wildly", [ModelTestData.One(ModelTestData.Triangle())]) { Bounds = (Vector3.Zero, new Vector3(1, 1, 1)) };

        string small = Assert.Single(Notes(slightly), n => n.Contains("outside the bounds", StringComparison.Ordinal));
        string large = Assert.Single(Notes(wildly), n => n.Contains("outside the bounds", StringComparison.Ordinal));

        Assert.EndsWith("of its size.", small);
        Assert.Contains("decoded wrongly", large);
    }

    private static IReadOnlyList<string> Notes(SyntheticDrawable drawable)
    {
        (byte[] system, byte[] graphics) = ModelTestData.Drawable(drawable);
        ModelResource resource = ModelResource.TryRead(new ResourceData(system, graphics))!;
        return resource.Decode(resource.Drawables[0], 0, Angel9.Core.Naming.NameDictionary.Empty, TilingRules.Default, 1 << 16).Notes;
    }
}
