using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;
using Angel9.Formats.World;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Angel9.Render.World;

namespace Angel9.Tests;

/// <summary>The world's height map, grass, timecycle and lamps, as read and placed (synthetic data).</summary>
public sealed class WorldEffectsTests(LodChainFixture hills) : IClassFixture<LodChainFixture>
{
    /// <summary>
    /// An MHIU file: the header, a row table (from the south) and one run of land cells per row.
    /// <paramref name="cell"/> gives a cell's byte, or null for water.
    /// </summary>
    internal static byte[] HeightFile(int width, int height, Vector3 min, Vector3 max, Func<int, int, byte?> cell)
    {
        var table = new List<byte>();
        var cells = new List<byte>();
        for (int r = 0; r < height; r++)
        {
            int first = -1, last = -1;
            for (int c = 0; c < width; c++)
            {
                if (cell(c, r) is not null)
                {
                    first = first < 0 ? c : first;
                    last = c;
                }
            }

            byte[] entry = new byte[8];
            if (first >= 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)first);
                BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(2), (ushort)(last - first + 1));
                BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(4), cells.Count - first);
                for (int c = first; c <= last; c++)
                {
                    cells.Add(cell(c, r) ?? 0);
                }
            }

            table.AddRange(entry);
        }

        byte[] header = new byte[44];
        "MHIU"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)height);
        float[] bounds = [min.X, min.Y, min.Z, max.X, max.Y, max.Z];
        for (int i = 0; i < bounds.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(12 + (i * 4)), bounds[i]);
        }

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36), table.Count + cells.Count);
        return [.. header, .. table, .. cells];
    }

    /// <summary>4 × 2 cells of 10 m, heights 0 to 255 m: the south row all land, the north row land in its middle two.</summary>
    internal static HeightMap SmallHeightMap() => HeightMap.Read(HeightFile(4, 2, Vector3.Zero, new Vector3(40, 20, 255), (c, r) => r == 0 ? (byte)(10 * (c + 1)) : c is 1 or 2 ? (byte)(40 + (10 * c)) : null));

    [Fact]
    public void The_height_map_runs_from_the_south_west_blends_between_cells_and_has_no_height_over_water()
    {
        HeightMap map = SmallHeightMap();
        Assert.Equal(6, map.LandCells);
        Assert.Equal(new Vector2(10, 10), map.CellSize);
        Assert.Equal(10, map.Cell(0, 0), 3);
        Assert.Equal(50, map.Cell(1, 1), 3);
        Assert.True(float.IsNaN(map.Cell(0, 1)));
        Assert.Equal(10, map.HeightAt(5, 5), 3);

        // Between the four land cells (1,0) 20, (2,0) 30, (1,1) 50 and (2,1) 60.
        Assert.Equal(40, map.HeightAt(20, 10), 3);
        Assert.True(float.IsNaN(map.HeightAt(35, 15)));
        Assert.True(float.IsNaN(map.HeightAt(-100, 5)));
    }

    [Fact]
    public void A_height_map_that_is_not_one_or_whose_rows_overrun_is_refused()
    {
        byte[] good = HeightFile(2, 1, Vector3.Zero, new Vector3(2, 1, 1), (_, _) => 1);
        byte[] magic = [.. good];
        magic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => HeightMap.Read(magic));
        byte[] overrun = [.. good];
        BinaryPrimitives.WriteUInt16LittleEndian(overrun.AsSpan(44 + 2), 5);
        Assert.Throws<InvalidDataException>(() => HeightMap.Read(overrun));
    }

    [Fact]
    public void Grass_instances_are_read_within_their_batch_box_and_scale_range()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile("field", null, [], grass: [("grass_a", 3), ("grass_b", 2)]);
        var view = new MetaView();
        Assert.True(view.Open(new ResourceData(system, graphics)));

        GrassBatchInstances[] read = GrassReader.Read(view);
        Assert.Equal(2, read.Length);
        Assert.Equal(MapTestData.Name("grass_a"), read[0].ArchetypeHash);
        Assert.Equal([3, 2], read.Select(b => b.Instances.Length));
        Assert.Equal(new Vector2(0.5f, 1.5f), read[0].ScaleRange);
        Assert.Equal(1, read[0].OrientToTerrain);

        GrassInstance g = read[0].Instances[1];
        Vector3 size = MapTestData.GrassMax - MapTestData.GrassMin;
        Assert.Equal(0x1000 / 65535f * size.X, g.Position.X, 3);
        Assert.Equal(size.Y, g.Position.Y, 3);
        Assert.Equal(0x8000 / 65535f * size.Z, g.Position.Z, 3);
        Assert.Equal(0x0B141Eu, g.Color);
        Assert.Equal(float.Lerp(0.5f, 1.5f, 51 / 255f), g.Scale, 4);
        Assert.Equal(1, g.Tilt.Y, 3);
        Assert.Equal(g, GrassReader.Decode(MapTestData.GrassInstanceBytes(1), MapTestData.GrassMin, MapTestData.GrassMax, new Vector2(0.5f, 1.5f)));
    }

    [Fact]
    public void Grass_is_all_there_close_by_then_thins_out_and_stops_at_its_reach()
    {
        Assert.True(GrassField.Keeps(10, GrassField.Reach, 0.99f));
        Assert.True(GrassField.Keeps(89, GrassField.Reach, 0.01f));
        Assert.False(GrassField.Keeps(89, GrassField.Reach, 0.5f));
        Assert.False(GrassField.Keeps(95, GrassField.Reach, 0));

        // A batch that is drawn only 40 m out thins from 20 m.
        Assert.True(GrassField.Keeps(19, 40, 0.99f));
        Assert.False(GrassField.Keeps(30, 40, 0.9f));
        Assert.True(GrassField.Keeps(30, 40, 0.4f));

        float[] noise = [.. Enumerable.Range(0, 10_000).Select(i => GrassField.Noise(7, i))];
        Assert.All(noise, n => Assert.InRange(n, 0, 1));
        Assert.InRange(noise.Average(), 0.48, 0.52);
        Assert.Equal(GrassField.Noise(3, 4), GrassField.Noise(3, 4));
    }

    [Fact]
    public void Grass_near_the_camera_is_read_in_the_background_then_placed()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-grass-").FullName;
        try
        {
            string archive = Path.Combine(folder, "levels.rpf");
            File.WriteAllBytes(archive, MapTestData.Archive([MapTestData.MapFile("field", null, [], grass: [("grass_a", 4)])]));
            using WorldIndex world = WorldIndexBuilder.Build([archive], scanCache: null);
            using var archives = new FileWorldArchives(world, null);
            using var field = new GrassField(world, archives);
            var placed = new List<GrassPlacement>();
            var eye = new Vector3(5, 5, 1);

            field.Collect(eye, placed);
            Assert.Empty(placed);
            Assert.True(SpinWait.SpinUntil(() => field.Held.Files == 1, TimeSpan.FromSeconds(10)));

            field.Collect(eye, placed);
            Assert.Equal(4, placed.Count);
            Assert.All(placed, p =>
            {
                Assert.Equal(MapTestData.Name("grass_a"), p.ArchetypeHash);
                Assert.InRange(p.Scale, 0.5f, 1.5f);
                Assert.InRange(p.Position.X, 0, 10);
            });

            placed.Clear();
            field.Collect(new Vector3(1000, 1000, 0), placed);
            Assert.Empty(placed);
            Assert.Equal(0, field.Waiting);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_streamer_places_grass_once_shown_as_models_of_its_own_that_cast_no_shadow()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-grass-").FullName;
        try
        {
            string archive = Path.Combine(folder, "levels.rpf");
            File.WriteAllBytes(archive, MapTestData.Archive(
            [
                MapTestData.MapFile("field", null, [], grass: [("grass_a", 4)]),
                ModelTestData.Drawable(new SyntheticDrawable("grass_a.#dr", [ModelTestData.One(ModelTestData.Triangle())])),
            ]));
            using WorldIndex world = WorldIndexBuilder.Build([archive], scanCache: null);
            using var archives = new FileWorldArchives(world, null);
            using var streamer = new WorldStreamer(world, new WorldModelLoader(world, archives, null));
            var eye = new Vector3(5, 5, 1);

            streamer.UpdateNow(eye);
            Assert.Null(streamer.Grass);
            Assert.Equal(0, streamer.Stats.Grass);

            streamer.ShowGrass = true;
            streamer.UpdateNow(eye);
            Assert.True(SpinWait.SpinUntil(() => streamer.Grass!.Held.Files == 1, TimeSpan.FromSeconds(10)));
            streamer.UpdateNow(eye);
            Assert.Equal(4, streamer.Stats.Grass);
            Archetype grass = Assert.Single(streamer.Scene.Snapshot().Archetypes, a => a.Name == "grass_a");
            Assert.False(grass.CastsShadows);

            streamer.ShowGrass = false;
            streamer.UpdateNow(eye);
            Assert.Equal(0, streamer.Stats.Grass);
            Assert.Null(streamer.Grass); // what was read is let go
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A timecycle file with one region and the given variables, and its time samples.</summary>
    internal static (string Keyframes, string TimeData) TimecycleXml(float[] hours, params (string Name, float[] Values)[] variables)
    {
        var keyframes = new StringBuilder("<?xml version=\"1.0\"?>\n<timecycle_keyframe_data version=\"2.000000\">\n  <cycle name=\"Sunny\" regions=\"1\">\n    <region name=\"GLOBAL\">\n");
        foreach ((string name, float[] values) in variables)
        {
            keyframes.Append(CultureInfo.InvariantCulture, $"      <{name}> {string.Join(' ', values.Select(v => v.ToString("0.0000", CultureInfo.InvariantCulture)))}</{name}>\n");
        }

        keyframes.Append("    </region>\n  </cycle>\n</timecycle_keyframe_data>\n");
        string samples = string.Concat(hours.Select(h => string.Create(CultureInfo.InvariantCulture, $"  <sample name=\"{h}\" hour=\"{h}\" interpolation_type=\"EASE_LINEAR_IN\"/>\n")));
        return (keyframes.ToString(), $"<?xml version=\"1.0\"?>\n<time_data version=\"1.000000\">\n{samples}</time_data>\n");
    }

    [Fact]
    public void Timecycle_values_run_between_keyframes_and_across_midnight()
    {
        (string keyframes, string timeData) = TimecycleXml(
            [0, 6, 12, 18],
            ("x", [0, 6, 12, 18]),
            ("tint_r", [1, 1, 0.5f, 1]),
            ("tint_g", [1, 1, 1, 1]),
            ("tint_b", [1, 1, 1, 1]),
            ("short", [1, 2]));
        Timecycle cycle = Timecycle.Parse(keyframes, timeData);

        Assert.Equal("Sunny", cycle.Name);
        Assert.Equal([0f, 6, 12, 18], cycle.Hours);
        Assert.Equal(3, cycle.Value("x", 3), 4);
        Assert.Equal(9, cycle.Value("x", 21), 4); // halfway from 18 (18) back to 0 (0)
        Assert.Equal(0, cycle.Value("x", 24), 4);
        Assert.Equal(new Vector3(0.5f, 1, 1), cycle.Color("tint", 12));
        Assert.False(cycle.Has("short")); // its values do not match the hours
        Assert.Equal(7, cycle.Value("missing", 3, 7));
        Assert.Throws<InvalidDataException>(() => Timecycle.Parse("<weather/>"));
        Assert.Throws<InvalidDataException>(() => Timecycle.Parse("not xml"));
    }

    [Fact]
    public void The_game_sky_keeps_angel9s_brightness_in_the_colours_of_its_atmosphere_and_tints()
    {
        (string keyframes, string timeData) = TimecycleXml([0, 12], ("sky_new_planet_radius", [6360, 6360]));
        var sky = new GameSky(Timecycle.Parse(keyframes, timeData));
        static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

        foreach (float hour in new[] { 1f, 7, 13, 19.5f })
        {
            SkyLight model = SkyModel.At(hour), game = sky.At(hour);
            Assert.Equal(Luminance(model.LightColor), Luminance(game.LightColor), 3);
            Assert.Equal(Luminance(model.AmbientUp), Luminance(game.AmbientUp), 3);
            Assert.Equal(model.Exposure, game.Exposure);
            Assert.Equal(model.SunDirection, game.SunDirection);
        }

        SkyLight noon = sky.At(13), evening = sky.At(19.5);
        Assert.True(noon.Zenith.Z > noon.Zenith.X * 1.5f, $"noon sky {noon.Zenith}");
        Assert.True(evening.LightColor.X / evening.LightColor.Z > 2 * noon.LightColor.X / noon.LightColor.Z, $"evening sun {evening.LightColor}, noon {noon.LightColor}");

        // The hour's tint on the sunlight shows in its colour.
        (keyframes, timeData) = TimecycleXml([0, 12], ("sky_scattering_sun_col_b", [0.3f, 0.3f]));
        SkyLight tinted = new GameSky(Timecycle.Parse(keyframes, timeData)).At(13);
        Assert.True(tinted.LightColor.Z / tinted.LightColor.X < 0.5f * noon.LightColor.Z / noon.LightColor.X, $"tinted {tinted.LightColor}");
    }

    [Fact]
    public void A_light_as_a_lamp_keeps_its_reach_strength_and_cone_turned_with_its_owner()
    {
        var spot = new MapLight(new Vector3(1, 0, 2), Vector3.UnitX, 0xFF8000, 120, 20, 60, 0xE0007F, MapLightType.Spot, 0);
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        LampPoint lamp = WorldStreamer.LampOf(spot, new Vector3(100, 50, 0), turn, new Vector3(2, 2, 1));
        Assert.Equal(100, lamp.Position.X, 3);
        Assert.Equal(52, lamp.Position.Y, 3);
        Assert.Equal(2, lamp.Position.Z, 3);
        Assert.Equal(40, lamp.Radius); // 20 m at twice the size
        Assert.Equal(2, lamp.Intensity, 3);
        Assert.Equal(MathF.Cos(MathF.PI / 3), lamp.ConeCos, 3);
        Assert.Equal(1, lamp.Direction.Y, 3);
        Assert.Equal(0xE0007Fu, lamp.Hours);

        LampPoint point = WorldStreamer.LampOf(spot with { Type = MapLightType.Point, Falloff = 0.2f, Intensity = 1 }, Vector3.Zero, Quaternion.Identity, Vector3.One);
        Assert.Equal(1, point.Radius); // at least a metre
        Assert.Equal(-1, point.ConeCos);
        Assert.Equal(0.1f, point.Intensity, 3);
    }

    [Fact]
    public void Shadow_culling_skips_what_is_not_resident_without_asking_for_it()
    {
        var scene = new RenderScene("cull");
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-1), new Vector3(1)))));
        scene.AddInstance(box, Matrix4x4.CreateTranslation(0, 10, 0));
        CameraView view = CameraView.LookAt(Vector3.Zero, new Vector3(0, 10, 0), 0.8f, 1, 0.05f);
        var cull = new CullResult();

        InstanceCuller.Cull(scene.Snapshot(), view, LodPolicy.Default, _ => false, _ => 1, cull);
        Assert.Single(cull.Missing);
        InstanceCuller.Cull(scene.Snapshot(), view, LodPolicy.Default, _ => false, _ => 1, cull, residentOnly: true);
        Assert.Empty(cull.Missing);
        Assert.Equal(0, cull.VisibleCount);
    }

    [Fact]
    public void The_relief_shades_the_2D_map_where_there_is_land()
    {
        var raster = new MapRaster(hills.World) { Relief = SmallHeightMap() };
        var view = new MapView(20, 10, 0.5, 16, 16);
        uint[] pixels = new uint[16 * 16];
        raster.Render(view, MapStyle.Lod, MapLayers.Relief, pixels);
        Assert.All(pixels, p => Assert.NotEqual(MapRaster.Background, p));

        raster.Render(view, MapStyle.Lod, MapLayers.Water, pixels);
        Assert.All(pixels, p => Assert.Equal(MapRaster.Background, p));

        // Over water (and off the map) the background shows through.
        raster.Render(new MapView(5, 18, 0.25, 8, 8), MapStyle.Lod, MapLayers.Relief, pixels);
        Assert.Equal(MapRaster.Background, pixels[0]);
    }
}

/// <summary>Shadows, lamp light, bloom and grass's lack of shadow, as the GPU draws them.</summary>
[Collection(TestGpu.Collection)]
public class WorldEffectsRenderTests
{
    private const int Size = 64;

    // Low and to the south, looking at the ground under a box that floats 3 m up.
    private static readonly CameraView AtGround = CameraView.LookAt(new Vector3(0, -12, 3), Vector3.Zero, 0.6f, 1, 0.05f);

    [Fact]
    public void The_sun_casts_a_shadow_when_shadows_are_on_and_grass_casts_none()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        renderer.SetScene(GroundWithBox(castsShadows: true));
        int lit = Brightness(renderer.RenderToImage(Size, Size, AtGround, Settings(13), out _));
        int shaded = Brightness(renderer.RenderToImage(Size, Size, AtGround, Settings(13) with { Shadows = true }, out _));
        Assert.True(shaded < lit * 0.8, $"shadowed {shaded}, lit {lit}");

        renderer.SetScene(GroundWithBox(castsShadows: false));
        int unshaded = Brightness(renderer.RenderToImage(Size, Size, AtGround, Settings(13) with { Shadows = true }, out _));
        Assert.True(unshaded > lit * 0.9, $"no caster {unshaded}, lit {lit}");
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void At_night_lamps_light_the_ground_around_them_only_when_lamp_light_is_on()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        RenderScene scene = GroundWithBox(castsShadows: true);
        scene.Lamps = [new LampPoint(new Vector3(0, -2, 1.5f), 8, GlowPoint.FromRgb(0xFFFFFF), GlowPoint.AllHours, 3, -1, Vector3.Zero)];
        renderer.SetScene(scene);

        int dark = Brightness(renderer.RenderToImage(Size, Size, AtGround, Settings(1), out _));
        int lamp = Brightness(renderer.RenderToImage(Size, Size, AtGround, Settings(1) with { LampLight = true }, out _));
        Assert.True(lamp > dark + 30, $"lamp {lamp}, dark {dark}");
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void Bloom_spreads_a_bright_light_into_its_surroundings()
    {
        GpuDevice device = TestGpu.Require();
        using var renderer = new SceneRenderer(device);
        // A box low and to the side, so the frame has something drawn.
        var scene = new RenderScene("bloom");
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-0.5f), new Vector3(0.5f)))));
        scene.AddInstance(box, Matrix4x4.CreateTranslation(3, 0, -1));
        scene.Glows = [new GlowPoint(new Vector3(0, 0, 2), 0.6f, GlowPoint.FromRgb(0xFFFFFF), GlowPoint.AllHours, 1.6f)];
        renderer.SetScene(scene);
        CameraView view = CameraView.LookAt(new Vector3(0, -10, 2), new Vector3(0, 0, 2), 0.8f, 1, 0.05f);

        byte[] plain = renderer.RenderToImage(Size, Size, view, Settings(1), out _);
        byte[] bloom = renderer.RenderToImage(Size, Size, view, Settings(1) with { Bloom = true }, out _);
        int Ring(byte[] image) => Enumerable.Range(0, Size).Sum(x => Pixel(image, x, (Size / 2) + 12));
        Assert.True(Ring(bloom) > Ring(plain) + 60, $"around the light: bloom {Ring(bloom)}, plain {Ring(plain)}");
        Assert.Empty(device.TakeErrors());
    }

    private static RenderSettings Settings(float hours) => RenderSettings.Default with { Lighting = SceneLighting.Sun, Hours = hours, Samples = 1 };

    /// <summary>A wide flat ground at height 0 and a 2 m box floating 3 m over its middle.</summary>
    private static RenderScene GroundWithBox(bool castsShadows)
    {
        var scene = new RenderScene("ground");
        int ground = scene.Add(new Archetype("ground", RenderSceneTests.Content(Primitives.Box(new Vector3(-30, -30, -0.2f), new Vector3(30, 30, 0)))));
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-1), new Vector3(1)))) { CastsShadows = castsShadows });
        scene.AddInstance(ground, Matrix4x4.Identity);
        scene.AddInstance(box, Matrix4x4.CreateTranslation(0, 0, 4));
        return scene;
    }

    /// <summary>The brightness of the middle of the image (the ground under the box).</summary>
    private static int Brightness(byte[] rgba)
    {
        int sum = 0;
        for (int y = (Size / 2) - 2; y < (Size / 2) + 2; y++)
        {
            for (int x = (Size / 2) - 2; x < (Size / 2) + 2; x++)
            {
                sum += Pixel(rgba, x, y);
            }
        }

        return sum / 16;
    }

    private static int Pixel(byte[] rgba, int x, int y)
    {
        int at = ((y * Size) + x) * 4;
        return rgba[at] + rgba[at + 1] + rgba[at + 2];
    }
}
