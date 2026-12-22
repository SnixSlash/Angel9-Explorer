using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Textures;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;

namespace Angel9.Tests;

/// <summary>The GPU renderer's parts that need no GPU: cameras, culling, levels of detail, memory budget, streaming, meshes, formats.</summary>
public class RenderSceneTests
{
    private static readonly CameraView Ahead = CameraView.LookAt(Vector3.Zero, new Vector3(0, 10, 0), 0.8f, 16 / 9f, 0.1f);

    [Fact]
    public void The_projection_puts_the_near_plane_at_depth_1_and_infinity_towards_0()
    {
        Matrix4x4 vp = Ahead.ViewProjection;
        Assert.Equal(1, Depth(new Vector3(0, 0.1f, 0)), 4);
        Assert.Equal(0.001, Depth(new Vector3(0, 100, 0)), 5);
        Assert.True(Depth(new Vector3(0, 1e6f, 0)) is > 0 and < 1e-6);
        Assert.True(Vector4.Transform(new Vector4(0, -5, 0, 1), vp).W < 0); // behind the camera

        double Depth(Vector3 p)
        {
            Vector4 clip = Vector4.Transform(new Vector4(p, 1), vp);
            return clip.Z / clip.W;
        }
    }

    [Fact]
    public void The_frustum_keeps_what_is_ahead_and_drops_what_is_behind_or_beside()
    {
        var frustum = new Frustum(Ahead.ViewProjection);
        Assert.True(frustum.Intersects(new Vector3(0, 50, 0), 1));
        Assert.False(frustum.Intersects(new Vector3(0, -50, 0), 1));
        Assert.False(frustum.Intersects(new Vector3(500, 50, 0), 1));
        Assert.False(frustum.Intersects(new Vector3(0, 50, 500), 1));
        Assert.True(frustum.Intersects(new Vector3(0, 1e6f, 0), 1)); // no far plane
        Assert.True(frustum.Intersects(new Vector3(60, 50, 0), 40)); // straddles the edge
        Assert.True(frustum.Intersects(new Vector3(-1, 40, -1), new Vector3(1, 42, 1)));
        Assert.False(frustum.Intersects(new Vector3(-1, -42, -1), new Vector3(1, -40, 1)));
    }

    [Fact]
    public void A_transformed_sphere_grows_with_the_largest_scale()
    {
        var sphere = new BoundingSphere(new Vector3(1, 0, 0), 2);
        BoundingSphere moved = sphere.Transform(Matrix4x4.CreateScale(1, 3, 1) * Matrix4x4.CreateTranslation(10, 0, 0));
        Assert.Equal(new Vector3(11, 0, 0), moved.Center);
        Assert.Equal(6, moved.Radius, 4);
    }

    [Fact]
    public void The_fly_camera_moves_along_its_view_and_turns_within_limits()
    {
        var camera = new FlyCamera(Vector3.Zero, Yaw: MathF.PI / 2, Pitch: 0, Speed: 10);
        FlyCamera moved = camera.Move(new Vector3(0, 1, 0), 0.5f);
        Assert.Equal(5, moved.Position.Y, 4);
        Assert.Equal(0, moved.Position.X, 4);
        Assert.Equal(20, camera.Move(new Vector3(0, 1, 0), 0.5f, boost: 4).Position.Y, 3);
        Assert.Equal(-5, camera.Move(new Vector3(-1, 0, 0), 0.5f).Position.X, 4); // left is −X when looking along +Y
        Assert.Equal(1.55f, camera.Look(0, 10).Pitch);
        Assert.Equal(FlyCamera.MaxSpeed, camera.ChangeSpeed(1000).Speed);
        Assert.Equal(FlyCamera.MinSpeed, camera.ChangeSpeed(-1000).Speed);
    }

    [Fact]
    public void Switching_between_orbit_and_fly_keeps_the_eye_and_the_target()
    {
        var orbit = new OrbitCamera(-2.3f, 0.35f, 12, new Vector3(1, 2, 3));
        FlyCamera fly = FlyCamera.FromOrbit(orbit);
        AssertClose(orbit.Eye, fly.Position);
        AssertClose(Vector3.Normalize(orbit.Target - orbit.Eye), fly.Forward);
        OrbitCamera back = fly.ToOrbit(12);
        AssertClose(orbit.Eye, back.Eye);
        AssertClose(orbit.Target, back.Target);
    }

    [Fact]
    public void The_camera_rig_starts_flying_on_movement_and_never_jumps_after_a_stall()
    {
        var rig = new CameraRig();
        rig.Frame(new BoundingSphere(Vector3.Zero, 2));
        Assert.Equal(CameraMode.Orbit, rig.Mode);
        Vector3 eye = rig.Orbit.Eye;

        rig.SetMovement(new Vector3(0, 1, 0), boost: false);
        Assert.Equal(CameraMode.Fly, rig.Mode);
        AssertClose(eye, rig.Fly.Position);
        Assert.True(rig.IsMoving);
        int version = rig.Version;
        Assert.True(rig.Update(5)); // a 5 s stall moves at most 0.1 s worth
        Assert.True(rig.Version > version);
        Assert.Equal(rig.Fly.Speed * 0.1f, Vector3.Distance(eye, rig.Fly.Position), 3);

        rig.SetMovement(Vector3.Zero, boost: false);
        Assert.False(rig.IsMoving);
        Assert.False(rig.Update(0.1f));

        rig.Frame(new BoundingSphere(Vector3.Zero, 2));
        float distance = rig.Orbit.Distance;
        rig.Wheel(1);
        Assert.True(rig.Orbit.Distance < distance);
        float yaw = rig.Orbit.Yaw;
        rig.Drag(100, 0);
        Assert.NotEqual(yaw, rig.Orbit.Yaw);
    }

    [Fact]
    public void Levels_of_detail_are_picked_by_distance_and_bias()
    {
        float[] distances = [10, 50, 200];
        Assert.Equal(0, LodPolicy.Default.Select(5, distances));
        Assert.Equal(1, LodPolicy.Default.Select(30, distances));
        Assert.Equal(2, LodPolicy.Default.Select(150, distances));
        Assert.Equal(-1, LodPolicy.Default.Select(250, distances));
        Assert.Equal(0, new LodPolicy(4).Select(30, distances));
        Assert.Equal(0, LodPolicy.Highest.Select(1e9f, distances));
        Assert.Equal(-1, LodPolicy.Default.Select(1, []));

        float[] made = LodPolicy.DistancesFor(radius: 5, [1000, 250, 60], pixelsPerUnitAtOne: 1000);
        Assert.True(made[0] < made[1] && made[1] < made[2]);
    }

    [Fact]
    public void The_residency_cache_evicts_the_least_recently_drawn_beyond_its_budget()
    {
        var evicted = new List<string>();
        var cache = new ResidencyCache<string, string>(100, (key, _) => evicted.Add(key));
        cache.Add("a", "A", 40, frame: 1);
        cache.Add("b", "B", 40, frame: 1);
        cache.Add("c", "C", 40, frame: 2);
        Assert.True(cache.IsOverBudget);
        Assert.True(cache.TryGet("a", frame: 3, out _)); // a is drawn in frame 3
        Assert.True(cache.Peek("b", out _)); // peeking does not count as use

        Assert.Equal(1, cache.Trim(frame: 3));
        Assert.Equal(["b"], evicted);
        Assert.Equal(80, cache.UsedBytes);

        // Items used in the frame stay even if the budget is still exceeded.
        cache.Budget = 10;
        cache.TryGet("c", 4, out _);
        cache.TryGet("a", 4, out _);
        Assert.Equal(0, cache.Trim(frame: 4));
        Assert.Equal(2, cache.Count);

        cache.Add("a", "A2", 10, frame: 5); // replacing counts as an eviction of the old one
        Assert.Equal(["b", "a"], evicted);
        Assert.Equal(50, cache.UsedBytes);
        Assert.True(cache.Remove("a", out string? removed));
        Assert.Equal("A2", removed);
        cache.Clear();
        Assert.Equal(0, cache.UsedBytes);
    }

    [Fact]
    public void The_streaming_queue_loads_nearest_first_and_reports_failures()
    {
        using var gate = new ManualResetEventSlim(false);
        var order = new List<int>();
        using var queue = new StreamingQueue<int, string>((key, _) =>
        {
            if (key == 0)
            {
                gate.Wait(TimeSpan.FromSeconds(10)); // hold the only worker while the others queue up
            }

            if (key == 99)
            {
                throw new InvalidDataException("broken");
            }

            lock (order)
            {
                order.Add(key);
            }

            return $"item {key}";
        }, workers: 1);

        queue.Request(0, 0);
        SpinWait.SpinUntil(() => queue.InFlight == 1, TimeSpan.FromSeconds(5));
        queue.Request(3, 30);
        queue.Request(1, 10);
        queue.Request(2, 20);
        queue.Request(3, 5); // asked again, nearer: it moves up
        queue.Request(1, 50); // asked again, farther (the camera moved away): it moves down
        queue.Request(99, 40);
        queue.Request(4, 60);
        queue.Cancel(4);
        queue.Request(5, 70);
        queue.Request(6, 80);
        Assert.Equal(2, queue.Prune(key => key is not (5 or 6))); // no longer wanted
        Assert.Equal(4, queue.Waiting); // 3, 1, 2 and 99; 4 was cancelled, 5 and 6 pruned
        gate.Set();

        var done = new List<(int Key, string? Data, Exception? Error)>();
        SpinWait.SpinUntil(() =>
        {
            queue.TakeLoaded(done, 100);
            return done.Count == 5;
        }, TimeSpan.FromSeconds(10));
        Assert.Equal([0, 3, 2, 1], order);
        Assert.Equal("item 3", done.Single(d => d.Key == 3).Data);
        (int _, string? data, Exception? error) = done.Single(d => d.Key == 99);
        Assert.Null(data);
        Assert.IsType<InvalidDataException>(error);
        Assert.DoesNotContain(done, d => d.Key == 4);
    }

    [Fact]
    public void Mesh_building_works_out_smooth_normals_and_each_edge_once()
    {
        Vector3[] quad = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)];
        int[] indices = [0, 1, 2, 0, 2, 3];
        Vector3[] normals = MeshBuilder.SmoothNormals(quad, indices);
        Assert.All(normals, n => AssertClose(Vector3.UnitZ, n));

        var edges = new List<uint>();
        MeshBuilder.AppendEdges(indices, edges);
        Assert.Equal(10, edges.Count); // 4 sides and the shared diagonal

        var builder = new MeshBuilder();
        builder.AddPart(quad, indices, [], [new(0, 0), new(1, 0), new(1, 1), new(0, 1)], [], material: 2);
        builder.EndLod();
        builder.AddPart(quad, [0, 1, 2], [], [], [0xFF0000FF, 0xFF0000FF, 0xFF0000FF, 0xFF0000FF], material: 0, useColors: true);
        MeshData mesh = builder.Build("two levels");
        Assert.Equal(2, mesh.Lods.Count);
        Assert.Equal(8, mesh.Vertices.Length);
        MeshPart first = mesh.Lods[0].Parts[0], second = mesh.Lods[1].Parts[0];
        Assert.Equal((0, 6, 0, 2, MeshPartFlags.TexCoords), (first.FirstIndex, first.IndexCount, first.BaseVertex, first.Material, first.Flags));
        Assert.Equal((6, 3, 4, MeshPartFlags.VertexColors), (second.FirstIndex, second.IndexCount, second.BaseVertex, second.Flags));
        Assert.Equal(1, mesh.Lods[1].TriangleCount);
        Assert.Equal(0xFFFFFFFFu, mesh.Vertices[0].Color);
        Assert.Equal(new Vector3(0.5f, 0.5f, 0), mesh.Bounds.Center);
        Assert.Throws<ArgumentException>(() => builder.AddPart(quad, [0, 1, 7], [], [], [], 0));
    }

    [Fact]
    public void A_model_becomes_one_part_per_mesh_keeping_stored_normals()
    {
        var model = new Model("pair", [TestModels.Box(new(-1), new(1)), TestModels.Box(new(2), new(3), material: 1)]);
        MeshData mesh = ModelMeshes.Build(model);
        Assert.Single(mesh.Lods);
        Assert.Equal(2, mesh.Lods[0].Parts.Count);
        Assert.Equal(MeshPartFlags.TexCoords | MeshPartFlags.StoredNormals, mesh.Lods[0].Parts[1].Flags);
        Assert.Equal(1, mesh.Lods[0].Parts[1].Material);
        Assert.Equal(model.TriangleCount, mesh.Lods[0].TriangleCount);
        AssertClose(model.Meshes[0].Normals![0], mesh.Vertices[0].Normal);
    }

    [Fact]
    public void A_scene_snapshot_groups_instances_by_archetype_with_world_spheres()
    {
        var scene = new RenderScene("test");
        int box = scene.Add(new Archetype("box", Content(Primitives.Box(new Vector3(-1), new Vector3(1)))));
        int far = scene.Add(new Archetype("far", new BoundingSphere(Vector3.Zero, 2), [100], _ => throw new InvalidOperationException()));
        scene.AddInstance(box, Matrix4x4.CreateTranslation(10, 0, 0));
        scene.AddInstance(far, Matrix4x4.CreateScale(3) * Matrix4x4.CreateTranslation(0, 5, 0));
        scene.AddInstance(box, Matrix4x4.Identity);

        SceneSnapshot snapshot = scene.Snapshot();
        Assert.Same(snapshot, scene.Snapshot()); // cached until something changes
        Assert.Equal([(0, 2), (2, 1)], snapshot.Ranges);
        Assert.Equal(new Vector4(10, 0, 0, MathF.Sqrt(3)), snapshot.Spheres[0], new Vector4Comparer());
        Assert.Equal(new Vector4(0, 5, 0, 6), snapshot.Spheres[2], new Vector4Comparer());
        Assert.True(snapshot.Archetypes[1].IsStreamed);

        scene.ClearInstances();
        Assert.NotSame(snapshot, scene.Snapshot());
        Assert.Equal(0, scene.InstanceCount);
        Assert.Equal(2, scene.ArchetypeCount);
    }

    [Fact]
    public void A_model_scene_sits_on_the_model_and_frames_its_own_bounds()
    {
        var model = new Model("box", [TestModels.Box(new Vector3(0, 0, 2), new Vector3(2, 2, 4))]);
        RenderScene scene = RenderScene.ForModel(model, ModelMeshes.Build(model));
        Assert.Equal(2, scene.Floor);
        BoundingSphere bounds = scene.Bounds();
        AssertClose(new Vector3(1, 1, 3), bounds.Center);
        Assert.Equal(model.Radius, bounds.Radius, 4);
    }

    [Fact]
    public void Culling_drops_what_is_out_of_view_and_buckets_the_rest_by_level()
    {
        var scene = new RenderScene("cull");
        int near = scene.Add(new Archetype("near", Content(Primitives.Box(new Vector3(-1), new Vector3(1))), [20, 100]));
        int streamed = scene.Add(new Archetype("streamed", new BoundingSphere(Vector3.Zero, 1), [1000], _ => throw new InvalidOperationException()));
        scene.AddInstance(near, Matrix4x4.CreateTranslation(0, 10, 0)); // level 0
        scene.AddInstance(near, Matrix4x4.CreateTranslation(0, 60, 0)); // level 1
        scene.AddInstance(near, Matrix4x4.CreateTranslation(0, 500, 0)); // too far
        scene.AddInstance(near, Matrix4x4.CreateTranslation(0, -10, 0)); // behind
        scene.AddInstance(streamed, Matrix4x4.CreateTranslation(0, 30, 0));

        var result = new CullResult();
        InstanceCuller.Cull(scene.Snapshot(), Ahead, LodPolicy.Default, a => a == near, _ => 2, result);
        Assert.Equal([new DrawRange(near, 0, 0, 1), new DrawRange(near, 1, 1, 1)], result.Ranges);
        Assert.Equal([0u, 1u], result.Visible[..result.VisibleCount]);
        Assert.Equal((streamed, 29f), (result.Missing.Single().Archetype, MathF.Round(result.Missing.Single().Distance)));
        Assert.Equal(5, result.Tested);
        Assert.Equal(2, result.Culled);
    }

    [Fact]
    public void Culling_in_parallel_matches_a_plain_test_of_every_instance()
    {
        (RenderScene scene, _) = BenchmarkScene.Create(new BenchmarkScene.Options(Instances: InstanceCuller.ParallelThreshold + 500, Archetypes: 12, TrianglesPerInstance: 60, BcTextures: false));
        SceneSnapshot snapshot = scene.Snapshot();
        FlyCamera start = BenchmarkScene.StartCamera(scene);
        CameraView view = CameraView.FromFly(start with { Position = start.Position * 0.4f }, 16 / 9f); // closer in, so some are culled
        var result = new CullResult();
        InstanceCuller.Cull(snapshot, view, LodPolicy.Default, _ => true, _ => 3, result);

        // The same decision made one instance at a time.
        var frustum = new Frustum(view.ViewProjection);
        var expected = new Dictionary<(int, int), int>();
        for (int a = 0; a < snapshot.Archetypes.Count; a++)
        {
            (int first, int count) = snapshot.Ranges[a];
            for (int i = first; i < first + count; i++)
            {
                Vector4 s = snapshot.Spheres[i];
                var centre = new Vector3(s.X, s.Y, s.Z);
                int lod = frustum.Intersects(centre, s.W) ? LodPolicy.Default.Select(MathF.Max(0, Vector3.Distance(centre, view.Eye) - s.W), snapshot.Archetypes[a].LodDistances) : -1;
                if (lod >= 0)
                {
                    expected[(a, lod)] = expected.GetValueOrDefault((a, lod)) + 1;
                }
            }
        }

        Assert.True(result.Culled > 0);
        Assert.Equal(expected.OrderBy(e => e.Key), result.Ranges.ToDictionary(r => (r.Archetype, r.Lod), r => r.Count).OrderBy(e => e.Key));
        Assert.Equal(snapshot.Instances.Length, result.VisibleCount + result.Culled);
    }

    [Theory]
    [InlineData(71, TextureFormat.BC1RgbaUnorm, TextureChannels.Rgba, false)]
    [InlineData(72, TextureFormat.BC1RgbaUnormSrgb, TextureChannels.Rgba, false)] // sRGB stays sRGB, so the GPU samples it linear
    [InlineData(80, TextureFormat.BC4RUnorm, TextureChannels.Red, false)]
    [InlineData(84, TextureFormat.BC5RGSnorm, TextureChannels.RedGreen, true)]
    [InlineData(95, TextureFormat.BC6HrgbUfloat, TextureChannels.Rgba, false)]
    [InlineData(99, TextureFormat.BC7RgbaUnormSrgb, TextureChannels.Rgba, false)]
    [InlineData(98, TextureFormat.BC7RgbaUnorm, TextureChannels.Rgba, false)]
    [InlineData(87, TextureFormat.Bgra8Unorm, TextureChannels.Rgba, false)]
    [InlineData(61, TextureFormat.R8Unorm, TextureChannels.Red, false)]
    public void Stored_formats_go_to_the_gpu_unchanged(int dxgi, TextureFormat expected, TextureChannels channels, bool signed)
    {
        GpuFormat format = GpuFormat.ForStored(DxgiFormats.Get(dxgi), bcSupported: true)!.Value;
        Assert.Equal((expected, channels, signed), (format.Format, format.Channels, format.Signed));
        Assert.Equal(DxgiFormats.Get(dxgi).ElementBytes, format.BlockBytes);
    }

    [Fact]
    public void Formats_the_gpu_cannot_take_are_decoded_instead()
    {
        Assert.Null(GpuFormat.ForStored(DxgiFormats.Get(65), bcSupported: true)); // A8
        Assert.Null(GpuFormat.ForStored(DxgiFormats.Get(2), bcSupported: true)); // 32-bit float: not filterable
        Assert.Null(GpuFormat.ForStored(DxgiFormats.Get(99), bcSupported: false)); // no BC support
        Assert.Equal(16, GpuFormat.ForStored(DxgiFormats.Get(98), true)!.Value.LevelBytes(2, 2)); // one whole block
        Assert.Equal(8 * 4, GpuFormat.ForStored(DxgiFormats.Get(71), true)!.Value.RowBytes(13));
    }

    [Fact]
    public void Stored_textures_are_read_as_stored_with_every_level_from_the_chosen_top()
    {
        var source = new BlockSource(DxgiFormats.Get(71), 64, 32, mips: 7);
        PreparedTexture all = TexturePreparer.Prepare(source.Stored, bcSupported: true);
        Assert.False(all.Decoded);
        Assert.Equal(TextureFormat.BC1RgbaUnorm, all.Format.Format);
        Assert.Equal((64, 32, 7), (all.Width, all.Height, all.Levels.Count));
        Assert.Equal(source.Level(0), all.Levels[0]);

        PreparedTexture capped = TexturePreparer.Prepare(source.Stored, bcSupported: true, maxSize: 16);
        Assert.Equal((16, 8, 5), (capped.Width, capped.Height, capped.Levels.Count));
        Assert.Equal(source.Level(2), capped.Levels[0]);

        PreparedTexture decoded = TexturePreparer.Prepare(source.Stored, bcSupported: false);
        Assert.True(decoded.Decoded);
        Assert.Equal(GpuFormat.Rgba8, decoded.Format);
        Assert.Equal(64 * 32 * 4, decoded.Levels[0].Length);

        // A level that cannot be read ends the chain.
        var broken = new BlockSource(DxgiFormats.Get(71), 64, 32, mips: 7, failFrom: 3);
        Assert.Equal(3, TexturePreparer.Prepare(broken.Stored, true).Levels.Count);
        Assert.Throws<InvalidDataException>(() => TexturePreparer.Prepare(new BlockSource(DxgiFormats.Get(71), 64, 32, 7, failFrom: 0).Stored, true));
    }

    [Fact]
    public void A_block_texture_whose_top_level_is_not_whole_blocks_is_decoded()
    {
        var source = new BlockSource(DxgiFormats.Get(71), 6, 6, mips: 1);
        PreparedTexture texture = TexturePreparer.Prepare(source.Stored, bcSupported: true);
        Assert.True(texture.Decoded);
        Assert.Equal(6 * 6 * 4, texture.Levels[0].Length);
    }

    [Fact]
    public void Images_get_a_box_filtered_mip_chain()
    {
        PreparedTexture texture = TexturePreparer.FromImage("red", TestModels.Solid(255, 0, 0, size: 8));
        Assert.Equal(4, texture.Levels.Count); // 8, 4, 2, 1
        Assert.Equal([255, 0, 0, 255], texture.Levels[^1]);
        Assert.Equal(0, TexturePreparer.TopLevel(4096, 1024, 13, maxSize: 4096));
        Assert.Equal(2, TexturePreparer.TopLevel(4096, 1024, 13, maxSize: 1024));
        Assert.Equal(0, TexturePreparer.TopLevel(4096, 4096, 1, maxSize: 16)); // no smaller level to take
    }

    [Fact]
    public void Materials_carry_stored_textures_and_decode_them_only_on_request()
    {
        var source = new BlockSource(DxgiFormats.Get(71), 8, 8, mips: 2);
        var model = new Model("m", [TestModels.Box(new(-1), new(1))], [new ModelMaterial("paint", new TextureRef("paint"), DiffuseTexture: source.Stored)]);
        Assert.True(model.Materials[0].HasDiffuse);
        Assert.Null(model.Materials[0].Image);
        MaterialDesc desc = MaterialDesc.From(model.Materials[0]);
        Assert.IsType<StoredTextureDesc>(desc.Diffuse);
        Assert.Null(desc.Normal);

        Model decoded = model.WithImages(64);
        Assert.Equal((8, 8), (decoded.Materials[0].Image!.Width, decoded.Materials[0].Image!.Height));
        Assert.Same(decoded, decoded.WithImages(64));
    }

    [Fact]
    public void The_benchmark_scene_has_the_promised_load_and_starts_with_all_of_it_in_view()
    {
        (RenderScene scene, long triangles) = BenchmarkScene.Create(new BenchmarkScene.Options(BcTextures: false));
        Assert.Equal(20_000, scene.InstanceCount);
        Assert.Equal(240, scene.ArchetypeCount);
        Assert.InRange(triangles, 14_000_000, 16_000_000);

        var result = new CullResult();
        InstanceCuller.Cull(scene.Snapshot(), CameraView.FromFly(BenchmarkScene.StartCamera(scene), 16 / 9f), LodPolicy.Highest, _ => true, _ => 3, result);
        Assert.Equal(20_000, result.VisibleCount);
        Assert.Equal(240, result.Ranges.Count);
    }

    [Fact]
    public void The_readout_says_how_fast_and_how_much()
    {
        var stats = new FrameStats(144.4, 0.512, 240, 20_000, 15_018_548, 11 << 20, 240, 0, 1920, 1080, "GPU", Problems: 1, LastProblem: "texture x: broken");
        Assert.Contains("144 fps", stats.Summary);
        Assert.Contains("15.0M triangles".Replace(".", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), stats.Summary);
        Assert.Contains("1 not shown: texture x: broken", stats.Summary);
        Assert.StartsWith("Drawn on change", (stats with { FramesPerSecond = 0 }).Summary);
    }

    internal static ArchetypeContent Content(Primitives.Shape shape, MaterialDesc? material = null)
    {
        var builder = new MeshBuilder();
        builder.AddPart(shape.Positions, shape.Indices, [], shape.TexCoords, [], 0);
        return new ArchetypeContent(builder.Build("shape"), [material ?? new MaterialDesc("plain")]);
    }

    private static void AssertClose(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 1e-3f, $"Expected {expected}, got {actual}.");

    private sealed class Vector4Comparer : IEqualityComparer<Vector4>
    {
        public bool Equals(Vector4 x, Vector4 y) => Vector4.Distance(x, y) < 1e-3f;

        public int GetHashCode(Vector4 obj) => 0;
    }

    /// <summary>A texture source of numbered blocks, so levels can be told apart.</summary>
    internal sealed class BlockSource : ITextureSource
    {
        private readonly int _failFrom;

        public BlockSource(DxgiFormatInfo format, int width, int height, int mips, int failFrom = int.MaxValue)
        {
            _failFrom = failFrom;
            Info = new TextureInfo { Index = 0, Name = "blocks", Width = width, Height = height, MipCount = mips, Format = format, TileBytes = 4096, DataOffset = 0, DataLength = 0 };
            Stored = new StoredTexture(this, Info, TilingRules.Default);
        }

        public TextureInfo Info { get; }

        public StoredTexture Stored { get; }

        public IReadOnlyList<TextureInfo> Textures => [Info];

        public byte[] Level(int mip)
        {
            int width = TextureExport.LevelWidth(Info, mip), height = TextureExport.LevelHeight(Info, mip);
            byte[] data = new byte[Info.Format.LevelBytes(width, height)];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(mip + (i % 7));
            }

            return data;
        }

        public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules) =>
            mip >= _failFrom ? throw new InvalidDataException($"Level {mip} is missing.") : Level(mip);
    }
}
