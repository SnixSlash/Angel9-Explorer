using Angel9.Core;
using Angel9.Core.Archives;

namespace Angel9.Tests;

public class EntryQueryTests
{
    private static ArchiveEntry Entry(string name, FileKind kind, int size) =>
        new(name, kind, [new EntryChunk(0x1000, 10, size)]);

    private static readonly ArchiveEntry[] Entries =
    [
        Entry("0000001000.xml", FileKind.Xml, 500),
        Entry("0000002000.rsc", FileKind.Resource, 2 * 1024 * 1024),
        Entry("vehicles/Adder.ttpf", FileKind.TexturePool, 64 * 1024),
        Entry("0000003000.bin", FileKind.Unknown, 0),
    ];

    private static string[] Matching(string query)
    {
        EntryQuery parsed = EntryQuery.Parse(query);
        return [.. Entries.Where(parsed.Matches).Select(entry => entry.Name)];
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_query_matches_everything(string? query)
    {
        Assert.True(EntryQuery.Parse(query).IsEmpty);
        Assert.Equal(4, Entries.Count(EntryQuery.Parse(query).Matches));
    }

    [Fact]
    public void All_matches_everything()
    {
        Assert.True(EntryQuery.All.IsEmpty);
        Assert.All(Entries, entry => Assert.True(EntryQuery.All.Matches(entry)));
    }

    [Fact]
    public void Plain_words_match_names_ignoring_case()
    {
        Assert.Equal(["vehicles/Adder.ttpf"], Matching("adder"));
        Assert.Equal(["0000002000.rsc"], Matching("2000"));
        Assert.Equal(["0000001000.xml", "0000002000.rsc", "0000003000.bin"], Matching("0000"));
    }

    [Fact]
    public void All_terms_must_match()
    {
        Assert.Equal(["0000002000.rsc"], Matching("0000 rsc"));
        Assert.Empty(Matching("adder xml"));
    }

    [Fact]
    public void Leading_minus_excludes()
    {
        Assert.Equal(["0000001000.xml", "vehicles/Adder.ttpf"], Matching("-rsc -bin"));
        Assert.Equal(["0000001000.xml", "0000003000.bin"], Matching("0000 -kind:res"));
    }

    [Theory]
    [InlineData("kind:xml", "0000001000.xml")]
    [InlineData("kind:XML", "0000001000.xml")]
    [InlineData("kind:res", "0000002000.rsc")]
    [InlineData("kind:texture", "vehicles/Adder.ttpf")]
    [InlineData("kind:ttpf", "vehicles/Adder.ttpf")]
    [InlineData("kind:unknown", "0000003000.bin")]
    public void Kind_filter_matches_by_name_or_description(string query, string expected)
    {
        Assert.Equal([expected], Matching(query));
    }

    [Theory]
    [InlineData("size:>1mb", "0000002000.rsc")]
    [InlineData("size:>=2mb", "0000002000.rsc")]
    [InlineData("size:>2mb", "")]
    [InlineData("size:<500", "0000003000.bin")]
    [InlineData("size:<=500", "0000001000.xml,0000003000.bin")]
    [InlineData("size:64kb", "vehicles/Adder.ttpf")]
    [InlineData("size:=0", "0000003000.bin")]
    [InlineData("size:>0.5kb size:<1gb", "0000002000.rsc,vehicles/Adder.ttpf")]
    public void Size_filter_compares_decoded_size(string query, string expected)
    {
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), Matching(query));
    }

    [Theory]
    [InlineData("size:>big")]
    [InlineData("size:")]
    [InlineData("kind:")]
    public void Unparseable_filters_fall_back_to_name_matching(string query)
    {
        Assert.Empty(Matching(query));
    }

    [Theory]
    [InlineData("4096", 4096L)]
    [InlineData("1b", 1L)]
    [InlineData("64kb", 65536L)]
    [InlineData("1.5MB", 1572864L)]
    [InlineData("2gb", 2147483648L)]
    public void Parses_sizes(string text, long expected)
    {
        Assert.True(EntryQuery.TryParseSize(text, out long bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("kb")]
    [InlineData("-5")]
    [InlineData("1e3")]
    [InlineData("12xb")]
    public void Rejects_bad_sizes(string text)
    {
        Assert.False(EntryQuery.TryParseSize(text, out _));
    }
}
