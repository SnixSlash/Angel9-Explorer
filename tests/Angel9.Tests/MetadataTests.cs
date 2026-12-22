using System.Buffers.Binary;
using System.Xml.Linq;
using Angel9.Core;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Tests;

public class PsinFileTests
{
    [Fact]
    public void Reads_sections_checksum_and_root()
    {
        PsinFile file = PsinFile.Read(MetaTestData.Psin());

        Assert.Equal(["PSIN", "LSCH", "LENM", "LSNS", "LGID", "LRSC", "CHKS"], file.Sections.Select(s => s.Tag));
        Assert.True(file.ChecksumMatches);
        Assert.Equal(0x01020304u, file.Platform);
        Assert.Empty(file.Notes);
        MetaDocument document = file.Document!;
        Assert.Equal(1, document.RootBlock);
        Assert.Equal(4, document.Blocks.Count);
        Assert.Equal([MetaTestData.Root, MetaTestData.Item, 0x21u, 0x10u], document.Blocks.Select(b => b.Type));
        Assert.Equal([80, 24, 16, 6], document.Blocks.Select(b => b.Data.Length));
        Assert.Equal(3, document.Structs.Count);
        Assert.Equal(12, document.Structs[MetaTestData.Root].Fields.Count);
        Assert.Equal(2, document.Enums[MetaTestData.Kind].Values.Count);
    }

    [Theory]
    [InlineData(100)]   // a block's data
    [InlineData(300)]   // the schema
    [InlineData(-5)]    // the platform word, which the checksum covers
    public void Any_changed_byte_breaks_the_checksum(int position)
    {
        byte[] data = MetaTestData.Psin();
        data[position < 0 ? data.Length + position : position] ^= 0x81;

        Assert.False(PsinFile.Read(data).ChecksumMatches);
    }

    [Fact]
    public void Checksum_sign_extends_bytes_and_skips_its_own_words()
    {
        byte[] data = MetaTestData.Psin();
        int chks = data.Length - 20;
        uint stored = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(chks + 12));

        // The stored words do not feed the checksum, so rewriting them leaves it unchanged.
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(chks + 12), 0xDEADBEEF);
        Assert.Equal(stored, PsinFile.ComputeChecksum(data, chks));

        // Unsigned bytes would give a different result once any byte is 0x80 or more.
        Assert.Contains(data, b => b >= 0x80);
        Assert.NotEqual(stored, Angel9.Core.Hashing.Joaat.Hash(data.AsSpan(0, chks + 8), PsinFile.ChecksumSeed));
    }

    [Fact]
    public void The_other_variant_lists_its_sections_only()
    {
        byte[] data = MetaTestData.Psin(tags: ["PMAP", "PSCH", "PSIG", "STDN", "STNS"]);

        PsinFile file = PsinFile.Read(data);

        Assert.Null(file.Document);
        Assert.False(file.IsSchemaVariant);
        Assert.True(file.ChecksumMatches);
        DecodedMetadata decoded = MetadataDecoder.TryDecode(data, NameDictionary.Empty)!;
        Assert.Contains("PMAP", decoded.Text);
        Assert.StartsWith("PSIN metadata without a schema", decoded.Description);
    }

    [Fact]
    public void A_bad_section_length_stops_reading_with_a_note()
    {
        byte[] data = MetaTestData.Psin();
        int lsch = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(lsch + 4), 0xFFFFFF);

        PsinFile file = PsinFile.Read(data);

        Assert.Equal(["PSIN"], file.Sections.Select(s => s.Tag));
        Assert.Contains(file.Notes, n => n.Contains("does not fit"));
        Assert.Null(file.ChecksumMatches);
    }

    [Fact]
    public void Not_psin_is_rejected() =>
        Assert.Throws<InvalidDataException>(() => PsinFile.Read(new byte[64]));
}

public class MetaXmlTests
{
    private static XElement Xml(MetaDocument document, NameDictionary? names = null) =>
        XElement.Parse(MetaXmlWriter.Write(document, names ?? MetaTestData.Names()).Text);

    private static MetaDocument Psin() => PsinFile.Read(MetaTestData.Psin()).Document!;

    [Fact]
    public void Writes_the_root_record_with_names()
    {
        XElement root = Xml(Psin());

        Assert.Equal("CRoot", root.Name.LocalName);
        Assert.Equal("adder", root.Element("name")!.Value);
        Assert.Equal("1.5", root.Element("speed")!.Attribute("value")!.Value);
        Assert.Equal("7", root.Element("count")!.Attribute("value")!.Value);
        Assert.Equal("true", root.Element("flag")!.Attribute("value")!.Value);
        Assert.Equal("KIND_B", root.Element("kind")!.Value);
        XElement position = root.Element("position")!;
        Assert.Equal(["1", "2", "3"], new[] { "x", "y", "z" }.Select(a => position.Attribute(a)!.Value));
        Assert.Equal("hello", root.Element("label")!.Value);
        Assert.Equal(["-5", "9"], root.Element("child")!.Elements().Select(e => e.Attribute("value")!.Value));
    }

    [Fact]
    public void Follows_arrays_into_their_blocks()
    {
        XElement root = Xml(Psin());

        XElement items = root.Element("items")!;
        Assert.Equal("3", items.Attribute("count")!.Value);
        Assert.Equal(["1", "2", "3"], items.Elements("Item").Select(i => i.Element("id")!.Attribute("value")!.Value));
        Assert.Equal(["red", "green", $"hash_{MetaTestData.Value("mystery"):X8}"], items.Elements("Item").Select(i => i.Element("tag")!.Value));
        Assert.Equal("1 2.5 -3 4", root.Element("values")!.Value);
    }

    [Fact]
    public void Counts_known_and_unknown_names()
    {
        MetaXml named = MetaXmlWriter.Write(Psin(), MetaTestData.Names());
        MetaXml unnamed = MetaXmlWriter.Write(Psin(), NameDictionary.Empty);

        Assert.Equal(1, named.UnnamedHashes); // only "mystery"
        Assert.True(named.NamedHashes > 15);
        Assert.Equal(0, unnamed.NamedHashes);
        Assert.Equal($"hash_{MetaTestData.Root:X8}", XElement.Parse(unnamed.Text).Name.LocalName);
    }

    [Fact]
    public void Without_a_root_every_block_is_listed()
    {
        XElement blocks = Xml(PsinFile.Read(MetaTestData.Psin(rootBlock: null)).Document!);

        Assert.Equal("Blocks", blocks.Name.LocalName);
        Assert.Equal(4, blocks.Elements("Block").Count());
        Assert.Equal("hello", blocks.Elements("Block").Last().Element("Item")!.Value);
        Assert.Equal("1 2.5 -3 4", blocks.Elements("Block").ElementAt(2).Value);
    }

    [Fact]
    public void Bad_pointers_are_marked_not_fatal()
    {
        byte[] data = MetaTestData.Psin();
        PsinFile file = PsinFile.Read(data);
        int rootAt = file.Sections[0].Offset + 8 + (4 * 16) + 8; // first block's data
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(rootAt + 40), MetaTestData.Pointer(9));

        XElement root = Xml(PsinFile.Read(data).Document!);

        Assert.Contains("outside the blocks", root.Element("items")!.Attribute("error")!.Value);
        Assert.Equal("hello", root.Element("label")!.Value);
    }

    [Fact]
    public void A_resource_holds_the_same_document()
    {
        MetaDocument document = MetaResource.TryRead(new ResourceData(MetaTestData.Resource(), []))!;
        XElement root = Xml(document);

        Assert.Equal("0DRP", document.Format);
        Assert.Equal("CRoot", root.Name.LocalName);
        Assert.Equal("1", root.Element("kind")!.Value); // the enum table of resources is not known
        Assert.Equal("1 2.5 -3 4", root.Element("values")!.Value);
        Assert.Equal("red", root.Element("items")!.Elements("Item").First().Element("tag")!.Value);
    }

    [Fact]
    public void Plain_system_pointers_resolve_too()
    {
        MetaDocument document = MetaResource.TryRead(new ResourceData(MetaTestData.Resource(directLabel: true), []))!;

        Assert.Equal("hello", Xml(document).Element("label")!.Value);
    }

    [Fact]
    public void Other_resources_are_not_metadata()
    {
        (byte[] system, _) = TextureTestData.BuildDictionary([TextureTestData.Gradient("a", 8, 8, 1)]);

        Assert.Null(MetaResource.TryRead(new ResourceData(system, [])));
    }
}

public class TextTableAndRbfTests
{
    [Fact]
    public void Text_tables_list_their_strings_in_row_order()
    {
        byte[] system = MetaTestData.TextTableResource("Hello", "", "Grüße", "Hello");

        DecodedMetadata decoded = MetadataDecoder.TryDecode(new ResourceData(system, []), NameDictionary.Empty)!;

        Assert.Equal("Hello\n\nGrüße\nHello", decoded.Text);
        Assert.Equal("Text table, 4 strings", decoded.Description);
    }

    [Fact]
    public void Rbf_becomes_xml()
    {
        (string xml, string? problem) = RbfFile.ToXml(MetaTestData.Rbf());

        Assert.Null(problem);
        XElement root = XElement.Parse(xml);
        Assert.Equal("CRoot", root.Name.LocalName);
        Assert.Equal("5", root.Attribute("count")!.Value);
        Assert.Equal("hi", root.Attribute("label")!.Value);
        Assert.Equal(["inner", ""], root.Elements("Child").Select(c => c.Value));
        Assert.Equal("CRoot", RbfFile.RootName(MetaTestData.Rbf()));
    }

    [Fact]
    public void Rbf_stops_with_a_note_on_an_undescribed_type()
    {
        byte[] data = [.. MetaTestData.Rbf()[..^4], 4, 0x77, 0x01, 0x00, (byte)'z'];

        (string xml, string? problem) = RbfFile.ToXml(data);

        Assert.Contains("0x77", problem);
        Assert.Contains("CRoot", xml);
        Assert.Contains("Decoding stopped", xml);
    }

    [Fact]
    public void The_namer_labels_metadata()
    {
        var namer = new ContentNamer();

        Assert.Equal("root", namer.Suggest(MetaTestData.Rbf(), FileKind.Rbf));
        Assert.Equal("text_welcome_home", namer.Suggest(MetaTestData.TextTableResource("", "123", "Welcome home"), FileKind.Resource));
        Assert.Null(namer.Suggest(MetaTestData.Resource(), FileKind.Resource));
        Assert.Equal(ContentKind.TextTable, namer.Describe(MetaTestData.TextTableResource("", "123", "Welcome home"), FileKind.Resource).Content);
        Assert.Equal(ContentKind.Metadata, namer.Describe(MetaTestData.Resource(), FileKind.Resource).Content);
        Assert.Equal(EntryCategory.Metadata, ContentKindExtensions.Category(FileKind.Rbf, namer.Describe(MetaTestData.Rbf(), FileKind.Rbf).Content));
    }
}

public class MetadataRobustnessTests
{
    public static TheoryData<string> Samples() => ["psin", "resource", "rbf", "text"];

    private static byte[] Sample(string name) => name switch
    {
        "psin" => MetaTestData.Psin(),
        "resource" => MetaTestData.Resource(),
        "rbf" => MetaTestData.Rbf(),
        _ => MetaTestData.TextTableResource("a", "b"),
    };

    private static void Decode(string name, byte[] data)
    {
        try
        {
            _ = name is "resource" or "text"
                ? MetadataDecoder.TryDecode(new ResourceData(data, []), MetaTestData.Names())
                : MetadataDecoder.TryDecode(data, MetaTestData.Names());
        }
        catch (InvalidDataException)
        {
            // A clean refusal is fine; anything else is a bug.
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_truncation_fails_cleanly(string name)
    {
        byte[] data = Sample(name);
        for (int length = 0; length < data.Length; length += 3)
        {
            Decode(name, data[..length]);
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Random_damage_fails_cleanly(string name)
    {
        byte[] original = Sample(name);
        var random = new Random(11);
        for (int round = 0; round < 3000; round++)
        {
            byte[] data = (byte[])original.Clone();
            for (int flips = random.Next(1, 6); flips > 0; flips--)
            {
                data[random.Next(data.Length)] = (byte)random.Next(256);
            }

            Decode(name, data);
        }
    }
}
