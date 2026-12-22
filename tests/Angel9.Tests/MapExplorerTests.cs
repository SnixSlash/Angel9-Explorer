using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.Formats.World;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Angel9.Render.World;

namespace Angel9.Tests;

/// <summary>
/// A small synthetic game for the map explorer: a building with its LOD stand-in, a bench on its
/// own, trees in a batch with an imposter rung at the same spots, a crate whose stand-in is a
/// "_batchlod" prop, and models for all of them.
/// </summary>
public sealed class MapWorldFixture : IDisposable
{
    public MapWorldFixture()
    {
        Folder = Directory.CreateTempSubdirectory("angel9-map-").FullName;
        SyntheticDrawable Model(string name) => new($"{name}.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        (byte[], byte[])[] resources =
        [
            MapTestData.MapFile("town_lod", null, [new MapEntity("block_lod", new Vector3(0, 0, 0), Quaternion.Identity, LodLevel: 1, NumChildren: 1, ChildLodDistance: 150, LodDistance: 500)]),
            MapTestData.MapFile("town_hd", "town_lod", [new MapEntity("block", new Vector3(2, 0, 0), Quaternion.Identity, LodLevel: 0, ParentIndex: 0, LodDistance: 120)]),
            MapTestData.MapFile("park", null, [new MapEntity("bench", new Vector3(60, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f), LodLevel: 5, LodDistance: 80)]),
            MapTestData.MapFile(
                "woods",
                null,
                [],
                batches:
                [
                    new MapBatch("tree", [(new Vector3(200, 0, 0), 0, Vector3.One), (new Vector3(210, 0, 0), 1, Vector3.One)], LodLevel: 0, LodDistance: 100),
                    new MapBatch("tree_imposter", [(new Vector3(200, 0, 0), 0, Vector3.One), (new Vector3(210, 0, 0), 1, Vector3.One)], LodLevel: 1, LodDistance: 400),
                ]),
            MapTestData.MapFile(
                "props_lod",
                null,
                [new MapEntity("marker", new Vector3(520, 0, 0), Quaternion.Identity, LodLevel: 5, LodDistance: 10)],
                batches: [new MapBatch("crate_batchlod", [(new Vector3(500, 0, 0), 0, Vector3.One)], LodLevel: 1, LodDistance: 300)]),
            MapTestData.MapFile("props_hd", null, [new MapEntity("crate", new Vector3(500, 0, 0), Quaternion.Identity, LodLevel: 0, ParentIndex: 1, ParentInstance: 0, LodDistance: 50)]),
            MapTestData.TypesFile(
                "town_types",
                [
                    new MapArchetype("block", 120, new Vector3(-5), new Vector3(5)),
                    new MapArchetype("block_lod", 500, new Vector3(-6), new Vector3(6)),
                    new MapArchetype("bench", 80, new Vector3(-1, -0.5f, 0), new Vector3(1, 0.5f, 1)),
                    new MapArchetype("tree", 100, new Vector3(-2), new Vector3(2)),
                    new MapArchetype("tree_imposter", 400, new Vector3(-2), new Vector3(2)),
                    new MapArchetype("crate_batchlod", 300, -Vector3.One, Vector3.One),
                    new MapArchetype("crate", 50, -Vector3.One, Vector3.One),
                ]),
            ModelTestData.Drawable(Model("block")),
            ModelTestData.Drawable(Model("block_lod")),
            ModelTestData.Drawable(Model("bench")),
            ModelTestData.Drawable(Model("tree")),
            ModelTestData.Drawable(Model("tree_imposter")),
            ModelTestData.Drawable(Model("crate_batchlod")),
            ModelTestData.Drawable(Model("crate")),
        ];
        Archive = Path.Combine(Folder, "levels.rpf");
        File.WriteAllBytes(Archive, MapTestData.Archive(resources));
        World = WorldIndexBuilder.Build([Archive], scanCache: null);
    }

    public string Folder { get; }

    public string Archive { get; }

    public WorldIndex World { get; }

    public int Entity(string name) => Assert.Single(World.EntitiesOfArchetype(MapTestData.Name(name)).ToArray());

    public int Batch(string name) => Array.FindIndex(World.Batches, b => b.ArchetypeHash == MapTestData.Name(name));

    public void Dispose()
    {
        World.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}

/// <summary>The map explorer's logic on a synthetic world: LOD windows, streaming, the 2D map, search and the inspector.</summary>
public sealed class MapExplorerTests(MapWorldFixture game) : IClassFixture<MapWorldFixture>
{
    private WorldIndex World => game.World;

    [Fact]
    public void Placements_are_drawn_inside_their_LOD_windows()
    {
        var selector = new WorldLodSelector(World, World.ReadInstances);
        var selection = new LodSelection();

        // Near the building: it replaces its stand-in; the bench is within its 80 m; the trees' far
        // rung starts where the near one (100 m) ends, so only the imposters show from 200 m.
        selector.Select(new Vector3(2, -10, 5), 1, null, selection);
        Assert.Contains(game.Entity("block"), selection.Entities);
        Assert.DoesNotContain(game.Entity("block_lod"), selection.Entities);
        Assert.Contains(game.Entity("bench"), selection.Entities);
        int trees = game.Batch("tree"), imposters = game.Batch("tree_imposter");
        Assert.DoesNotContain(selection.Props, p => p.Batch == trees);
        Assert.Equal(2, selection.Props.Count(p => p.Batch == imposters));

        // Among the trees: the detailed rung, not the imposters.
        selector.Select(new Vector3(205, -10, 5), 1, null, selection);
        Assert.Equal(2, selection.Props.Count(p => p.Batch == trees));
        Assert.DoesNotContain(selection.Props, p => p.Batch == imposters);

        // Far from the town: only the stand-in, and a smaller bias draws less.
        selector.Select(new Vector3(0, -300, 5), 1, null, selection);
        Assert.Equal([game.Entity("block_lod")], selection.Entities);
        selector.Select(new Vector3(2, -10, 5), 0.5f, null, selection);
        Assert.DoesNotContain(game.Entity("bench"), selection.Entities); // 58 m is past 0.5 × 80 m
    }

    [Fact]
    public void A_stand_in_stays_until_what_replaces_it_can_be_drawn()
    {
        var selector = new WorldLodSelector(World, World.ReadInstances);
        var selection = new LodSelection();
        uint block = MapTestData.Name("block"), crate = MapTestData.Name("crate");

        selector.Select(new Vector3(2, -10, 5), 1, hash => hash != block, selection);
        Assert.Contains(game.Entity("block"), selection.Entities);
        Assert.Contains(game.Entity("block_lod"), selection.Entities); // held: the building is still loading
        Assert.Equal(1, selection.HeldStandIns);

        // The crate's stand-in is a prop of a "_batchlod" batch.
        int batchLod = game.Batch("crate_batchlod");
        long prop = World.Batches[batchLod].FirstInstance;
        Assert.Equal([game.Entity("crate")], selector.ChildrenOf(prop).ToArray());
        selector.Select(new Vector3(500, -5, 2), 1, null, selection);
        Assert.Contains(game.Entity("crate"), selection.Entities);
        Assert.DoesNotContain(selection.Props, p => p.Batch == batchLod);
        selector.Select(new Vector3(500, -5, 2), 1, hash => hash != crate, selection);
        Assert.Contains(selection.Props, p => p.Batch == batchLod);
    }

    [Fact]
    public void The_streamer_fills_the_scene_and_maps_instances_back_to_placements()
    {
        using var archives = new FileWorldArchives(World, null);
        var loader = new WorldModelLoader(World, archives, null);
        using var streamer = new WorldStreamer(World, loader, loaderThreads: 1);
        streamer.Highlight = WorldPlacement.Entity(game.Entity("block"));
        streamer.UpdateNow(new Vector3(2, -10, 5));

        SceneSnapshot snapshot = streamer.Scene.Snapshot();
        Assert.True(snapshot.Instances.Length >= 4); // building, bench, two imposters
        var tag = Assert.IsType<WorldSetTag>(snapshot.Tag);
        Assert.Equal(snapshot.Instances.Length, tag.Origins.Length);
        Assert.Equal(WorldPlacement.Entity(game.Entity("block")), tag.Origins[snapshot.Highlight]);

        // Every instance sits where its placement is.
        for (int i = 0; i < snapshot.Instances.Length; i++)
        {
            WorldPlacement origin = tag.Origins[i];
            Vector3 expected = origin.IsProp ? World.ReadInstances(origin.Batch)[origin.Index - World.Batches[origin.Batch].FirstInstance].Position : World.Entities[(int)origin.Index].Position;
            InstanceData instance = snapshot.Instances[i];
            Assert.Equal(expected, new Vector3(instance.Row0.W, instance.Row1.W, instance.Row2.W));
        }

        var pick = new PickResult(snapshot, snapshot.Highlight, 10, Vector3.Zero);
        Assert.Equal(WorldPlacement.Entity(game.Entity("block")), WorldStreamer.PlacementOf(pick));
        Assert.Equal(new Vector4(0x10 / 255f, 0x20 / 255f, 0x30 / 255f, 1), WorldStreamer.TintOf(0xFF102030));
        Assert.Equal(Vector4.One, WorldStreamer.TintOf(5)); // a palette number, not a colour
    }

    [Fact]
    public void World_models_load_with_their_levels_and_switch_distances()
    {
        using var archives = new FileWorldArchives(World, null);
        var loader = new WorldModelLoader(World, archives, null);
        DrawableRef drawable = World.DrawableOf(game.Entity("block"))!.Value;

        ArchetypeContent content = loader.Load(drawable, "block", CancellationToken.None);

        Assert.Single(content.Mesh.Lods);
        Assert.Equal(1, content.Mesh.Lods[0].TriangleCount);
        Assert.Empty(content.Mesh.Edges); // no wireframe in the world
        Assert.Equal([float.PositiveInfinity], content.LodDistances!);
        Assert.Equal(1, loader.Loaded.Count);

        float[] distances = WorldModelLoader.SwitchDistances(10, [10000, 1000, 100]);
        Assert.True(distances[0] < distances[1]);
        Assert.Equal(float.PositiveInfinity, distances[^1]);
    }

    [Fact]
    public void The_2D_map_draws_placements_and_finds_what_was_clicked()
    {
        var raster = new MapRaster(World);
        var view = new MapView(2, 0, 0.5, 64, 64);
        uint[] pixels = new uint[64 * 64];

        raster.Render(view, MapStyle.Lod, MapLayers.All, pixels);
        Assert.NotEqual(MapRaster.Background, pixels[(32 * 64) + 32]); // the building
        Assert.Equal(MapRaster.Background, pixels[0]); // 15 m away from anything

        raster.Render(view, MapStyle.Density, MapLayers.Detailed, pixels);
        Assert.NotEqual(MapRaster.Background, pixels[(32 * 64) + 32]);
        raster.Render(new MapView(205, 0, 0.5, 64, 64), MapStyle.Height, MapLayers.Props, pixels, World.ReadInstances);
        Assert.Contains(pixels, p => p != MapRaster.Background);

        // The building's footprint wins over its bigger stand-in's; off to the side there is nothing.
        Assert.Equal(WorldPlacement.Entity(game.Entity("block")), raster.HitTest(view, 32, 32, MapLayers.All));
        Assert.Equal(WorldPlacement.Entity(game.Entity("block_lod")), raster.HitTest(view, 32, 32, MapLayers.Lod));
        Assert.Null(raster.HitTest(new MapView(1000, 1000, 0.5, 64, 64), 32, 32, MapLayers.All));

        // A prop picked when zoomed in.
        WorldPlacement? tree = raster.HitTest(new MapView(200, 0, 0.5, 64, 64), 32, 32, MapLayers.Props, readBatch: World.ReadInstances);
        Assert.Equal(game.Batch("tree"), tree!.Value.Batch); // the detailed rung over the imposter at the same spot

        Vector2[] footprint = raster.Footprint(game.Entity("bench"));
        Assert.Equal(4, footprint.Length);
        Assert.Equal(new Vector2(60, 0), (footprint[0] + footprint[2]) / 2, new Vector2Comparer(1e-3f)); // the bounds are centred in XY
    }

    [Fact]
    public void Map_views_zoom_about_the_pointer_and_pan_with_it()
    {
        var view = new MapView(100, 200, 2, 800, 600);
        (double x, double y) = view.ToWorld(600, 100);
        Vector2 back = view.ToScreen(x, y);
        Assert.Equal(new Vector2(600, 100), back, new Vector2Comparer(1e-3f));
        Assert.True(y > 200, "north is up");

        MapView zoomed = view.ZoomAbout(2, 600, 100);
        Assert.Equal(1, zoomed.MetresPerPixel);
        Assert.Equal(new Vector2(600, 100), zoomed.ToScreen(x, y), new Vector2Comparer(1e-3f));

        MapView panned = view.Pan(10, 20);
        Assert.Equal(new Vector2(610, 120), panned.ToScreen(x, y), new Vector2Comparer(1e-3f));

        MapView fit = MapView.Fit(new Vector2(-1000, -500), new Vector2(1000, 500), 200, 100, margin: 1);
        Assert.Equal((0d, 0d, 10d), (fit.CenterX, fit.CenterY, fit.MetresPerPixel));
        Assert.Equal(MapView.MaxMetresPerPixel, view.ZoomAbout(1e-6, 0, 0).MetresPerPixel);
    }

    [Fact]
    public void Models_are_found_by_name_words_or_hash()
    {
        var search = new WorldSearch(World);

        IReadOnlyList<WorldModelHit> trees = search.Find("tre");
        Assert.Equal(["tree", "tree_imposter"], trees.Select(t => t.Name).Order());
        Assert.All(trees, t => Assert.Equal((0, 2L), (t.Entities, t.Props)));
        Assert.Equal(["crate", "crate_batchlod"], search.Find("crate").Select(t => t.Name)); // starts with the word, then most placed
        Assert.Equal("tree_imposter", Assert.Single(search.Find("imposter tree")).Name);
        Assert.Equal("bench", Assert.Single(search.Find($"0x{MapTestData.Name("bench"):X8}")).Name);
        Assert.Empty(search.Find("   "));
        Assert.Empty(search.Find("nothing_like_this"));
        Assert.Equal(1, search.Get(MapTestData.Name("block"))!.Entities);
    }

    [Fact]
    public void The_inspector_says_what_a_placement_is_and_links_its_LOD_family()
    {
        PlacementInfo block = WorldViews.Describe(World, WorldPlacement.Entity(game.Entity("block")));
        Assert.Equal("block", block.Title);
        Assert.Equal(WorldPlacement.Entity(game.Entity("block_lod")), block.Parent);
        Assert.Equal("2, 0, 0", block.Facts.Single(f => f.Label == "Position").Value);
        Assert.Contains(block.Facts, f => f.Label == "Model" && f.Value.StartsWith("levels.rpf at 0x", StringComparison.Ordinal));
        Assert.Contains(block.Facts, f => f.Label == "Map file" && f.Value.Contains(" in levels.rpf at 0x", StringComparison.Ordinal));
        Assert.NotNull(block.Model);

        PlacementInfo lod = WorldViews.Describe(World, WorldPlacement.Entity(game.Entity("block_lod")));
        Assert.Equal([WorldPlacement.Entity(game.Entity("block"))], lod.Children);

        int batch = game.Batch("crate_batchlod");
        long prop = World.Batches[batch].FirstInstance;
        PlacementInfo standIn = WorldViews.Describe(World, WorldPlacement.Prop(batch, prop));
        Assert.Equal([WorldPlacement.Entity(game.Entity("crate"))], standIn.Children);
        Assert.Equal(new Vector3(500, 0, 0), standIn.Position);
        Assert.Equal(batch, WorldViews.BatchOf(World, prop));
        Assert.Equal(WorldPlacement.Prop(batch, prop), WorldViews.Describe(World, WorldPlacement.Entity(game.Entity("crate"))).Parent);
        Assert.Equal("crate (HD)", WorldViews.Label(World, WorldPlacement.Entity(game.Entity("crate"))));
    }

    [Fact]
    public void Start_views_frame_the_map_and_its_busiest_district()
    {
        var raster = new MapRaster(World);
        IReadOnlyList<WorldViewpoint> views = WorldViews.StartViews(World, raster.Extent, busiest: 2);
        Assert.Equal("Whole map from above", views[0].Name);
        Assert.True(views[0].Pitch < 0, "it looks down");
        Assert.StartsWith("Busy district 1", views[1].Name, StringComparison.Ordinal);

        WorldViewpoint framing = WorldViews.Framing(new Vector3(10, 20, 5), 4);
        Vector3 ahead = framing.ToCamera().Forward;
        Assert.True(Vector3.Dot(Vector3.Normalize(new Vector3(10, 20, 5) - framing.Position), ahead) > 0.999f, "it looks at the target");
        Assert.True(WorldViews.Above(new Vector3(0, 0, 3)).Position.Z > 3);
    }

    [Fact]
    public async Task The_map_reads_a_game_folder_and_searches_selects_and_bookmarks()
    {
        string bookmarks = Path.Combine(game.Folder, "bookmarks.json");
        using var map = new MapViewModel(null, null, () => Core.Naming.NameDictionary.Empty, () => null, null, new MapBookmarkStore(bookmarks));
        Assert.Equal(MapState.NoGame, map.State);
        Assert.False(map.SetGameFolder(Path.GetTempPath() + "angel9-no-game-" + Guid.NewGuid()), "no levels.rpf, no map");
        Assert.True(map.SetGameFolder(game.Folder));
        Assert.Equal(MapState.NotLoaded, map.State);

        await map.EnsureLoadedAsync();
        Assert.Equal(MapState.Ready, map.State);
        Assert.NotNull(map.Raster);
        Assert.NotEmpty(map.StartViews);

        map.SearchText = "crate";
        Assert.Equal(["crate", "crate_batchlod"], map.SearchResults.Select(r => r.Name));
        map.SelectedModel = map.SearchResults[1];
        MapPlacementRow row = Assert.Single(map.ModelPlacements);
        Assert.True(row.Placement.IsProp);
        Assert.Single(map.HitPoints!);

        map.SelectedPlacementRow = row;
        Assert.Equal(row.Placement, map.Selected);
        Assert.Equal("crate_batchlod", map.Info!.Title);
        Assert.True(map.HasChildren); // it stands in for the crate
        Assert.True(map.CanOpenModel);
        TextureUserCapture opened = new();
        map.OpenModelRequested += (_, user) => opened.User = user;
        map.OpenSelectedModel();
        Assert.Equal((game.Archive, "crate_batchlod"), (opened.User!.ArchivePath, opened.User.Name));

        map.AddBookmark(new WorldViewpoint("x", new Vector3(1, 2, 3), 0.5f, -0.2f, 12));
        map.Bookmarks[0].Name = "Crates";
        map.SaveBookmarks();
        WorldViewpoint saved = Assert.Single(new MapBookmarkStore(bookmarks).Load());
        Assert.Equal(("Crates", new Vector3(1, 2, 3), 12f), (saved.Name, saved.Position, saved.Speed));

        map.Selected = null;
        Assert.False(map.HasSelection);
        Assert.Equal(MapLayers.All & ~MapLayers.MapFiles, map.Layers);
        map.ShowMapFiles = true;
        Assert.Equal(MapLayers.All, map.Layers);
    }

    private sealed class TextureUserCapture
    {
        public Formats.Textures.TextureUser? User { get; set; }
    }

    private sealed class Vector2Comparer(float tolerance) : IEqualityComparer<Vector2>
    {
        public bool Equals(Vector2 x, Vector2 y) => Vector2.Distance(x, y) <= tolerance;

        public int GetHashCode(Vector2 obj) => 0;
    }
}
