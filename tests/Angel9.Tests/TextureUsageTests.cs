using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>Which models use which textures, the names that gives pool textures, and the jumps between them.</summary>
public sealed class TextureUsageTests : IDisposable
{
    private const uint DiffuseTex = 0xC8E8C282;
    private const uint BumpTex = 0x1E77BF4C;

    // A texture named the game's way: a model's name and a suffix, stored only as its two hashes.
    private const string HouseColour = "tw4_house_lod_ab";
    private static readonly ulong HouseKey = Murmur3.AssetKey(HouseColour);
    private static readonly uint HouseHash = Joaat.HashName(HouseColour);

    // A texture whose stored hash does not match any guess.
    private static readonly ulong StrayKey = Murmur3.AssetKey("tw4_house_lod_nm");
    private const uint StrayHash = 0x1234_5678;

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-usage-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        foreach (IDisposable item in Enumerable.Reverse(_open))
        {
            item.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private static SyntheticDrawable House() =>
        new("tw4_house_lod.#dr", [ModelTestData.One(ModelTestData.Grid(2))])
        {
            Shaders =
            [
                new SyntheticShader(ModelTestData.Hash("default"), TextureKey: HouseKey, TextureHash: HouseHash) { NormalKey = StrayKey },
                new SyntheticShader(ModelTestData.Hash("glass"), TextureName: "glass_ab"),
            ],
        };

    private static SyntheticDrawable Shed(string name) =>
        new(name, [ModelTestData.One(ModelTestData.Grid(2))])
        {
            Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: HouseKey, TextureHash: HouseHash)],
        };

    /// <summary>An archive with a lone drawable, a dictionary of two drawables and a texture dictionary.</summary>
    private (string Path, FileByteSource Source, ArchiveIndex Index, long[] Offsets) WriteArchive(string name = "models.rpf")
    {
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Drawable(House()),
            ModelTestData.Dictionary([(ModelTestData.Hash("shed_a"), Shed("shed_a.#dr")), (ModelTestData.Hash("shed_b"), Shed("shed_b.#dr"))]),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("far_d", 16, 16, 1)]),
        ]);
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        var source = new FileByteSource(path);
        _open.Add(source);
        return (path, source, ArchiveIndexer.Load(source, null, namer: new Angel9.Formats.Naming.ContentNamer()).Index, offsets);
    }

    private string WritePool(string name, params SyntheticTexture[] textures)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, TextureTestData.BuildPool([.. textures.Select((t, i) => new TextureTestData.PoolTexture(t, Page: (uint)(16 + (i * 16))))]));
        return path;
    }

    private static ArchiveTextureUsage Harvest(string path, FileByteSource source, ArchiveIndex index) =>
        ArchiveTextureUsage.Harvest(source, index, path, FileStamp.Of(path));

    [Fact]
    public void Texture_slots_list_every_texture_of_every_material_with_its_parameter()
    {
        (byte[] system, byte[] graphics) = ModelTestData.Drawable(House());
        ModelResource model = ModelResource.TryRead(new ResourceData(system, graphics))!;

        IReadOnlyList<MaterialTexture> slots = model.TextureSlots();

        Assert.Equal(3, slots.Count);
        Assert.Equal(new MaterialTexture(0, 0, DiffuseTex, new TextureRef(null, HouseHash, HouseKey)), slots[0]);
        Assert.Equal((0, BumpTex, StrayKey), (slots[1].Material, slots[1].Parameter, slots[1].Texture.AssetKey));
        Assert.Equal(("glass_ab", Murmur3.AssetKey("glass_ab")), (slots[2].Texture.Name, slots[2].Texture.AssetKey));
        Assert.Equal(1, slots[2].Material);

        // Only the system part is needed.
        Assert.Equal(slots, ModelResource.TryRead(new ResourceData(system, []))!.TextureSlots());
    }

    [Fact]
    public void Harvesting_links_textures_and_models_both_ways()
    {
        (string path, FileByteSource source, ArchiveIndex index, long[] offsets) = WriteArchive();

        ArchiveTextureUsage usage = Harvest(path, source, index);
        var usageIndex = new TextureUsageIndex([usage]);

        Assert.Equal(3, usage.ResourcesRead);
        Assert.Equal(0, usage.ResourcesFailed);
        Assert.Equal(["tw4_house_lod", "shed_a", "shed_b"], usage.Models.Select(m => m.Name));
        Assert.Equal(3, usageIndex.ModelCount);

        // Texture to models: every drawable using the key, in archive order.
        IReadOnlyList<TextureUser> users = usageIndex.UsersOf(HouseKey);
        Assert.Equal(["tw4_house_lod", "shed_a", "shed_b"], users.Select(u => u.Name));
        Assert.Equal([offsets[0], offsets[1], offsets[1]], users.Select(u => u.EntryOffset));
        Assert.Equal([0, 0, 1], users.Select(u => u.Drawable));
        Assert.Equal(3, usageIndex.UserCount(HouseKey));
        Assert.Equal("tw4_house_lod", usageIndex.FirstUserOf(HouseKey)!.Name);
        Assert.Empty(usageIndex.UsersOf(0xDEAD));

        // Model to textures, with the parameter each fills.
        IReadOnlyList<UsedTexture> textures = usageIndex.TexturesOf(path, offsets[0], 0);
        Assert.Equal([HouseKey, StrayKey, Murmur3.AssetKey("glass_ab")], textures.Select(t => t.AssetKey));
        Assert.Equal(["diffusetex", "bumptex", "diffusetex"], textures.Select(t => t.Role));
        Assert.Equal([HouseKey], usageIndex.TexturesOf(path, offsets[1], 1).Select(t => t.AssetKey));
        Assert.Empty(usageIndex.TexturesOf(path, offsets[1], 7));
        Assert.Empty(usageIndex.TexturesOf(Path.Combine(_directory, "other.rpf"), offsets[0], 0));

        // usedby: the keys of what models whose name contains the text use.
        (HashSet<ulong> keys, int models) = usageIndex.KeysUsedBy("SHED");
        Assert.Equal(2, models);
        Assert.Equal([HouseKey], keys);
    }

    [Fact]
    public void Textures_are_named_by_materials_by_embedded_textures_and_by_guesses_that_match_both_hashes()
    {
        (string path, FileByteSource source, ArchiveIndex index, _) = WriteArchive();

        var usageIndex = new TextureUsageIndex([Harvest(path, source, index)]);

        // Guessed from the model "tw4_house_lod" plus "_ab": both stored hashes match.
        Assert.Equal(HouseColour, usageIndex.NameOf(HouseKey));
        Assert.Equal(TextureNameOrigin.Guessed, usageIndex.NameOriginOf(HouseKey));

        // The same guess for the normal map's key matches the key but not its stored hash.
        Assert.Null(usageIndex.NameOf(StrayKey));

        Assert.Equal(("glass_ab", TextureNameOrigin.Material), (usageIndex.NameOf(Murmur3.AssetKey("glass_ab")), usageIndex.NameOriginOf(Murmur3.AssetKey("glass_ab"))));
        Assert.Equal(("far_d", TextureNameOrigin.Embedded), (usageIndex.NameOf(Murmur3.AssetKey("far_d")), usageIndex.NameOriginOf(Murmur3.AssetKey("far_d"))));
        Assert.Equal(3, usageIndex.NameCount);
        Assert.Equal(["far_d", "glass_ab", HouseColour], usageIndex.Names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Guesses_try_every_run_of_words_with_each_suffix()
    {
        var runs = new HashSet<string>();
        TextureNameGuesser.AddRuns("a_b_c", runs);
        Assert.Equal(["a", "a_b", "a_b_c", "b", "b_c", "c"], runs.Order(StringComparer.Ordinal));

        string[] names = ["dt1_bridge_02_nm", "bridge_02", "dt1_bridge_ab"];
        var stored = names.ToDictionary(name => Murmur3.AssetKey(name), name => Joaat.HashName(name));
        stored[Murmur3.AssetKey("wrong_hash_ab")] = 1;
        Dictionary<ulong, string> found = TextureNameGuesser.Guess(["DT1_Bridge_02_lod", "wrong_hash"], stored);

        Assert.Equal(names.Order(StringComparer.Ordinal), found.Values.Order(StringComparer.Ordinal));
        Assert.All(found, pair => Assert.Equal(Murmur3.AssetKey(pair.Value), pair.Key));
    }

    [Fact]
    public void The_usage_cache_keeps_an_archive_until_it_changes_and_drops_damaged_files()
    {
        (string path, FileByteSource source, ArchiveIndex index, _) = WriteArchive();
        var cache = new TextureUsageCache(Path.Combine(_directory, "cache"));

        ArchiveTextureUsage first = TextureUsageCache.LoadOrHarvest(source, index, cache, namerVersion: 6, out bool fromCache);
        Assert.False(fromCache);
        ArchiveTextureUsage cached = TextureUsageCache.LoadOrHarvest(source, index, cache, namerVersion: 6, out fromCache);
        Assert.True(fromCache);
        Assert.Equal(first.Models, cached.Models);
        Assert.Equal(first.Refs, cached.Refs);
        Assert.Equal(first.Keys, cached.Keys);
        Assert.Equal(first.Hashes, cached.Hashes);
        Assert.Equal(first.TextureNames, cached.TextureNames);
        Assert.Equal(first.TextureParameters, cached.TextureParameters);
        Assert.Equal(first.Names, cached.Names);
        Assert.Equal(first.Parameters, cached.Parameters);
        Assert.Equal(first.EmbeddedNames, cached.EmbeddedNames);
        Assert.Equal(first.GuessedNames, cached.GuessedNames);
        Assert.Equal((first.ResourcesRead, first.ResourcesFailed), (cached.ResourcesRead, cached.ResourcesFailed));

        // Another namer version (entries may be found differently) or another file time: read again.
        Assert.Null(cache.TryLoad(path, FileStamp.Of(path), namerVersion: 7));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        TextureUsageCache.LoadOrHarvest(source, index, cache, namerVersion: 6, out fromCache);
        Assert.False(fromCache);

        // A damaged file is deleted, and the archive read again.
        string file = Assert.Single(Directory.GetFiles(cache.Directory));
        byte[] bytes = File.ReadAllBytes(file);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(file, bytes);
        Assert.Null(cache.TryLoad(path, FileStamp.Of(path), namerVersion: 6));
        Assert.Empty(Directory.GetFiles(cache.Directory));
        Assert.Equal(0, cache.Clear());
    }

    [Fact]
    public void A_pool_key_index_says_which_pool_holds_a_texture()
    {
        string terrain = WritePool("terrain.ttpf", TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x11), TextureTestData.SolidBlocks(null, 16, 16, 1, key: HouseKey));
        string props = WritePool("props.ttpf", TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x22));
        string broken = Path.Combine(_directory, "broken.ttpf");
        File.WriteAllBytes(broken, new byte[64]);

        PoolKeyIndex pools = PoolKeyIndex.Build([terrain, props, broken]);

        Assert.Equal(3, pools.Count);
        Assert.Equal(new PoolLocation(terrain, 1), pools.Find(HouseKey));
        Assert.Equal(new PoolLocation(props, 0), pools.Find(0x22));
        Assert.Null(pools.Find(0x33));
        Assert.StartsWith("broken.ttpf: ", Assert.Single(pools.Problems));
    }

    [Fact]
    public async Task The_texture_view_names_textures_shows_their_models_and_filters_by_use()
    {
        (string path, FileByteSource source, ArchiveIndex index, _) = WriteArchive();
        var usage = new TextureUsageViewModel(null, 6);
        _open.Add(usage);
        usage.AddArchive(source, index);
        await WaitFor(() => usage.Index.ModelCount == 3 && !usage.IsBuilding);

        string pool = WritePool("maps.ttpf", TextureTestData.SolidBlocks(null, 16, 16, 1, key: HouseKey), TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x99));
        var preview = new TexturePreviewViewModel { Usage = usage };
        using var file = new FileByteSource(pool);
        preview.Show(TexturePool.Open(file), "maps");
        TextureRowViewModel house = preview.Textures[0], other = preview.Textures[1];
        preview.SelectedTexture = other;

        // Before names arrive: placeholders, but the models using it are known.
        Assert.Equal("texture_000000", house.Name);
        Assert.False(house.HasName);
        Assert.Equal("in tw4_house_lod +2", house.UsedByText);
        Assert.Equal(string.Empty, other.UsedByText);
        Assert.Equal("Not used by any model in the open archives.", preview.UsedByTitle);

        // The usage index's names, as the main view merges them in: renamed in place.
        var names = new NameDictionary();
        names.AddRange(usage.Index.Names);
        preview.Rename(names);
        Assert.Same(house, preview.Textures[0]);
        Assert.Same(other, preview.SelectedTexture);
        Assert.Equal(HouseColour, house.Name);
        Assert.True(house.HasName);

        preview.SelectedTexture = house;
        Assert.Equal("Used by 3 models", preview.UsedByTitle);
        Assert.Equal(["tw4_house_lod", "shed_a", "shed_b"], preview.UsedBy.Select(row => row.Name));
        Assert.Contains(preview.Details, row => row.Label == "Named by" && row.Value.StartsWith("guessed from the models", StringComparison.Ordinal));

        preview.Filter = "usedby:shed";
        Assert.Equal([house], preview.Visible);
        preview.Filter = "-usedby:shed";
        Assert.Equal([other], preview.Visible);
        preview.Filter = "is:named";
        Assert.Equal([house], preview.Visible);
        preview.Filter = "is:unnamed";
        Assert.Equal([other], preview.Visible);
        preview.Filter = "is:used";
        Assert.Equal([house], preview.Visible);
        preview.Filter = "is:unused";
        Assert.Equal([other], preview.Visible);
        preview.Filter = "tw4_house";
        Assert.Equal([house], preview.Visible);

        // Selecting from elsewhere clears a filter that hides the texture.
        TextureRowViewModel? revealed = null;
        preview.RevealRequested += (_, row) => revealed = row;
        Assert.Same(other, preview.SelectKey(0x99));
        Assert.Equal(string.Empty, preview.Filter);
        Assert.Same(other, revealed);
        Assert.Null(preview.SelectKey(0x1234));
    }

    [Fact]
    public async Task The_app_jumps_from_a_model_to_its_texture_in_the_pools_and_back()
    {
        (string archive, FileByteSource held, _, long[] offsets) = WriteArchive();
        held.Dispose();
        _open.Remove(held);
        WritePool("maps.ttpf", TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x99), TextureTestData.SolidBlocks(null, 16, 16, 1, key: HouseKey));
        var main = new MainViewModel(cache: null);
        _open.Add(main);

        main.OpenFiles([archive]);
        OpenedFileViewModel file = main.SelectedFile!;
        await WaitFor(() => main.Usage.Index.ModelCount == 3 && main.Usage.Pools.Count == 2 && !main.Usage.IsBuilding);
        await WaitFor(() => main.Names.Find(HouseKey) is not null);
        Assert.Equal(HouseColour, main.Names.Find(HouseKey));

        // The model's texture list: every texture its materials use, named and placed.
        file.SelectEntryAt(offsets[0]);
        await file.ShowTabAsync(PreviewTab.Model);
        await file.ModelPreview.Decoding;
        ModelTextureRow colour = file.ModelPreview.TextureLinks[0];
        Assert.Equal((HouseColour, "diffusetex", true), (colour.Name, colour.Role, colour.CanShow));
        Assert.Equal("not in the open pools", file.ModelPreview.TextureLinks[1].Where);

        // To the texture: its folder of pools opens with it selected.
        Assert.True(await main.ShowTextureAsync(colour.AssetKey, colour.Name));
        OpenedFileViewModel pools = main.SelectedFile!;
        Assert.NotSame(file, pools);
        Assert.Equal(SidebarTab.Pools, main.SidebarTab);
        Assert.Equal(HouseKey, pools.TexturePreview.SelectedTexture!.Info.AssetKey);
        Assert.Equal(HouseColour, pools.TexturePreview.SelectedTexture.Name);
        await Task.Delay(200); // a second load of the set must not take the selection away
        Assert.Equal(HouseKey, pools.TexturePreview.SelectedTexture!.Info.AssetKey);
        Assert.Equal(3, pools.TexturePreview.UsedBy.Count);

        // Exports are named by the recovered names too.
        pools.TexturePreview.Filter = "usedby:house is:named";
        string exported = Path.Combine(_directory, "export");
        await pools.ExportTexturesAsync(exported, new Angel9.Formats.Export.ExportOptions());
        Assert.Equal([HouseColour + ".png"], Directory.GetFiles(exported).Select(Path.GetFileName));
        pools.TexturePreview.Filter = string.Empty;

        // And back to a model that uses it: the second drawable of the dictionary.
        file.FilterText = "tw4_house";
        Assert.True(await main.ShowModelAsync(pools.TexturePreview.UsedBy[2].User));
        Assert.Same(file, main.SelectedFile);
        Assert.Equal(SidebarTab.Archives, main.SidebarTab);
        Assert.Equal(string.Empty, file.FilterText);
        Assert.Equal(offsets[1], file.SelectedEntry!.Entry.Offset);
        Assert.Equal((int)PreviewTab.Model, file.PreviewTabIndex);
        Assert.Equal(1, file.ModelPreview.SelectedDrawable!.Info.Index);
        Assert.Equal("Showing shed_b in models.rpf.", main.Status);

        Assert.False(await main.ShowTextureAsync(0xBAD));
        Assert.StartsWith("No open texture pool holds", main.Status);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime timeout = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for the view model.");
            await Task.Delay(10);
        }
    }
}
