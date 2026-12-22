using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.App.ViewModels.Search;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Formats.Physics;
using Angel9.Formats.Search;

namespace Angel9.Tests;

/// <summary>The overview, the palette's commands, collision in search, the layout settings and the settings window's model.</summary>
public sealed class UxPassTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-ux-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        foreach (IDisposable item in Enumerable.Reverse(_open))
        {
            item.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A game folder: levels.rpf with a model, a texture dictionary and a text table, and one pool.</summary>
    private async Task<(MainViewModel Main, string Folder, string Archive)> OpenGame()
    {
        string game = Path.Combine(_directory, "game");
        string pools = Path.Combine(game, "data", "ttdb", "maps");
        Directory.CreateDirectory(pools);
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Drawable(new SyntheticDrawable("tw4_house_lod.#dr", [ModelTestData.One(ModelTestData.Grid(2))])
            {
                Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: 0x1234, TextureHash: Joaat.HashName("tw4_house_lod_ab"))],
            }),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("far_d", 16, 16, 1)]),
            (MetaTestData.TextTableResource("Welcome to Leonida"), []),
        ]);
        string archive = Path.Combine(game, "levels.rpf");
        File.WriteAllBytes(archive, bytes);
        File.WriteAllBytes(
            Path.Combine(pools, "ttdb_maps_0_0.ttpf"),
            TextureTestData.BuildPool([new TextureTestData.PoolTexture(TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x1234), Page: 16)]));

        var main = new MainViewModel(cache: null);
        _open.Add(main);
        main.OpenFolder(game);
        await WaitFor(() => main.Files.All(f => f.Index is not null) && main.Usage.Index.ModelCount == 1 && !main.Usage.IsBuilding && main.Usage.Pools.Count == 1);
        await WaitFor(() => !main.SearchIndex.IsBuilding && main.SearchIndex.Index.CountByKind().ContainsKey(SearchKind.Model));
        return (main, game, archive);
    }

    [Fact]
    public async Task A_game_folder_opens_on_an_overview_of_what_it_holds()
    {
        (MainViewModel main, string folder, string archive) = await OpenGame();
        Assert.True(main.IsHomeShown);
        Assert.Null(main.SelectedFile);
        Assert.Equal("game – Angel9", main.WindowTitle);
        Assert.IsType<HomeTarget>(main.Navigator.Locate());

        HomeViewModel home = main.Home;
        home.Refresh();
        Assert.Equal(("game", folder), (home.Title, home.Subtitle));
        Assert.StartsWith("1 archive · ", home.Totals, StringComparison.Ordinal);
        Assert.Contains("1 texture pool · ", home.Totals, StringComparison.Ordinal);
        Assert.Contains("1 texture", home.Totals, StringComparison.Ordinal);

        // What it holds, by kind, with where each is.
        HomeKindRow models = home.Kinds.Single(k => k.Title == "Models");
        Assert.Equal(("1", "levels.rpf"), (models.Count, models.Places.Single().Title));
        HomeKindRow textures = home.Kinds.Single(k => k.Title == "Textures");
        Assert.Equal("2", textures.Count); // one in the pool, one dictionary
        Assert.Equal(["All texture pools", "levels.rpf"], textures.Places.Select(p => p.Title));
        Assert.Contains(home.Kinds, k => k.Title == "Text and XML");
        Assert.Contains(home.Kinds, k => k.Title == "Map placements"); // levels.rpf makes it a game

        // The ways in, and the background work, done.
        Assert.Equal(["Map", "Search everything", "Texture pools", "Models"], home.Tiles.Select(t => t.Title));
        Assert.True(home.Tiles.Single(t => t.Title == "Map").IsEnabled);
        Assert.Equal(HomeWorkState.Done, home.Work.Single(w => w.Title == "Archives").State);
        Assert.Equal(HomeWorkState.Done, home.Work.Single(w => w.Title == "Texture usage").State);
        Assert.Equal(HomeWorkState.Done, home.Work.Single(w => w.Title == "Search index").State);
        Assert.Contains(home.Work, w => w.Title == "Map world" && w.HasAction);
        Assert.Equal(0, home.Running);
        Assert.Equal(string.Empty, home.WorkSummary); // nothing runs, so the status bar says nothing

        // A way in shows the category, with its first entry in the tab that suits it.
        HomeTile modelsTile = home.Tiles.Single(t => t.Title == "Models");
        Assert.Equal(new OpenCategoryAction(archive, EntryCategory.Models), modelsTile.Action);
        await main.Navigator.GoAsync(HomeTarget.Instance); // as the window's Overview does, so Back returns
        await home.OpenAsync(modelsTile.Action);
        Assert.False(main.IsHomeShown);
        Assert.Equal(("levels.rpf", EntryCategory.Models), (main.SelectedFile!.Name, main.SelectedFile.Category));
        Assert.Equal(EntryCategory.Models, main.SelectedFile.SelectedEntry!.Entry.Category);
        Assert.Equal((int)PreviewTab.Model, main.SelectedFile.PreviewTabIndex);
        Assert.Equal("levels.rpf – Angel9", main.WindowTitle);

        // Back returns to the overview, which is never a recent item.
        Assert.True(main.Navigator.CanGoBack);
        await main.Navigator.BackAsync();
        Assert.True(main.IsHomeShown);
        Assert.DoesNotContain(main.Navigator.Recent, t => t is HomeTarget);

        // Home on nothing open shows nothing: the welcome screen stands instead.
        var empty = new MainViewModel(cache: null);
        _open.Add(empty);
        empty.ShowHome();
        Assert.False(empty.IsHomeShown);
    }

    [Fact]
    public void Running_passes_say_about_how_long_is_left()
    {
        DateTime start = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.Null(HomeViewModel.Remaining((start, 10), 30, start.AddSeconds(2))); // too early to say
        Assert.Null(HomeViewModel.Remaining((start, 10), 11, start.AddSeconds(30))); // too little done
        Assert.Equal("about 35 s left", HomeViewModel.Remaining((start, 10), 30, start.AddSeconds(10)));
        Assert.Equal("about 3 min left", HomeViewModel.Remaining((start, 0), 20, start.AddSeconds(40)));
        Assert.Equal("a few seconds left", HomeViewModel.Remaining((start, 0), 90, start.AddSeconds(45)));
    }

    [Fact]
    public void The_map_panels_fold_away_left_first_when_the_window_is_narrow()
    {
        var layout = new UiSettings();
        Assert.Equal((true, true), layout.MapPanelsFor(1400));
        Assert.Equal((false, true), layout.MapPanelsFor(1000)); // 1000 − 260 − 320 leaves less than the view needs
        Assert.Equal((false, false), layout.MapPanelsFor(700));

        layout.MapLeftShown = false;
        Assert.Equal((false, true), layout.MapPanelsFor(1400));

        // Saved where they were loaded from, never anywhere else.
        string path = Path.Combine(_directory, "ui.json");
        UiSettings loaded = UiSettings.Load(path);
        loaded.MapRightWidth = 400;
        loaded.SidebarWidth = 10; // clamped
        Assert.True(loaded.Save());
        UiSettings again = UiSettings.Load(path);
        Assert.Equal((400, 180, true), (again.MapRightWidth, again.SidebarWidth, again.MapLeftShown));
    }

    private sealed class Shell : IShellActions
    {
        public List<string> Calls { get; } = [];

        public Task OpenFilesAsync() => Call("open files");

        public Task OpenFolderAsync() => Call("open folder");

        public Task ExportModelAsync(bool glb) => Call(glb ? "export glb" : "export obj");

        public Task ExportEntriesAsync(bool all) => Call(all ? "export all" : "export selected");

        public Task ShowSettingsAsync() => Call("settings");

        public void ToggleShortcuts() => Calls.Add("shortcuts");

        public void ToggleLargerView() => Calls.Add("larger view");

        public Task AddNameListsAsync() => Call("add names");

        public Task RevealFolderAsync(string path) => Call("reveal " + path);

        public void ShowGpuBenchmark() => Calls.Add("benchmark");

        public Task ShowAboutAsync() => Call("about");

        public void SetZoom(double zoom) => Calls.Add($"zoom {zoom}");

        public void SetTheme(string theme) => Calls.Add("theme " + theme);

        private Task Call(string what)
        {
            Calls.Add(what);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_palette_runs_commands_as_well_as_finding_things()
    {
        (MainViewModel main, _, _) = await OpenGame();
        var shell = new Shell();
        SearchPaletteViewModel palette = main.Palette;
        palette.Commands = ShellCommands.Create(main, shell);
        palette.CommandFromQuery = query => ShellCommands.FromQuery(main, query);

        // > lists commands only; those that cannot be done now are left out.
        palette.Open(">");
        Assert.All(palette.Rows.Where(r => r.IsSelectable), r => Assert.IsType<PaletteActionRow>(r));
        string[] titles = [.. palette.Rows.OfType<PaletteActionRow>().Select(r => r.Title)];
        Assert.Contains("Show the map", titles);
        Assert.Contains("Show collision on the map", titles);
        Assert.Contains("Hide HD entities on the map", titles); // acronyms keep their capitals
        Assert.Contains("Hide props on the map", titles);
        Assert.DoesNotContain("Export the shown model as GLB…", titles); // no model shown
        Assert.DoesNotContain(titles, t => t.StartsWith("Fly to ", StringComparison.Ordinal)); // the map is not read

        // A switch says whether it is on.
        PaletteActionRow collision = palette.Rows.OfType<PaletteActionRow>().Single(r => r.Title == "Show collision on the map");
        Assert.Equal("off", collision.Context);

        // Typed words: a command named so comes first; others follow the search results.
        palette.Open("settings");
        await palette.Searching;
        Assert.Equal("Settings…", Assert.IsType<PaletteActionRow>(palette.SelectedRow).Title);
        await palette.ActivateAsync();
        Assert.False(palette.IsOpen);
        Assert.Equal(["settings"], shell.Calls);

        palette.Open("house");
        await palette.Searching;
        Assert.IsType<PaletteItemRow>(palette.SelectedRow); // no command is named so
        palette.Open("keyboard");
        await palette.Searching;
        await palette.ActivateAsync();
        Assert.Equal("shortcuts", shell.Calls[^1]);

        // The Related switch flips.
        bool related = main.ShowRelated;
        palette.Open(">related");
        await palette.ActivateAsync();
        Assert.Equal(!related, main.ShowRelated);

        // A time of day typed as such.
        Assert.Equal("Set the time of day to 14:30", ShellCommands.FromQuery(main, "14:30")!.Title);
        Assert.Equal("Set the time of day to 06:00", ShellCommands.FromQuery(main, "time 6")!.Title);
        Assert.Null(ShellCommands.FromQuery(main, "14")); // a number alone is a search
        Assert.Null(ShellCommands.FromQuery(main, "25:00"));
        palette.Open("time 21");
        await palette.Searching;
        Assert.Equal("Set the time of day to 21:00", Assert.IsType<PaletteActionRow>(palette.SelectedRow).Title);
        Assert.Contains("Commands only", palette.StatusText, StringComparison.Ordinal);
        palette.Close();
    }

    [Fact]
    public void Commands_match_words_and_titles()
    {
        var command = new PaletteCommand("Show the map", "map, world, 2d", () => Task.CompletedTask);
        Assert.Equal(2, command.Match("show", PaletteCommand.Split("show")));
        Assert.Equal(2, command.Match("map", PaletteCommand.Split("map"))); // a keyword starts with it
        Assert.Equal(1, command.Match("the w", PaletteCommand.Split("the w")));
        Assert.Equal(0, command.Match("collision", PaletteCommand.Split("collision")));
        Assert.Equal(["show", "the", "map"], PaletteCommand.Split("Show the map…"));
        Assert.Equal("props", ShellCommands.LowerFirst("Props"));
        Assert.Equal("LOD stand-ins", ShellCommands.LowerFirst("LOD stand-ins"));
    }

    [Fact]
    public void Collision_bounds_and_navmesh_tiles_are_found_by_their_labels()
    {
        string archive = Path.Combine(_directory, "levels.rpf");
        var catalogue = new PhysicsCatalogue(
            archive,
            new FileStamp(1, DateTime.UtcNow),
            [
                new PhysicsItem(0x1000, PhysicsKind.Bounds, new Vector3(-1500, 400, 0), new Vector3(-1454, 416, 30), 3, 0),
                new PhysicsItem(0x2000, PhysicsKind.NavMesh, new Vector3(0, 0, 0), new Vector3(128, 128, 10), 40, (260 * 512) + 250),
                new PhysicsItem(0x3000, PhysicsKind.RayTracingBvh, default, default, 0, 0),
            ]);

        SearchSegment segment = SearchSources.Physics(catalogue);
        Assert.Equal(2, segment.Count); // the ray-tracing BVH has no label
        var index = new SearchIndex([segment]);

        SearchHit hit = index.Search(SearchQuery.Parse("collision_m1477")).Groups.Single().Hits.Single();
        (NavTarget target, string name, string context) = SearchTargets.Describe(hit);
        EntryTarget entry = Assert.IsType<EntryTarget>(target);
        Assert.Equal(("collision_m1477_408", EntryCategory.Collisions, 0x1000L, PreviewTab.Model), (name, entry.Category, entry.Offset, entry.Tab));
        Assert.StartsWith("Collision bounds · levels.rpf", context, StringComparison.Ordinal);

        SearchHit tile = index.Search(SearchQuery.Parse("navmesh 250")).Groups.Single().Hits.Single();
        Assert.Equal(EntryCategory.Navigation, Assert.IsType<EntryTarget>(SearchTargets.Describe(tile).Target).Category);

        // By hash too, as entries with labels are.
        Assert.Single(index.Search(SearchQuery.Parse($"0x{Joaat.HashName("collision_m1477_408"):x8}")).Groups);
    }

    [Fact]
    public async Task Settings_change_the_app_at_once_and_say_what_the_data_folders_hold()
    {
        (MainViewModel main, _, _) = await OpenGame();
        string data = Path.Combine(_directory, "data");
        Directory.CreateDirectory(Path.Combine(data, "scan-cache"));
        File.WriteAllBytes(Path.Combine(data, "scan-cache", "a.bin"), new byte[2048]);
        UiSettings layout = UiSettings.Load(Path.Combine(_directory, "ui.json"));
        var settings = new SettingsViewModel(main, layout, data);
        await settings.Measuring;

        Assert.Equal("2 KiB", settings.Folders.Single(f => f.Name == "Scan cache").Size);
        Assert.Equal("none yet", settings.Folders.Single(f => f.Name == "World").Size);
        Assert.Equal("2 KiB in all", settings.TotalText);

        settings.ModelsAsObj = true;
        Assert.False(main.ExportModelsAsGlb);
        settings.TexturesAsDds = true;
        Assert.False(main.ExportTexturesAsPng);

        settings.MapLeftShown = false;
        settings.LargerView = true;
        Assert.False(UiSettings.Load(layout.FilePath).MapLeftShown); // kept
        settings.ResetLayout();
        Assert.True(layout.MapLeftShown);
        Assert.False(layout.PreviewExpanded);
        Assert.Equal(UiSettings.DefaultSidebarWidth, layout.SidebarWidth);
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
