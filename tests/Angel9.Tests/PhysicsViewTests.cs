using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.IO;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;
using Angel9.Formats.World;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Angel9.Render.World;

namespace Angel9.Tests;

/// <summary>Collision, navmeshes and paths in the app: the entry list, the Model tab, and the map's layers.</summary>
public sealed class PhysicsViewTests(MapWorldFixture game) : IClassFixture<MapWorldFixture>, IDisposable
{
    private static readonly ushort[] Surfaces = [SurfaceNames.IdOf("ROAD_TARMAC"), SurfaceNames.IdOf("TERRAIN_GRASS_LUSH"), 0x0123];

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-physics-view-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Bounds_and_tiles_get_a_type_a_category_and_the_Model_tab()
    {
        (byte[] bytes, long[] offsets) = TextureTestData.BuildResourceArchive(
        [
            PhysicsTestData.Sampler(new Vector3(-5000, 3000, 20), Surfaces),
            PhysicsTestData.Tile((256u * 512) + 256, [new(0, 0, 0), new(4, 0, 0), new(4, 4, 0)], [new([0, 1, 2], 1u << NavFlags.RoadBit)]),
        ]);
        string path = Path.Combine(_directory, "levels.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        var physics = new PhysicsCatalogueViewModel(cache: null);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source) { Physics = physics };
        _owned.Add(file);
        _owned.Add(physics);
        await file.ScanAsync();

        physics.AddArchive(source, file.Index!);
        await physics.Building;
        file.ApplyPhysics(physics.CatalogueOf(path)!);

        Assert.Contains(file.Categories, c => c.Category == EntryCategory.Collisions);
        Assert.Contains(file.Categories, c => c.Category == EntryCategory.Navigation);
        EntryRowViewModel bound = file.VisibleEntries.Single(r => r.Entry.Offset == offsets[0]);
        Assert.Equal("Collision bounds", bound.Entry.TypeName);
        Assert.Equal("collision_m4990_3010", bound.Entry.Label);

        file.SelectedEntry = bound;
        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;
        ModelPreviewViewModel preview = file.ModelPreview;
        await preview.Decoding;

        Assert.True(preview.ShowingPhysics);
        Assert.True(preview.HasContent);
        Assert.Equal(3, preview.Legend.Count);
        Assert.Contains("collision bounds, 1 geometries, 6 polygons", preview.Caption);
        Assert.Equal(3, preview.Model!.Meshes.Count);

        preview.Pick(new Vector3(-4997, 3002, 100), -Vector3.UnitZ);
        Assert.Equal("Surface 0x1C31", preview.Picked!.Title); // no common.rpf here: only the reported names are known
        Assert.Contains(preview.Legend, r => r.Name == "TERRAIN_GRASS_LUSH");
        Assert.NotEmpty(preview.HighlightLines!);

        preview.Legend.Single(r => r.Name == "surface 0x1C31").IsShown = false;
        await preview.Decoding;
        Assert.Equal(2, preview.Model!.Meshes.Count);
        preview.ShowAllLegendCommand.Execute(null);
        await preview.Decoding;
        Assert.Equal(3, preview.Model!.Meshes.Count);

        // A tile, then a model again: the physics view goes away.
        file.SelectedEntry = file.VisibleEntries.Single(r => r.Entry.Offset == offsets[1]);
        await file.ModelLoading;
        await preview.Decoding;
        Assert.Equal("Road", Assert.Single(preview.Legend).Name);
        preview.ShowMessage("nothing");
        Assert.False(preview.ShowingPhysics);
        Assert.Empty(preview.Legend);
    }

    [Fact]
    public void Overlay_instances_join_the_world_and_picks_lead_back_to_them()
    {
        (byte[] system, _) = PhysicsTestData.Sampler(new Vector3(-5, -5, 0), Surfaces);
        CollisionBounds bounds = CollisionBounds.TryRead(new ResourceData(system, []))!;
        OverlayItem near = new("near", PhysicsKind.Bounds, new Vector3(-5, -5, 0), new Vector3(20, 20, 5), "near");
        OverlayItem far = new("far", PhysicsKind.Bounds, new Vector3(5000, 5000, 0), new Vector3(5010, 5010, 5), "far");
        OverlayItem tile = new("tile", PhysicsKind.NavMesh, new Vector3(-64, -64, 0), new Vector3(64, 64, 5), "tile");
        int loads = 0;
        var overlay = new PhysicsOverlay([near, far, tile], (item, _) =>
        {
            Interlocked.Increment(ref loads);
            return new OverlayData(CollisionModel.Build(bounds, item.Name), (source, point) => PhysicsInspector.Describe(bounds, source, SurfaceNames.Default, point));
        })
        {
            ShowCollision = true,
        };

        using var archives = new FileWorldArchives(game.World, null);
        var loader = new WorldModelLoader(game.World, archives, null);
        using var streamer = new WorldStreamer(game.World, loader, loaderThreads: 1) { Overlay = overlay };
        streamer.UpdateNow(new Vector3(2, -10, 5));

        SceneSnapshot snapshot = streamer.Scene.Snapshot();
        var tag = Assert.IsType<WorldSetTag>(snapshot.Tag);
        int[] drawn = [.. Enumerable.Range(0, snapshot.Instances.Length).Where(i => tag.Overlay?[i] is not null)];
        int at = Assert.Single(drawn); // the near bound only: the far one is out of range, tiles are off
        Assert.True(snapshot.Instances.Length > 1, "the world is drawn too");
        var pick = new PickResult(snapshot, at, 10, Vector3.Zero);
        Assert.Null(WorldStreamer.PlacementOf(pick));
        Assert.Same(near, Assert.IsType<OverlayHit>(WorldStreamer.OverlayOf(pick)).Item);
        Assert.Equal(0, loads); // content loads when the renderer first draws it

        overlay.ShowNavMesh = true;
        streamer.ShowWorld = false;
        streamer.UpdateNow(new Vector3(2, -10, 5));
        snapshot = streamer.Scene.Snapshot();
        Assert.Equal(2, snapshot.Instances.Length); // the near bound and the tile, no world

        OverlayData data = overlay.Load(near);
        Assert.Same(data, overlay.DataOf(near));
        Assert.Equal(1, loads);
    }

    [Fact]
    public void Paths_are_lines_in_3D_and_on_the_map()
    {
        byte[] nodes = PhysicsTestData.RoadNodes([new(0, 0, 1), new(40, 0, 1), new(40, 40, 1)], [1, 2, 1]);
        byte[] links = PhysicsTestData.RoadLinks([(1, 40), (0, 40), (2, 40), (1, 40)]);
        RoadGraph roads = RoadGraph.Read(new ResourceData(nodes, []), new ResourceData(links, []));
        var overlay = new PhysicsOverlay([], (_, _) => throw new InvalidDataException()) { ShowPaths = true, Roads = roads };
        var scene = new RenderScene("test");

        overlay.Select(new Vector3(0, 0, 10), scene, []);
        Assert.Equal(4, scene.Lines.Length); // two links, two ends each

        var layer = new PhysicsMapRaster(overlay) { ShowPaths = true };
        var view = new MapView(20, 20, 0.5, 120, 120);
        uint[] pixels = new uint[120 * 120];
        layer.Render(view, pixels);
        Assert.Contains(pixels, p => p != 0);

        PickedItem picked = layer.Pick(new Vector2(40.5f, 0.5f), 3)!;
        Assert.Equal("Path node 1", picked.Title);
        Assert.Null(layer.Pick(new Vector2(20, 30), 3));
    }
}
