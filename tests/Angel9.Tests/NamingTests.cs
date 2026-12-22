using System.Text;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;

namespace Angel9.Tests;

public class Murmur3Tests
{
    [Fact]
    public void Matches_the_reference_digest()
    {
        // The widely published x64-128 digest of this sentence: 6c1b07bc7bbc4be347939ac4a93c437a.
        (ulong h1, ulong h2) = Murmur3.Hash128("The quick brown fox jumps over the lazy dog"u8);

        Assert.Equal(0xE34BBC7BBC071B6CUL, h1);
        Assert.Equal(0x7A433CA9C49A9347UL, h2);
    }

    [Fact]
    public void Empty_input_with_seed_zero_is_zero() =>
        Assert.Equal((0UL, 0UL), Murmur3.Hash128([]));

    [Fact]
    public void Every_tail_length_is_handled()
    {
        // Lengths 0..33 cover every tail size twice; changing any byte must change the hash.
        byte[] data = TestData.Random(33, seed: 7);
        var seen = new HashSet<(ulong, ulong)>();
        for (int length = 0; length <= data.Length; length++)
        {
            Assert.True(seen.Add(Murmur3.Hash128(data.AsSpan(0, length))));
            if (length > 0)
            {
                byte[] changed = data[..length];
                changed[^1] ^= 1;
                Assert.NotEqual(Murmur3.Hash128(data.AsSpan(0, length)), Murmur3.Hash128(changed));
            }
        }
    }

    [Fact]
    public void Matches_a_second_reference_digest() =>
        Assert.Equal((0xCBD8A7B341BD9B02UL, 0x5B1E906A48AE1D19UL), Murmur3.Hash128("hello"u8));

    // rpf9-explorer bundles these texture names with these hashes; recomputed by that report, not checked on real files.
    [Theory]
    [InlineData("blank_white", 0x82079169u, 0x1E2C9340E14A7D07UL)]
    [InlineData("blank_white2x1", 0x82DD5BD8u, 0x2E4EE77724C11A54UL)]
    [InlineData("blank_ma", 0xA082D829u, 0xAA3EEFF23A15DC75UL)]
    [InlineData("blank_mb_temp", 0xEF8E2912u, 0x4FADAEAD4CD8F15FUL)]
    public void Texture_name_hashes_match_what_rpf9_explorer_reports(string name, uint joaat, ulong key)
    {
        Assert.Equal(joaat, Joaat.HashName(name));
        Assert.Equal(key, Murmur3.AssetKey(name));
    }

    [Fact]
    public void Asset_key_ignores_ascii_case()
    {
        Assert.Equal(Murmur3.AssetKey("vehicles/adder"), Murmur3.AssetKey("Vehicles/ADDER"));
        Assert.Equal(Murmur3.Hash128(Encoding.UTF8.GetBytes("grüße")).H1, Murmur3.AssetKey("grüße"));
    }
}

public class NameDictionaryTests
{
    [Fact]
    public void Resolves_both_hash_kinds_and_keeps_the_original_case()
    {
        var names = new NameDictionary();
        names.Add("modelName");

        Assert.Equal("modelName", names.Find(Joaat.HashName("modelname")));
        Assert.Equal("modelName", names.Find(Murmur3.AssetKey("MODELNAME")));
        Assert.Null(names.Find(Joaat.HashName("unknown")));
        Assert.Equal("0x0000002A", names.Describe(42u));
        Assert.Equal("0x000000000000002A", names.Describe(42UL));
    }

    [Fact]
    public void Schema_names_hashed_as_written_are_found_too()
    {
        var names = new NameDictionary();
        names.Add("modelName");

        Assert.Equal("modelName", names.Find(Joaat.Hash("modelName"u8)));
        Assert.NotEqual(Joaat.Hash("modelName"u8), Joaat.HashName("modelName"));
    }

    [Fact]
    public void Paths_also_name_their_stem_without_extension()
    {
        var names = new NameDictionary();
        names.Add(@"x64\vehicles\adder.ytd");

        Assert.Equal("x64/vehicles/adder.ytd", names.Find(Joaat.HashName("x64/vehicles/adder.ytd")));
        Assert.Equal("x64/vehicles/adder", names.Find(Murmur3.AssetKey("x64/vehicles/adder")));
        Assert.Equal("adder", names.Find(Joaat.HashName("adder")));
        Assert.Equal(1, names.Count);
    }

    [Fact]
    public void Reads_lists_skipping_comments_and_duplicates()
    {
        var names = new NameDictionary();

        int added = names.AddLines(new StringReader("# vehicles\nadder\n\n  zentorno  \nADDER\n\tbad\u0001name\n"));

        Assert.Equal(2, added);
        Assert.Equal(["adder", "zentorno"], names.Names);
    }

    [Fact]
    public void Reads_hash_tables_with_several_names_per_row()
    {
        var names = new NameDictionary();

        // As gta6-hash-database publishes it: hash, names separated by |, sources.
        int added = names.AddLines(new StringReader(
            "hash\tnames\tsources\n3034f9e2\tCS_Janet | cs_janet\tahmed605,openrage\n0x0000558C\tid_23c_structure_005\tdurtyfree\nzzzz\tnot_a_row\tx\n"));

        Assert.Equal(2, added); // names differ only in case count once
        Assert.Equal(["CS_Janet", "id_23c_structure_005"], names.Names.Order(StringComparer.Ordinal));
        Assert.Equal("CS_Janet", names.Find(Joaat.HashName("cs_janet")));
        Assert.Null(names.Find(Joaat.HashName("not_a_row")));
        Assert.Null(names.Find(Joaat.HashName("sources")));
    }

    [Fact]
    public void The_names_folder_reads_hash_tables_as_well_as_lists()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-names-").FullName;
        try
        {
            File.WriteAllLines(Path.Combine(folder, "mine.txt"), ["adder"]);
            File.WriteAllLines(Path.Combine(folder, "hashes_3.tsv"), ["hash\tnames\tsources", "3034f9e2\tcs_janet\tahmed605"]);
            File.WriteAllLines(Path.Combine(folder, "notes.md"), ["not_a_list"]);
            var store = new NameStore(folder);

            NameDictionary names = store.Load();

            Assert.Equal(2, store.Lists().Count);
            Assert.Equal(["adder", "cs_janet"], names.Names);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_dictionary_on_top_of_another_finds_both_without_copying()
    {
        var lists = new NameDictionary();
        lists.AddRange(["adder", "shared_name"]);
        var top = new NameDictionary(lists);

        Assert.True(top.Add("tw4_house_ab"));
        Assert.False(top.Add("ADDER")); // the list below has it

        Assert.Equal("adder", top.Find(Joaat.HashName("adder")));
        Assert.Equal("tw4_house_ab", top.Find(Murmur3.AssetKey("tw4_house_ab")));
        Assert.Null(lists.Find(Murmur3.AssetKey("tw4_house_ab")));
        Assert.Equal(3, top.Count);
        Assert.True(top.Contains("Shared_Name"));
        Assert.Equal(["adder", "shared_name", "tw4_house_ab"], top.Names);
    }

    [Fact]
    public void Saves_and_loads_a_list()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("angel9-names-").FullName, "names.txt");
        var names = new NameDictionary();
        names.AddRange(["b_name", "a_name"]);
        using (var writer = new StreamWriter(path))
        {
            names.Save(writer);
        }

        NameDictionary loaded = NameDictionary.Load([path]);

        Assert.Equal(["a_name", "b_name"], loaded.Names);
        Assert.Equal("b_name", loaded.Find(Joaat.HashName("b_name")));
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Collisions_are_counted_and_the_first_name_wins()
    {
        // Find two short names with the same joaat hash by brute force.
        var seen = new Dictionary<uint, string>();
        (string First, string Second)? pair = null;
        for (int i = 0; pair is null && i < 2_000_000; i++)
        {
            string name = $"n{i}";
            if (!seen.TryAdd(Joaat.HashName(name), name))
            {
                pair = (seen[Joaat.HashName(name)], name);
            }
        }

        Assert.NotNull(pair);
        var names = new NameDictionary();
        names.Add(pair.Value.First);
        names.Add(pair.Value.Second);

        Assert.Equal(1, names.Collisions);
        Assert.Equal(pair.Value.First, names.Find(Joaat.HashName(pair.Value.Second)));
    }
}

public class NameHarvesterTests
{
    private static string[] Harvest(string text) => Harvest(Encoding.UTF8.GetBytes(text));

    private static string[] Harvest(byte[] data)
    {
        var names = new HashSet<string>();
        NameHarvester.Harvest(data, names);
        return [.. names.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void Takes_identifiers_and_paths_from_xml()
    {
        string[] names = Harvest("<CVehicleModelInfo><Item modelName=\"adder\" txd=\"x64/vehicles/adder_hi.ytd\"/></CVehicleModelInfo>");

        Assert.Contains("CVehicleModelInfo", names);
        Assert.Contains("modelName", names);
        Assert.Contains("adder", names);
        Assert.Contains("x64/vehicles/adder_hi.ytd", names);
        Assert.DoesNotContain("Item", names.Where(n => n.Length < 3));
    }

    [Fact]
    public void Finds_zero_terminated_strings_inside_binary_data()
    {
        byte[] data = [0x00, 0xFF, .. "tex_carbon"u8, 0x00, 0x01, .. "ab"u8, 0x00, .. "rim_chrome_01"u8, 0x00, .. "Xq7rP"u8, 0x80, 0x00];

        Assert.Equal(["rim_chrome_01", "tex_carbon"], Harvest(data));
    }

    [Fact]
    public void Random_binary_data_yields_almost_nothing()
    {
        Assert.True(Harvest(TestData.Random(100_000, seed: 3)).Length < 20);
    }

    [Theory]
    [InlineData("0x50000040")]
    [InlineData("DEADBEEF12")]
    [InlineData("12345")]
    [InlineData("___")]
    [InlineData("ab")]
    public void Skips_numbers_and_fragments(string text) => Assert.Empty(Harvest($" {text} "));

    [Fact]
    public void Trims_separators_at_the_ends() =>
        Assert.Equal(["data/levels/city"], Harvest("../data/levels/city/."));
}
