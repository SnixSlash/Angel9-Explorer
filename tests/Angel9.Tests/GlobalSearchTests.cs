using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.App.ViewModels.Search;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;
using Angel9.Formats.World;
using Angel9.Render.World;

namespace Angel9.Tests;

/// <summary>The search index itself: matching, ranking, groups, hashes and the parts of a query.</summary>
public sealed class SearchIndexTests
{
    private static SearchSegment Segment(SearchKind kind, params string[] names)
    {
        var builder = new SearchSegmentBuilder(kind, "test.rpf");
        for (int i = 0; i < names.Length; i++)
        {
            builder.Add(names[i], i, 0, Joaat.HashName(names[i]));
        }

        return builder.Build();
    }

    private static string[] Names(SearchResults results, SearchGroup group) =>
        [.. results.Groups.Single(g => g.Group == group).Hits.Select(h => h.Name)];

    [Fact]
    public void Words_match_anywhere_in_any_order_and_the_best_names_come_first()
    {
        var index = new SearchIndex([Segment(SearchKind.Model, "prop_bench_01", "street_bench_01_lod", "bench", "bench_02", "benchmark_tool", "prop_chair_01")]);

        // Named as typed first, then starting with it, then the word at a boundary, shorter first; inside a word last.
        Assert.Equal(["bench", "bench_02", "benchmark_tool", "prop_bench_01", "street_bench_01_lod"], Names(index.Search(SearchQuery.Parse("bench")), SearchGroup.Models));

        // Every word, in any order and case; a leading "-" leaves out.
        Assert.Equal(["prop_bench_01", "street_bench_01_lod"], Names(index.Search(SearchQuery.Parse("01 BENCH")), SearchGroup.Models));
        Assert.Equal(["prop_bench_01"], Names(index.Search(SearchQuery.Parse("bench 01 -lod")), SearchGroup.Models));
        Assert.Empty(index.Search(SearchQuery.Parse("sofa")).Groups);
    }

    [Fact]
    public void Each_group_counts_every_match_and_keeps_its_best_few()
    {
        var index = new SearchIndex(
        [
            Segment(SearchKind.Model, [.. Enumerable.Range(0, 30).Select(i => $"crate_{i:D2}")]),
            Segment(SearchKind.Entry, "crate_00.rsc", "crate_01.rsc"),
            Segment(SearchKind.ClipDictionary, "anim@crate@open"),
        ]);

        SearchResults results = index.Search(SearchQuery.Parse("crate"), perGroup: 5);
        Assert.Equal([SearchGroup.Models, SearchGroup.Clips, SearchGroup.Files], results.Groups.Select(g => g.Group));
        Assert.Equal([30, 1, 2], results.Groups.Select(g => g.Count));
        Assert.Equal(5, results.Groups[0].Hits.Count);
        Assert.Equal(33, results.Total);

        // One group shown whole.
        SearchResults whole = index.Search(SearchQuery.Parse("crate"), perGroup: 500, only: SearchGroup.Models);
        Assert.Equal(30, Assert.Single(whole.Groups).Hits.Count);
    }

    [Fact]
    public void A_large_segment_is_searched_in_chunks_without_losing_or_doubling_a_match()
    {
        // Enough text for many chunks; matches at the start, the end and around chunk edges.
        string[] names = [.. Enumerable.Range(0, 60_000).Select(i => i % 997 == 0 || i == 59_999 ? $"needle_{i}" : $"hay_{i:D6}_xx")];
        SearchSegment segment = Segment(SearchKind.Entry, names);
        Assert.True(segment.Chunks.Length > 4);
        var index = new SearchIndex([segment]);

        SearchResults results = index.Search(SearchQuery.Parse("needle"), perGroup: 500);
        SearchGroupResult files = Assert.Single(results.Groups);
        int expected = names.Count(n => n.StartsWith("needle", StringComparison.Ordinal));
        Assert.Equal(expected, files.Count);
        Assert.Equal(expected, files.Hits.Select(h => h.Item).Distinct().Count());
        Assert.All(files.Hits, h => Assert.StartsWith("needle_", names[h.Item], StringComparison.Ordinal));

        // A word spanning two items' text never matches across the newline.
        Assert.Empty(index.Search(SearchQuery.Parse("xxhay")).Groups);
    }

    [Fact]
    public void A_single_letter_finds_the_names_starting_with_it()
    {
        var index = new SearchIndex([Segment(SearchKind.Model, "apple", "banana", "avocado", "papaya")]);
        SearchQuery query = SearchQuery.Parse("a");
        Assert.True(query.IsInitial);
        Assert.Equal(["apple", "avocado"], Names(index.Search(query), SearchGroup.Models));
        Assert.Equal(2, index.Search(SearchQuery.Parse("ap")).Total); // two letters search inside names: apple, papaya
    }

    [Fact]
    public void Hashes_find_items_by_a_typed_number_or_by_what_a_typed_name_hashes_to()
    {
        // An unnamed pool texture is listed by its key; typing its name finds it by its asset key.
        ulong key = Murmur3.AssetKey("tw4_house_ab");
        var pools = new SearchSegmentBuilder(SearchKind.PoolTexture, "pools", ["maps/ttdb_maps_0_1.ttpf"]);
        pools.Add($"{key:x16}", (long)key, 7, key);
        pools.Add("named_texture_nm", 1, 8, 1);
        var index = new SearchIndex([pools.Build(), Segment(SearchKind.Model, "tw4_house", "tw4_house_lod")]);

        SearchResults byName = index.Search(SearchQuery.Parse("tw4_house_ab"));
        SearchHit hit = Assert.Single(byName.Groups.Single(g => g.Group == SearchGroup.Textures).Hits);
        Assert.True(hit.ByHash);
        Assert.Equal((0, 7), SearchSources.PoolTextureAt(hit.Segment, hit.Item));

        // A joaat typed as 0x…: found once, even though "0x…" is no name.
        SearchResults byNumber = index.Search(SearchQuery.Parse($"0x{Joaat.HashName("tw4_house"):X8}"));
        Assert.Equal("tw4_house", Assert.Single(Assert.Single(byNumber.Groups).Hits).Name);

        // A name found by its text and by its hash counts once.
        SearchResults both = index.Search(SearchQuery.Parse("tw4_house"));
        Assert.Equal(2, both.Groups.Single(g => g.Group == SearchGroup.Models).Count);
        Assert.False(both.Groups.Single(g => g.Group == SearchGroup.Models).Hits[0].ByHash);
    }

    [Theory]
    [InlineData("1200, -800", 1200f, -800f, float.NaN)]
    [InlineData("  -12.5 300.25 41 ", -12.5f, 300.25f, 41f)]
    [InlineData("(10; 20; 30)", 10f, 20f, 30f)]
    public void Two_or_three_numbers_are_map_coordinates(string text, float x, float y, float z)
    {
        Vector3 at = Assert.NotNull(SearchQuery.Parse(text).Coordinates);
        Assert.Equal(x, at.X);
        Assert.Equal(y, at.Y);
        Assert.Equal(z, at.Z);
    }

    [Theory]
    [InlineData("bench")]
    [InlineData("1200")]
    [InlineData("1, 2, 3, 4")]
    [InlineData("prop 01")]
    public void Other_text_is_not_coordinates(string text) => Assert.Null(SearchQuery.Parse(text).Coordinates);

    [Fact]
    public void A_query_knows_its_hashes_and_excluded_words()
    {
        SearchQuery name = SearchQuery.Parse("Prop_Bench_01");
        Assert.Equal(Joaat.HashName("prop_bench_01"), name.Joaat);
        Assert.Equal(Murmur3.AssetKey("prop_bench_01"), name.AssetKey);
        Assert.Contains((ulong)name.Joaat!.Value, name.Hashes);

        Assert.Equal(0xDEADBEEFUL, SearchQuery.Parse("0xDEADBEEF").HexValue);
        Assert.Equal(0x64D03FFEFCE75D3BUL, SearchQuery.Parse("64d03ffefce75d3b").HexValue);
        Assert.Null(SearchQuery.Parse("12345678").HexValue); // digits alone are a number, not a hash
        Assert.Null(SearchQuery.Parse("bench chair").Joaat); // two words name nothing

        SearchQuery words = SearchQuery.Parse("door -lod -slod");
        Assert.Single(words.Words);
        Assert.Equal(2, words.Excluded.Count);
    }

    [Fact]
    public void Names_keep_their_case_and_accents_while_matching_without_them()
    {
        var builder = new SearchSegmentBuilder(SearchKind.Text, "data.rpf", ["text_cocaine.rsc"]);
        builder.Add("Flamingos de Cocaína", 0x40, 3);
        builder.Add("Fly High,\tFlamingo 6", 0x40, 4); // a tab in a name becomes a space
        var index = new SearchIndex([builder.Build()]);

        SearchHit hit = Assert.Single(Assert.Single(index.Search(SearchQuery.Parse("COCAÍNA flamingos")).Groups).Hits);
        Assert.Equal("Flamingos de Cocaína", hit.Name);
        Assert.Equal("Fly High, Flamingo 6", Assert.Single(Assert.Single(index.Search(SearchQuery.Parse("high,")).Groups).Hits).Name);
        Assert.Equal(("text_cocaine.rsc", 3), ArchiveSearchContent.StringAt(hit.Segment, hit.Item));
    }

    [Fact]
    public void A_cancelled_search_stops()
    {
        var index = new SearchIndex([Segment(SearchKind.Model, "a_model")]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => index.Search(SearchQuery.Parse("model"), cancellationToken: cancel.Token));
    }
}

/// <summary>Where search items come from: archives' contents, the world, the cache.</summary>
public sealed class SearchSourceTests(MapWorldFixture game) : IClassFixture<MapWorldFixture>, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-search-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteContentArchive()
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            (MetaTestData.TextTableResource("Welcome home", "", "Goodbye, Vice City"), []),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("far_d", 16, 16, 1), TextureTestData.SolidBlocks("road_nm", 8, 8, 1, key: 0x1E2C9340E14A7D07)]),
        ]);
        string path = Path.Combine(_directory, "content.rpf");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void An_archive_gives_its_dictionary_textures_and_strings_and_they_are_cached()
    {
        string path = WriteContentArchive();
        using var source = new FileByteSource(path);
        ArchiveIndex index = ArchiveIndexer.Load(source, null, namer: new Angel9.Formats.Naming.ContentNamer()).Index;
        var cache = new SearchCache(Path.Combine(_directory, "cache"));

        ArchiveSearchContent content = SearchCache.LoadOrRead(source, index, cache, 1, out bool cached);
        Assert.False(cached);
        Assert.Equal((1, 1, 0), (content.Dictionaries, content.Tables, content.Failed));
        Assert.Equal(["Welcome home", "Goodbye, Vice City"], Enumerable.Range(0, content.Strings.Count).Select(content.Strings.NameAt));
        Assert.Equal(2, ArchiveSearchContent.StringAt(content.Strings, 1).Row); // the empty row is skipped, not renumbered
        Assert.Equal(["far_d", "texture_1E2C9340E14A7D07"], Enumerable.Range(0, content.Textures.Count).Select(content.Textures.NameAt)); // a keyed texture keeps no name
        Assert.Equal(0x1E2C9340E14A7D07UL, content.Textures.HashAt(1));
        Assert.Equal(1, ArchiveSearchContent.TextureAt(content.Textures, 1).Texture);

        // From the cache the second time, the same; another namer version reads again.
        ArchiveSearchContent again = SearchCache.LoadOrRead(source, index, cache, 1, out cached);
        Assert.True(cached);
        Assert.Equal(content.Strings.NameAt(1), again.Strings.NameAt(1));
        Assert.Equal(content.Textures.HashAt(1), again.Textures.HashAt(1));
        Assert.Null(cache.TryLoadContent(path, content.Stamp, namerVersion: 2));

        // A damaged file is dropped, not trusted.
        string file = Directory.GetFiles(cache.Directory).Single();
        File.WriteAllBytes(file, [.. File.ReadAllBytes(file).Take(40)]);
        Assert.Null(cache.TryLoadContent(path, content.Stamp, 1));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void The_world_summary_counts_placements_names_map_files_and_is_cached_by_stamp()
    {
        WorldSummary summary = WorldSummary.From(game.World);
        WorldSummary.Model tree = summary.Models.Single(m => m.Hash == MapTestData.Name("tree"));
        Assert.Equal((0, 2L), (tree.Entities, tree.Props));
        Assert.Equal((1, 0L), (summary.Models.Single(m => m.Hash == MapTestData.Name("bench")).Entities, summary.Models.Single(m => m.Hash == MapTestData.Name("bench")).Props));
        Assert.Equal(game.World.MapFiles.Length, summary.MapFiles.Count);

        (SearchSegment placed, SearchSegment files) = SearchSources.World(summary, Core.Naming.NameDictionary.Empty);
        var index = new SearchIndex([placed, files]);
        SearchHit bench = Assert.Single(Assert.Single(index.Search(SearchQuery.Parse("bench")).Groups).Hits);
        Assert.Equal(SearchKind.PlacedModel, bench.Kind);

        var cache = new SearchCache(Path.Combine(_directory, "world"));
        Assert.True(cache.TrySaveWorld(summary));
        WorldSummary loaded = Assert.IsType<WorldSummary>(cache.TryLoadWorld(summary.Stamps));
        Assert.Equal(summary.Models.Count, loaded.Models.Count);
        Assert.Equal(summary.MapFiles[2], loaded.MapFiles[2]);
        Assert.Null(cache.TryLoadWorld([.. summary.Stamps.Select(a => a with { Stamp = a.Stamp with { Length = a.Stamp.Length + 1 } })]));
    }

    [Fact]
    public async Task The_map_shows_a_placed_model_a_map_file_a_placement_and_a_point()
    {
        using var map = new MapViewModel(null, null, () => Core.Naming.NameDictionary.Empty, () => null);
        Assert.True(map.SetGameFolder(game.Folder));
        await map.EnsureLoadedAsync();

        map.ShowPlacedModel(MapTestData.Name("tree"), "tree");
        Assert.Equal("tree", map.SelectedModel!.Name);
        Assert.Equal(2, map.HitPoints!.Count);

        int park = Array.FindIndex(game.World.MapFiles, f => f.NameHash == MapTestData.Name("park"));
        MapFile file = game.World.MapFiles[park];
        Assert.True(map.ShowMapFile(file.NameHash, game.Archive, file.EntryOffset, "park"));
        Assert.Single(map.HitPoints!); // the bench
        Assert.Equal((file.NameHash, "park"), (map.ShownMapFile!.Value.Hash, map.ShownMapFile.Value.Name));
        Assert.False(map.ShowMapFile(0xBAD, Path.Combine(game.Folder, "other.rpf"), 1, "nothing"));

        Assert.True(map.GoToPlacement(WorldPlacement.Entity(game.Entity("bench")), fly: false));
        Assert.Equal("bench", map.Info!.Title);
        Assert.Null(map.ShownMapFile); // a selection replaces the marked file
        Assert.False(map.GoToPlacement(WorldPlacement.Entity(1_000_000), fly: false));

        map.GoToPoint(new Vector3(60, 0, float.NaN));
        Assert.Null(map.Selected);
        Assert.Equal(new Vector2(60, 0), map.SelectionPoint);
        Assert.False(map.Is3D);
    }
}

/// <summary>The palette, the way back and forward, recent items and the Related panel, in the app's view models.</summary>
public sealed class GlobalSearchAppTests : IDisposable
{
    private static readonly string HouseColour = "tw4_house_lod_ab";
    private static readonly ulong HouseKey = Murmur3.AssetKey(HouseColour);

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-palette-").FullName;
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
            Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: HouseKey, TextureHash: Joaat.HashName(HouseColour))],
        };

    /// <summary>An archive with a house, a texture dictionary and a text table, and a pool beside it with the house's colour.</summary>
    private async Task<(MainViewModel Main, string Archive, long[] Offsets)> OpenGame()
    {
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Drawable(House()),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("far_d", 16, 16, 1)]),
            (MetaTestData.TextTableResource("Welcome to Leonida", "Goodbye"), []),
        ]);
        string archive = Path.Combine(_directory, "levels.rpf");
        File.WriteAllBytes(archive, bytes);
        File.WriteAllBytes(
            Path.Combine(_directory, "maps.ttpf"),
            TextureTestData.BuildPool([new TextureTestData.PoolTexture(TextureTestData.SolidBlocks(null, 16, 16, 1, key: HouseKey), Page: 16)]));

        var main = new MainViewModel(cache: null);
        _open.Add(main);
        main.OpenFiles([archive]);
        await WaitFor(() => main.Usage.Index.ModelCount == 1 && main.Usage.Pools.Count == 1 && !main.Usage.IsBuilding);
        await WaitFor(() =>
        {
            IReadOnlyDictionary<SearchKind, int> kinds = main.SearchIndex.Index.CountByKind();
            return !main.SearchIndex.IsBuilding && kinds.ContainsKey(SearchKind.Model) && kinds.ContainsKey(SearchKind.PoolTexture) && kinds.ContainsKey(SearchKind.Text);
        });
        return (main, archive, offsets);
    }

    [Fact]
    public async Task The_palette_finds_everything_open_and_goes_there()
    {
        (MainViewModel main, string archive, long[] offsets) = await OpenGame();
        IReadOnlyDictionary<SearchKind, int> kinds = main.SearchIndex.Index.CountByKind();
        Assert.Equal((1, 1, 1, 2, 3), (kinds[SearchKind.Model], kinds[SearchKind.PoolTexture], kinds[SearchKind.DictionaryTexture], kinds[SearchKind.Text], kinds[SearchKind.Entry]));
        Assert.Contains("1 models", main.SearchIndex.StatusText, StringComparison.Ordinal);

        SearchPaletteViewModel palette = main.Palette;
        palette.Open("tw4_house");
        await palette.Searching;
        Assert.True(palette.IsOpen);
        PaletteItemRow first = Assert.IsType<PaletteItemRow>(palette.SelectedRow);
        Assert.Equal(("tw4_house_lod", "tw4_house", "_lod"), (first.Name, first.Match, first.After));
        Assert.Equal(["Models", "Textures", "Files", "Hashes"], palette.Rows.OfType<PaletteHeaderRow>().Select(h => h.Title));

        // Tab goes to the next group; Enter on the texture shows it in its pool and closes the palette.
        palette.NextGroup();
        Assert.Equal(SearchGroup.Textures, palette.SelectedRow!.Group);
        Assert.Equal("pool texture · " + Path.GetFileName(_directory) + "/maps #000000", ((PaletteItemRow)palette.SelectedRow).Context);
        await palette.ActivateAsync();
        Assert.False(palette.IsOpen);
        Assert.Equal(HouseKey, main.SelectedFile!.TexturePreview.SelectedTexture!.Info.AssetKey);

        // A string opens its table in the Text tab and asks the view to select it.
        TextTarget? revealed = null;
        main.Navigator.TextRevealRequested += (_, target) => revealed = target;
        palette.Open("leonida");
        await palette.Searching;
        await palette.ActivateAsync();
        Assert.Equal(("Welcome to Leonida", 0), (revealed!.Text, revealed.Row));
        Assert.Equal((int)PreviewTab.Text, main.SelectedFile!.PreviewTabIndex);
        Assert.Equal(offsets[2], main.SelectedFile.SelectedEntry!.Entry.Offset);

        // A dictionary's texture opens with it selected.
        palette.Open("far_d");
        await palette.Searching;
        Assert.IsType<DictionaryTextureTarget>(((PaletteItemRow)palette.SelectedRow!).Target);
        await palette.ActivateAsync();
        Assert.Equal("far_d", main.SelectedFile!.TexturePreview.SelectedTexture!.Name);
        Assert.Equal((int)PreviewTab.Textures, main.SelectedFile.PreviewTabIndex);

        // Empty, the palette lists where you went, newest first.
        palette.Open(string.Empty);
        Assert.Equal(["far_d", "Welcome to Leonida", HouseColour], palette.Rows.OfType<PaletteItemRow>().Select(r => r.Name));
    }

    [Fact]
    public async Task Show_all_coordinates_hashes_and_the_keys_of_the_palette()
    {
        (MainViewModel main, _, _) = await OpenGame();
        SearchPaletteViewModel palette = main.Palette;

        // "Show all" shows one group whole; Escape goes back to every group, then closes.
        palette.Open("rsc");
        await palette.Searching;
        PaletteMoreRow? more = palette.Rows.OfType<PaletteMoreRow>().FirstOrDefault();
        Assert.Null(more); // three files fit
        SearchResults? results = palette.LastResults;
        Assert.Equal(3, results!.Groups.Single(g => g.Group == SearchGroup.Files).Count);
        await palette.ActivateAsync(new PaletteMoreRow("all", back: false) { Group = SearchGroup.Files });
        Assert.Equal(SearchGroup.Files, palette.ExpandedGroup);
        await palette.Searching;
        Assert.IsType<PaletteMoreRow>(palette.Rows[0]);
        palette.Escape();
        Assert.Null(palette.ExpandedGroup);
        Assert.True(palette.IsOpen);
        palette.Escape();
        Assert.False(palette.IsOpen);

        // Arrows skip titles and stop at the ends.
        palette.Open("tw4_house");
        await palette.Searching;
        PaletteRow top = palette.SelectedRow!;
        palette.Move(-1);
        Assert.Same(top, palette.SelectedRow);
        palette.Move(1);
        Assert.NotSame(top, palette.SelectedRow);
        Assert.True(palette.SelectedRow!.IsSelectable);
        palette.Move(100);
        Assert.IsType<PaletteCommandRow>(palette.SelectedRow); // the hashes, last

        // Coordinates: only the way there.
        palette.Open("1200, -800, 35");
        Assert.Equal(new CoordinatesTarget(1200, -800, 35), ((PaletteItemRow)palette.SelectedRow!).Target);
        Assert.Single(palette.Rows.OfType<PaletteItemRow>());

        // A hash typed as a number finds the texture by its key.
        palette.Open($"0x{HouseKey:X16}");
        await palette.Searching;
        PaletteItemRow byKey = Assert.Single(palette.Rows.OfType<PaletteItemRow>());
        Assert.EndsWith("its hash matches", byKey.Context, StringComparison.Ordinal);

        // The hashes row copies.
        string? copied = null;
        palette.CopyRequested += (_, text) => copied = text;
        palette.Open("tw4_house");
        await palette.Searching;
        await palette.ActivateAsync(palette.Rows.OfType<PaletteCommandRow>().Single());
        Assert.Contains($"0x{Joaat.HashName("tw4_house"):X8}", copied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Back_returns_to_where_you_were_and_forward_undoes_it()
    {
        (MainViewModel main, string archive, long[] offsets) = await OpenGame();
        Navigator navigator = main.Navigator;
        OpenedFileViewModel file = main.SelectedFile!;
        Assert.False(navigator.CanGoBack);

        // By hand: the texture dictionary. Then a jump to the house.
        file.SelectEntryAt(offsets[1]);
        await file.ShowTabAsync(PreviewTab.Textures);
        NavTarget? here = navigator.Locate();
        Assert.IsType<DictionaryTextureTarget>(here);
        Assert.True(await navigator.GoAsync(new ModelTarget(archive, offsets[0], 0, "tw4_house_lod")));
        Assert.Equal(offsets[0], file.SelectedEntry!.Entry.Offset);
        Assert.True(navigator.CanGoBack);
        Assert.False(navigator.CanGoForward);
        Assert.Contains("far_d", navigator.BackTip, StringComparison.Ordinal);

        await navigator.BackAsync();
        Assert.Equal(offsets[1], main.SelectedFile!.SelectedEntry!.Entry.Offset);
        Assert.Equal((int)PreviewTab.Textures, main.SelectedFile.PreviewTabIndex);
        Assert.True(navigator.CanGoForward);
        Assert.False(navigator.CanGoBack);

        await navigator.ForwardAsync();
        Assert.Equal(offsets[0], main.SelectedFile!.SelectedEntry!.Entry.Offset);
        Assert.IsType<ModelTarget>(navigator.Locate());

        // A new jump clears Forward; the recent list has each place once, newest first.
        await navigator.GoAsync(new EntryTarget(archive, offsets[2], "table", EntryCategory.Text));
        Assert.False(navigator.CanGoForward);
        await navigator.GoAsync(new ModelTarget(archive, offsets[0], 0, "tw4_house_lod"));
        Assert.Equal(["tw4_house_lod", "table"], navigator.Recent.Select(t => t.Title));
    }

    [Fact]
    public async Task Related_lists_a_textures_models_and_a_models_textures()
    {
        (MainViewModel main, string archive, long[] offsets) = await OpenGame();
        RelatedViewModel related = main.Related;
        related.Refresh();
        Assert.False(related.HasSubject);

        await main.Navigator.GoAsync(new PoolTextureTarget(HouseKey, HouseColour, null));
        related.Refresh();
        await related.Updating;
        Assert.IsType<PoolTextureTarget>(related.Subject);
        RelatedSection users = Assert.Single(related.Sections);
        Assert.Equal("Used by 1 model", users.Title);
        RelatedLink house = Assert.Single(users.Links);
        Assert.Equal(new ModelTarget(archive, offsets[0], 0, "tw4_house_lod"), house.Target);

        // Following the link: the model, and its texture in the pool.
        await related.OpenAsync(house);
        related.Refresh();
        await related.Updating;
        Assert.IsType<ModelTarget>(related.Subject);
        RelatedSection textures = related.Sections[0];
        Assert.Equal("Textures (1)", textures.Title);
        Assert.Equal(new PoolTextureTarget(HouseKey, HouseColour, Path.GetFileName(_directory) + "/maps #000000"), Assert.Single(textures.Links).Target);

        // A string's table.
        await main.Navigator.GoAsync(new EntryTarget(archive, offsets[2], "table", EntryCategory.Text));
        related.Refresh();
        await related.Updating;
        Assert.Equal("No links", Assert.Single(related.Sections).Title);
    }

    [Fact]
    public void Recent_items_are_kept_with_their_kind()
    {
        string path = Path.Combine(_directory, "recent-items.json");
        var store = new RecentItemStore(path);
        NavTarget[] items =
        [
            new ModelTarget("a.rpf", 0x10, 2, "house"),
            new PoolTextureTarget(0x1234, null, "maps/x #000001"),
            new PlacementTarget(true, 99, 3, "tree", 1, 2, 3),
            new CoordinatesTarget(1, 2, null),
            new ClipTarget("anim.rpf", 0x40, "dict", "idle"),
        ];
        Assert.True(store.Save(items));
        Assert.Equal(items, store.Load());

        File.WriteAllText(path, "{ not json");
        Assert.Empty(store.Load());
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime timeout = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "timed out");
            await Task.Delay(20);
        }
    }
}
