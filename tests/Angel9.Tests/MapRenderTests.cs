using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.Tests;

/// <summary>
/// The one GPU device the tests share. wgpu-native failed to find an adapter when two test
/// classes opened their own devices at the same time, so they share this one and run in the
/// "GPU" collection, one class after another.
/// </summary>
internal static class TestGpu
{
    public const string Collection = "GPU";

    private static readonly Lazy<(GpuDevice? Device, string Problem)> Shared = new(() =>
    {
        GpuDevice? device = GpuDevice.TryCreate(out string problem);
        return (device, problem);
    });

    public static GpuDevice Require()
    {
        (GpuDevice? device, string problem) = Shared.Value;
        Assert.SkipWhen(device is null, $"No GPU here: {problem}");
        return device!;
    }
}

/// <summary>What the renderer gained for the world: instance sets, residency status, material alpha, picking, size culling.</summary>
[Collection(TestGpu.Collection)]
public class MapRenderTests
{
    private static readonly CameraView Front = CameraView.LookAt(new Vector3(0, -3, 0), Vector3.Zero, 0.8f, 1, 0.05f);

    [Fact]
    public void A_replaced_instance_set_is_drawn_as_it_is_with_its_tag_and_highlight()
    {
        var scene = new RenderScene("world");
        int a = scene.Add(new Archetype("a", new BoundingSphere(Vector3.Zero, 1), [float.PositiveInfinity], _ => throw new InvalidOperationException()));
        int b = scene.Add(new Archetype("b", new BoundingSphere(Vector3.Zero, 2), [float.PositiveInfinity], _ => throw new InvalidOperationException()));
        InstanceData[] instances = [InstanceData.From(Matrix4x4.CreateTranslation(1, 0, 0), Vector4.One), InstanceData.From(Matrix4x4.CreateTranslation(5, 0, 0), Vector4.One)];
        Vector4[] spheres = [.. instances.Select((d, i) => RenderScene.WorldSphere(d, new BoundingSphere(Vector3.Zero, i + 1)))];
        object tag = new();
        scene.ReplaceInstances(new InstanceSet(instances, spheres, [(0, 1), (1, 1)], tag) { Highlight = 1 });

        SceneSnapshot snapshot = scene.Snapshot();
        Assert.Same(instances, snapshot.Instances);
        Assert.Same(tag, snapshot.Tag);
        Assert.Equal(1, snapshot.Highlight);
        Assert.Equal([(0, 1), (1, 1)], snapshot.Ranges);
        Assert.Equal(new Vector4(5, 0, 0, 2), snapshot.Spheres[1]);
        Assert.Equal(2, scene.InstanceCount);

        // Archetypes added later have no instances until the next set.
        scene.Add(new Archetype("c", new BoundingSphere(Vector3.Zero, 1), [float.PositiveInfinity], _ => throw new InvalidOperationException()));
        Assert.Equal((0, 0), scene.Snapshot().Ranges[2]);

        Assert.Throws<ArgumentException>(() => scene.ReplaceInstances(new InstanceSet(instances, spheres, [(0, 1), (1, 1), (0, 0), (0, 0)])));
        Assert.Throws<ArgumentException>(() => scene.ReplaceInstances(new InstanceSet(instances, spheres, [(0, 3)])));

        Assert.Equal(ArchetypeStatus.NotLoaded, scene.StatusOf(b));
        int version = scene.StatusVersion;
        scene.SetStatus(b, ArchetypeStatus.Resident);
        Assert.Equal(ArchetypeStatus.Resident, scene.StatusOf(b));
        Assert.NotEqual(version, scene.StatusVersion);
        Assert.Equal(ArchetypeStatus.NotLoaded, scene.StatusOf(a));
        Assert.Equal(ArchetypeStatus.NotLoaded, scene.StatusOf(99));
    }

    [Fact]
    public void Instances_built_from_position_rotation_and_scale_match_the_matrix_way()
    {
        Quaternion rotation = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.4f, -0.3f, 1.1f));
        var position = new Vector3(100, -2000, 35);
        var scale = new Vector3(1.5f, 0.5f, 2);
        InstanceData direct = InstanceData.From(position, rotation, scale, Vector4.One);
        InstanceData viaMatrix = InstanceData.From(Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position), Vector4.One);
        foreach ((Vector4 x, Vector4 y) in new[] { (direct.Row0, viaMatrix.Row0), (direct.Row1, viaMatrix.Row1), (direct.Row2, viaMatrix.Row2) })
        {
            Assert.True(Vector4.Distance(x, y) < 1e-4f, $"{x} vs {y}");
        }
    }

    [Fact]
    public void Parts_that_share_a_material_are_joined_into_one_draw()
    {
        Vector3[] triangle = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY];
        var builder = new MeshBuilder { Edges = false, MergeParts = true };
        builder.AddPart(triangle, [0, 1, 2], [], [], [], material: 0);
        builder.AddPart(triangle, [0, 1, 2], [], [], [], material: 1);
        builder.AddPart(triangle, [0, 2, 1], [], [], [], material: 0);

        MeshData mesh = builder.Build("merged");
        MeshLod lod = Assert.Single(mesh.Lods);
        Assert.Equal(2, lod.Parts.Count);
        MeshPart first = lod.Parts.Single(p => p.Material == 0);
        Assert.Equal((6, 0), (first.IndexCount, first.BaseVertex));
        Assert.Equal([0u, 1, 2, 6, 8, 7], mesh.Indices.AsSpan(first.FirstIndex, first.IndexCount).ToArray()); // the third part's vertices start at 6
        Assert.Empty(mesh.Edges);
    }

    [Fact]
    public void Things_smaller_than_a_pixel_or_so_are_left_out()
    {
        var scene = new RenderScene("small");
        int tiny = scene.Add(new Archetype("tiny", RenderSceneTests.Content(Primitives.Box(new Vector3(-0.01f), new Vector3(0.01f)))));
        int big = scene.Add(new Archetype("big", RenderSceneTests.Content(Primitives.Box(new Vector3(-1), new Vector3(1)))));
        scene.AddInstance(tiny, Matrix4x4.CreateTranslation(0, 50, 0));
        scene.AddInstance(big, Matrix4x4.CreateTranslation(0, 50, 0));
        CameraView view = CameraView.LookAt(Vector3.Zero, new Vector3(0, 50, 0), 0.8f, 1, 0.05f);
        var result = new CullResult();

        InstanceCuller.Cull(scene.Snapshot(), view, LodPolicy.Default, _ => true, _ => 1, result);
        Assert.Equal(2, result.VisibleCount);

        // 1.5 pixels across at 1080 rows: the 2 cm box 50 m away is far smaller, the 2 m box is not.
        InstanceCuller.Cull(scene.Snapshot(), view, LodPolicy.Default, _ => true, _ => 1, result, 0.75f / view.PixelsPerUnitAtOne(1080));
        Assert.Equal(1, result.VisibleCount);
        Assert.Equal(big, result.Ranges[0].Archetype);
    }

    [Fact]
    public void The_shader_is_put_together_for_either_way_of_binding_materials()
    {
        string classic = SceneRenderer.ShaderSource(bindless: false, 0);
        string bindless = SceneRenderer.ShaderSource(bindless: true, 2048);
        Assert.DoesNotContain("//#BINDINGS", classic, StringComparison.Ordinal);
        Assert.Contains("material_values", classic, StringComparison.Ordinal);
        Assert.Contains("binding_array<texture_2d<f32>, 2048>", bindless, StringComparison.Ordinal);
        Assert.DoesNotContain("TEXTURE_COUNT", bindless, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, RenderBucket.Opaque, MaterialAlpha.Opaque)]
    [InlineData(3, RenderBucket.Cutout, MaterialAlpha.Cutout)]
    [InlineData(0x83, RenderBucket.Cutout, MaterialAlpha.Cutout)] // the high bits are another flag
    [InlineData(1, RenderBucket.Alpha, MaterialAlpha.Blend)]
    [InlineData(2, RenderBucket.Decal, MaterialAlpha.Decal)]
    [InlineData(6, RenderBucket.Water, MaterialAlpha.Water)]
    public void A_shaders_render_bucket_says_how_its_alpha_is_drawn(byte stored, RenderBucket bucket, MaterialAlpha alpha)
    {
        var drawable = new SyntheticDrawable("leaves.#dr", [ModelTestData.One(ModelTestData.Triangle())]) { Shaders = [new SyntheticShader(0x255417C3) { Bucket = stored }] };
        (byte[] system, byte[] graphics) = ModelTestData.Drawable(drawable);
        ModelResource resource = ModelResource.TryRead(new ResourceData(system, graphics))!;
        Model model = resource.Decode(resource.Drawables[0], 0, Core.Naming.NameDictionary.Empty, TilingRules.Default, ModelResource.TexturesUndecoded);

        ModelMaterial material = Assert.Single(model.Materials);
        Assert.Equal(bucket, material.Bucket);
        Assert.Equal(alpha, MaterialDesc.From(material).Alpha);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_click_finds_the_instance_under_it_and_how_far_it_is(bool highlight)
    {
        GpuDevice device = RequireGpu();
        using var renderer = new SceneRenderer(device);
        var scene = new RenderScene("pick");
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-0.5f), new Vector3(0.5f)))));
        scene.AddInstances(box, [Matrix4x4.CreateTranslation(-1, 0, 0), Matrix4x4.CreateTranslation(1, 0, 0)]);
        renderer.SetScene(scene);
        RenderSettings settings = RenderSettings.Default with { Samples = 1, Lighting = highlight ? SceneLighting.Sun : SceneLighting.Headlight };
        renderer.RenderToImage(128, 128, Front, settings, out _);

        // The right box covers the right of the view; between the boxes there is only background.
        PickResult? right = renderer.Pick(100, 64, 128, 128, Front, settings);
        Assert.NotNull(right);
        Assert.Equal(1, right.Instance);
        Assert.InRange(right.Distance, 2.4f, 2.8f); // the box's near face, 2.5 m off at the centre line
        Assert.InRange(right.Point.Y, -0.55f, -0.45f);
        Assert.Equal(0, renderer.Pick(28, 64, 128, 128, Front, settings)!.Instance);
        Assert.Null(renderer.Pick(64, 64, 128, 128, Front, settings));
        Assert.Null(renderer.Pick(-1, 64, 128, 128, Front, settings));
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void Cut_out_materials_leave_holes_where_their_alpha_is_low()
    {
        GpuDevice device = RequireGpu();
        using var renderer = new SceneRenderer(device);

        // An 8×8 white texture, its left half transparent.
        byte[] rgba = new byte[8 * 8 * 4];
        for (int i = 0; i < 64; i++)
        {
            rgba[(i * 4) + 0] = rgba[(i * 4) + 1] = rgba[(i * 4) + 2] = 255;
            rgba[(i * 4) + 3] = (byte)(i % 8 < 4 ? 0 : 255);
        }

        PreparedTexture texture = TexturePreparer.FromImage("leaf", new ModelImage(rgba, 8, 8), srgb: true);
        foreach (MaterialAlpha alpha in new[] { MaterialAlpha.Opaque, MaterialAlpha.Cutout })
        {
            Vector3[] positions = [new(-2, 0, -2), new(2, 0, -2), new(2, 0, 2), new(-2, 0, 2)];
            Vector2[] uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
            var builder = new MeshBuilder();
            builder.AddPart(positions, [0, 1, 2, 0, 2, 3], [], uvs, [], 0);
            var scene = new RenderScene("quad");
            int quad = scene.Add(new Archetype("quad", new ArchetypeContent(builder.Build("quad"), [new MaterialDesc("leaf", new PreparedTextureDesc(texture), Alpha: alpha)])));
            scene.AddInstance(quad, Matrix4x4.Identity);
            renderer.SetScene(scene);
            renderer.FinishLoading(Front, RenderSettings.Default, TimeSpan.FromSeconds(10));

            foreach (int samples in new[] { 1, 4 })
            {
                byte[] image = renderer.RenderToImage(128, 128, Front, RenderSettings.Default with { Samples = samples }, out _);
                (int r, _, _) = Pixel(image, 20, 64);
                (int r2, _, _) = Pixel(image, 108, 64);
                Assert.InRange(r2, 240, 255); // the opaque half is white, lit full on
                if (alpha == MaterialAlpha.Cutout)
                {
                    Assert.Equal(30, r); // the background shows through the hole
                }
                else
                {
                    Assert.InRange(r, 240, 255); // opaque materials ignore alpha
                }
            }
        }

        Assert.Empty(device.TakeErrors());
    }

    private static GpuDevice RequireGpu() => TestGpu.Require();

    private static (int R, int G, int B) Pixel(byte[] rgba, int x, int y)
    {
        int o = ((y * 128) + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2]);
    }
}
