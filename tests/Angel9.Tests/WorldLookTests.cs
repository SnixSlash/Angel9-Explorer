using System.Numerics;
using Angel9.Formats.World;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Angel9.Render.World;

namespace Angel9.Tests;

/// <summary>
/// A synthetic hillside with three LOD rungs: an SLOD2 hill, its SLOD1 child, and the detailed
/// hill under that, each in its own map file naming its parent.
/// </summary>
public sealed class LodChainFixture : IDisposable
{
    public LodChainFixture()
    {
        Folder = Directory.CreateTempSubdirectory("angel9-lods-").FullName;
        SyntheticDrawable Model(string name) => new($"{name}.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        (byte[], byte[])[] resources =
        [
            MapTestData.MapFile("hills_slod2", null, [new MapEntity("hill_slod2", new Vector3(0, 0, 0), Quaternion.Identity, LodLevel: 3, NumChildren: 1, ChildLodDistance: 1500, LodDistance: 4000)]),
            MapTestData.MapFile("hills_slod1", "hills_slod2", [new MapEntity("hill_slod1", new Vector3(10, 0, 0), Quaternion.Identity, LodLevel: 2, ParentIndex: 0, NumChildren: 1, ChildLodDistance: 300, LodDistance: 1500)]),
            MapTestData.MapFile("hills_hd", "hills_slod1", [new MapEntity("hill", new Vector3(20, 0, 0), Quaternion.Identity, LodLevel: 0, ParentIndex: 0, LodDistance: 150)]),
            MapTestData.TypesFile(
                "hill_types",
                [
                    new MapArchetype("hill", 150, new Vector3(-5), new Vector3(5)),
                    new MapArchetype("hill_slod1", 1500, new Vector3(-50), new Vector3(50)),
                    new MapArchetype("hill_slod2", 4000, new Vector3(-500), new Vector3(500)),
                ]),
            ModelTestData.Drawable(Model("hill")),
            ModelTestData.Drawable(Model("hill_slod1")),
            ModelTestData.Drawable(Model("hill_slod2")),
        ];
        string archive = Path.Combine(Folder, "levels.rpf");
        File.WriteAllBytes(archive, MapTestData.Archive(resources));
        World = WorldIndexBuilder.Build([archive], scanCache: null);
    }

    public string Folder { get; }

    public WorldIndex World { get; }

    public int Entity(string name) => Assert.Single(World.EntitiesOfArchetype(MapTestData.Name(name)).ToArray());

    public void Dispose()
    {
        World.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}

/// <summary>What makes the map's 3D view look like the world: LOD hand-over, the sky by time of day, water and lights.</summary>
public sealed class WorldLookTests(LodChainFixture hills) : IClassFixture<LodChainFixture>
{
    [Fact]
    public void A_stand_in_hands_over_one_rung_at_a_time_and_names_the_rung_it_waits_for()
    {
        var selector = new WorldLodSelector(hills.World, hills.World.ReadInstances);
        var selection = new LodSelection();
        uint middle = MapTestData.Name("hill_slod1");
        var eye = new Vector3(20, -20, 10);

        // The SLOD1 rung is not drawn here (the detailed hill replaces it), so nothing would load it:
        // the SLOD2 hill holds and names it, so it is loaded though it is never drawn.
        selector.Select(eye, 1, hash => hash != middle, selection);
        Assert.Equal([hills.Entity("hill_slod2"), hills.Entity("hill")], selection.Entities.Order());
        Assert.Equal((1, 1), (selection.HeldStandIns, selection.HeldInView));
        Assert.Equal([hills.Entity("hill_slod1")], selection.Waiting.Select(w => w.Entity));

        // Once it is loaded, the hand-over goes through it, and it is kept loaded for that.
        selector.Select(eye, 1, _ => true, selection);
        Assert.Equal([hills.Entity("hill")], selection.Entities);
        Assert.Equal(0, selection.HeldStandIns);
        Assert.Equal([hills.Entity("hill_slod1")], selection.Kept.Select(w => w.Entity));
    }

    [Fact]
    public void Only_stand_ins_in_view_get_what_they_wait_for_loaded()
    {
        var selector = new WorldLodSelector(hills.World, hills.World.ReadInstances);
        var selection = new LodSelection();
        uint detailed = MapTestData.Name("hill");
        var eye = new Vector3(20, -140, 10);

        // Looking at the hill, the SLOD1 rung holds until the detailed hill is in.
        selector.Select(eye, 1, hash => hash != detailed, selection, ViewCone.Of(eye, Vector3.UnitY, 0.9f, 1.8f));
        Assert.Equal((1, 1), (selection.HeldStandIns, selection.HeldInView));
        Assert.Equal([hills.Entity("hill")], selection.Waiting.Select(w => w.Entity));

        // Looking away, it is held all the same but culled: nothing is loaded for it.
        selector.Select(eye, 1, hash => hash != detailed, selection, ViewCone.Of(eye, -Vector3.UnitY, 0.9f, 1.8f));
        Assert.Equal((1, 0), (selection.HeldStandIns, selection.HeldInView));
        Assert.Empty(selection.Waiting);

        Assert.True(ViewCone.Of(eye, Vector3.UnitY, 0.9f, 1.8f).Contains(new Vector3(20, 0, 0), 1));
        Assert.False(ViewCone.Of(eye, -Vector3.UnitY, 0.9f, 1.8f).Contains(new Vector3(20, 0, 0), 1));
        Assert.True(ViewCone.Of(eye, -Vector3.UnitY, 0.9f, 1.8f).Contains(new Vector3(20, 0, 0), 200)); // the eye is inside it
    }

    [Fact]
    public void What_stand_ins_wait_for_is_loaded_even_if_nothing_draws_it()
    {
        using var archives = new FileWorldArchives(hills.World, null);
        using var streamer = new WorldStreamer(hills.World, new WorldModelLoader(hills.World, archives, null));

        // Nothing has loaded yet: each stand-in holds, and the rung below it is to be loaded, nearest first.
        streamer.UpdateNow(new Vector3(20, -20, 10));
        SceneSnapshot snapshot = streamer.Scene.Snapshot();
        Assert.Equal(2, streamer.Stats.HeldInView);
        Assert.Equal(["hill", "hill_slod1"], snapshot.Prefetch.Select(p => snapshot.Archetypes[p.Archetype].Name));
    }

    [Fact]
    public void The_sun_rises_in_the_east_stands_south_at_one_and_sets_in_the_west()
    {
        SkyLight morning = SkyModel.At(7), noon = SkyModel.At(13), evening = SkyModel.At(19), night = SkyModel.At(1);
        Assert.True(morning.SunDirection.X > 0.5f && morning.SunDirection.Z > 0);
        Assert.True(evening.SunDirection.X < -0.5f && evening.SunDirection.Z > 0);
        Assert.True(noon.SunDirection.Y < 0 && MathF.Abs(noon.SunDirection.X) < 0.01f);
        Assert.Equal(13, Enumerable.Range(0, 24).MaxBy(h => SkyModel.SunDirection(h).Z));
        Assert.True(SkyModel.At(0).SunDirection.Z < 0 && night.SunDirection.Z < 0);

        // The sun is gone at 22:00 and 04:00, as the game's timecycle has it, and up at 06:30 and 19:30.
        Assert.True(SkyModel.SunDirection(22).Z < 0 && SkyModel.SunDirection(4).Z < 0);
        Assert.True(SkyModel.SunDirection(6.5f).Z > 0 && SkyModel.SunDirection(19.5f).Z > 0);
    }

    [Fact]
    public void Night_is_darker_and_exposed_more_and_the_low_sun_is_redder()
    {
        SkyLight noon = SkyModel.At(13), low = SkyModel.At(19.4), night = SkyModel.At(1);
        Assert.True(noon.Night < 0.01f && night.Night > 0.99f);
        Assert.True(night.Exposure > noon.Exposure);
        Assert.True(night.LightColor.Length() < noon.LightColor.Length() / 10);
        Assert.Equal(night.MoonDirection, night.LightDirection); // the moon lights the night
        Assert.True(low.LightColor.X / low.LightColor.Z > 1.5f * (noon.LightColor.X / noon.LightColor.Z));
        Assert.Equal(SkyModel.At(1).Zenith, SkyModel.At(25).Zenith); // the clock wraps
    }

    [Theory]
    [InlineData(WaterQuadShape.Rectangle, 8, 8, 2, 2)]
    [InlineData(WaterQuadShape.SouthWest, 2, 2, 8, 8)]
    [InlineData(WaterQuadShape.NorthWest, 2, 8, 8, 2)]
    [InlineData(WaterQuadShape.NorthEast, 8, 8, 2, 2)]
    [InlineData(WaterQuadShape.SouthEast, 8, 2, 2, 8)]
    public void A_water_quad_covers_its_box_or_the_triangle_at_its_right_angle(WaterQuadShape shape, float inX, float inY, float otherX, float otherY)
    {
        // A point near the right angle is in; one near the opposite corner is out (a rectangle has both).
        var quad = new WaterQuad(0, 0, 10, 10, 0.3f, shape);
        Assert.True(quad.Contains(inX, inY));
        Assert.Equal(shape == WaterQuadShape.Rectangle, quad.Contains(otherX, otherY));
        Assert.False(quad.Contains(11, 5));
        Assert.Equal(shape == WaterQuadShape.Rectangle ? 4 : 3, quad.Corners().Length);
    }

    [Fact]
    public void The_water_becomes_one_mesh_drawn_as_water_at_each_quads_height()
    {
        var water = new WaterMap([new WaterQuad(0, 0, 100, 50, WaterQuad.SeaLevel, WaterQuadShape.Rectangle), new WaterQuad(200, 0, 220, 20, 20, WaterQuadShape.NorthEast)]);
        Assert.Equal(20, water.HeightAt(215, 15));
        Assert.Equal(WaterQuad.SeaLevel, water.HeightAt(50, 25));
        Assert.Null(water.HeightAt(150, 25));

        ArchetypeContent content = WorldStreamer.WaterContent(water);
        Assert.Equal(3, content.Mesh.Lods[0].TriangleCount);
        Assert.Equal(MaterialAlpha.Water, Assert.Single(content.Materials).Alpha);
        Assert.Equal([WaterQuad.SeaLevel, 20f], content.Mesh.Vertices.Select(v => v.Position.Z).Distinct().Order());
    }

    [Fact]
    public void Lights_are_placed_by_their_owners_transform_and_far_lights_glow_everywhere()
    {
        var light = new MapLight(new Vector3(1, 0, 2), -Vector3.UnitZ, 0xFF8000, 120, 20, 60, 0xE0007F, MapLightType.Spot, 0);
        GlowPoint glow = WorldStreamer.GlowOf(light, new Vector3(100, 50, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), new Vector3(2, 2, 1));
        Assert.True(Vector3.Distance(new Vector3(100, 52, 2), glow.Position) < 1e-4f); // turned a quarter, scaled twice
        Assert.Equal(0xFF0080FFu, glow.Color); // RGBA, red in the low byte
        Assert.Equal(0xE0007Fu, glow.Hours);
        Assert.True(light.IsOnAt(23) && light.IsOnAt(3) && !light.IsOnAt(12));

        var lights = new WorldLights([], [], [], [new DistantLight(new Vector3(5, 6, 7), 0x00FF00, 300, MapLightType.Point, 0)]);
        GlowPoint far = Assert.Single(WorldStreamer.FarGlows(lights));
        Assert.Equal((new Vector3(5, 6, 7), GlowPoint.AllHours, GlowPoint.Far), (far.Position, far.Hours, far.Flags));
    }

    [Fact]
    public void A_world_without_lights_caches_that_too()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-lights-").FullName;
        try
        {
            var cache = new WorldCache(folder);
            WorldLights built = WorldLights.LoadOrBuild(hills.World, cache, null);
            Assert.Empty(built.Lights);
            Assert.True(File.Exists(WorldLights.CacheFile(cache, hills.World)));
            WorldLights cached = WorldLights.LoadOrBuild(hills.World, cache, null);
            Assert.Empty(cached.Distant);
            Assert.True(cached.OfArchetype(MapTestData.Name("hill")).IsEmpty);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>The sky, water and lights as the GPU draws them.</summary>
[Collection(TestGpu.Collection)]
public class WorldLookRenderTests
{
    private const int Size = 64;
    private static readonly CameraView Ahead = CameraView.LookAt(new Vector3(0, -10, 2), new Vector3(0, 0, 2), 0.8f, 1, 0.05f);

    [Fact]
    public void The_sky_is_blue_by_day_and_dark_at_night()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        renderer.SetScene(SceneWithBox());

        byte[] day = renderer.RenderToImage(Size, Size, Ahead, Settings(13), out _);
        byte[] night = renderer.RenderToImage(Size, Size, Ahead, Settings(1), out _);
        (int r, int g, int b) = Pixel(day, Size / 2, 2);
        Assert.True(b > r && b > 120, $"day sky {r} {g} {b}");
        (r, g, b) = Pixel(night, Size / 2, 2);
        Assert.True(r < 50 && g < 50 && b < 70, $"night sky {r} {g} {b}");
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void Lights_glow_only_at_night_and_the_overlay_marks_them_by_day()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        RenderScene scene = SceneWithBox();
        scene.Glows = [new GlowPoint(new Vector3(0, 0, 2), 1, GlowPoint.FromRgb(0xFF2010), GlowPoint.AllHours, 1)];
        renderer.SetScene(scene);

        (int r, int g, _) = Pixel(renderer.RenderToImage(Size, Size, Ahead, Settings(1), out _), Size / 2, Size / 2);
        Assert.True(r > 150 && r > g + 60, $"night glow {r} {g}");
        (r, g, _) = Pixel(renderer.RenderToImage(Size, Size, Ahead, Settings(13), out _), Size / 2, Size / 2);
        Assert.True(r < 200 && Math.Abs(r - g) < 60, $"no glow by day {r} {g}");
        (r, g, _) = Pixel(renderer.RenderToImage(Size, Size, Ahead, Settings(13) with { LightMarkers = true }, out _), Size / 2, Size / 2);
        Assert.True(r > 200 && r > g + 40, $"marker {r} {g}");

        // A light whose hours leave out 01:00 stays dark then.
        scene.Glows = [new GlowPoint(new Vector3(0, 0, 2), 1, GlowPoint.FromRgb(0xFF2010), 0xFFFFFD, 1)];
        (r, g, _) = Pixel(renderer.RenderToImage(Size, Size, Ahead, Settings(1), out _), Size / 2, Size / 2);
        Assert.True(r < 80, $"switched off {r} {g}");
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void Water_reflects_the_sky_instead_of_showing_a_flat_untextured_grey()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        RenderScene scene = SceneWithBox();
        int water = scene.Add(new Archetype("water", WorldStreamer.WaterContent(new WaterMap([new WaterQuad(-100, -100, 100, 100, 0, WaterQuadShape.Rectangle)]))));
        scene.AddInstance(water, Matrix4x4.Identity);
        renderer.SetScene(scene);

        CameraView down = CameraView.LookAt(new Vector3(0, -10, 8), new Vector3(0, 10, 0), 0.8f, 1, 0.05f);
        (int r, int g, int b) = Pixel(renderer.RenderToImage(Size, Size, down, Settings(13), out _), Size / 2, Size - 4);
        Assert.True(b > r + 10 && r < 150, $"water {r} {g} {b}");
        Assert.Empty(device.TakeErrors());
    }

    private static RenderSettings Settings(float hours) => RenderSettings.Default with { Lighting = SceneLighting.Sun, Hours = hours, Samples = 1 };

    /// <summary>A box low and to the side, so the view has something drawn and mostly sky.</summary>
    private static RenderScene SceneWithBox()
    {
        var scene = new RenderScene("look");
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-0.5f), new Vector3(0.5f)))));
        scene.AddInstance(box, Matrix4x4.CreateTranslation(3, 0, -1));
        return scene;
    }

    private static (int R, int G, int B) Pixel(byte[] rgba, int x, int y)
    {
        int at = ((y * Size) + x) * 4;
        return (rgba[at], rgba[at + 1], rgba[at + 2]);
    }
}
