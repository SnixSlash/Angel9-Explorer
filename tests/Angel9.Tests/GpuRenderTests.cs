using System.Numerics;
using Angel9.Formats.Textures;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;

namespace Angel9.Tests;

/// <summary>
/// Draws on the real GPU, off screen, and reads the pixels back. Skipped where no GPU (or no
/// wgpu-native for the platform) is available.
/// </summary>
[Collection(TestGpu.Collection)]
public class GpuRenderTests
{

    private static readonly CameraView Front = CameraView.LookAt(new Vector3(0, -3, 0), Vector3.Zero, 0.8f, 1, 0.05f);

    [Fact]
    public void A_textured_box_is_drawn_and_the_background_left_alone()
    {
        GpuDevice device = RequireGpu();
        using var renderer = new SceneRenderer(device);
        var scene = new RenderScene("box");
        int box = scene.Add(new Archetype("box", RenderSceneTests.Content(Primitives.Box(new Vector3(-1), new Vector3(1)), new MaterialDesc("bricks", new PreparedTextureDesc(BenchmarkScene.MakeTexture(0, device.SupportsBc))))));
        scene.AddInstance(box, Matrix4x4.Identity);
        renderer.SetScene(scene);
        var rig = new CameraRig();
        rig.Frame(scene.Bounds());

        byte[] image = Draw(renderer, rig.View(1), RenderSettings.Default with { Wireframe = true, Grid = true }, out FrameStats stats);
        Assert.Equal((30, 30, 30), Pixel(image, 0, 0));
        Assert.NotEqual((30, 30, 30), Pixel(image, 64, 64));
        Assert.Equal(12, stats.Triangles);
        Assert.Equal(3, stats.DrawCalls); // mesh, wireframe, grid
        Assert.Empty(device.TakeErrors());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_bc1_texture_reaches_the_screen_unchanged_with_and_without_bc_support(bool bc)
    {
        GpuDevice device = RequireGpu();
        Assert.SkipWhen(bc && !device.SupportsBc, "This GPU has no BC texture support.");
        using var renderer = new SceneRenderer(device);

        // Solid red BC1 blocks (565: 0xF800), read as stored or decoded on the CPU.
        var red = new SolidSource(DxgiFormats.Get(71), 16, [0x00, 0xF8, 0x00, 0xF8, 0, 0, 0, 0]);
        // A flat BC5 normal map (X = Y = 0): the shading must not change.
        var flat = new SolidSource(DxgiFormats.Get(83), 16, [0x80, 0x80, 0, 0, 0, 0, 0, 0, 0x80, 0x80, 0, 0, 0, 0, 0, 0]);
        var material = new MaterialDesc("red", new PreparedTextureDesc(TexturePreparer.Prepare(red.Stored, bc)), new PreparedTextureDesc(TexturePreparer.Prepare(flat.Stored, bc)));
        RenderScene scene = Quad(material);
        renderer.SetScene(scene);
        renderer.FinishLoading(Front, RenderSettings.Default, TimeSpan.FromSeconds(10));

        byte[] image = Draw(renderer, Front, RenderSettings.Default, out _);
        (int r, int g, int b) = Pixel(image, 64, 64);
        Assert.InRange(r, 245, 255); // facing the viewer, the light is full
        Assert.InRange(g, 0, 8);
        Assert.InRange(b, 0, 8);

        // Untextured, the same quad is the plain grey.
        image = Draw(renderer, Front, RenderSettings.Default with { Textured = false }, out _);
        Assert.Equal((199, 199, 204), Pixel(image, 64, 64), new NearComparer(3));
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void A_streamed_archetype_loads_when_seen_and_is_evicted_beyond_the_budget_when_not()
    {
        GpuDevice device = RequireGpu();
        using var renderer = new SceneRenderer(device);
        var scene = new RenderScene("streamed");
        int loads = 0;
        ArchetypeContent Load(CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            return RenderSceneTests.Content(Primitives.Sphere(1, 16, 8));
        }

        int left = scene.Add(new Archetype("left", new BoundingSphere(Vector3.Zero, 1), [1000], Load));
        int right = scene.Add(new Archetype("right", new BoundingSphere(Vector3.Zero, 1), [1000], Load));
        scene.AddInstance(left, Matrix4x4.CreateTranslation(-100, 0, 0));
        scene.AddInstance(right, Matrix4x4.CreateTranslation(100, 0, 0));
        renderer.SetScene(scene);
        RenderSettings tight = RenderSettings.Default with { MemoryBudget = 1 };
        CameraView atLeft = CameraView.LookAt(new Vector3(-100, -5, 0), new Vector3(-100, 0, 0), 0.8f, 1, 0.05f);
        CameraView atRight = CameraView.LookAt(new Vector3(100, -5, 0), new Vector3(100, 0, 0), 0.8f, 1, 0.05f);

        Draw(renderer, atLeft, tight, out FrameStats first);
        Assert.Equal(0, first.Instances); // not loaded yet: requested
        renderer.FinishLoading(atLeft, tight, TimeSpan.FromSeconds(10));
        Draw(renderer, atLeft, tight, out FrameStats loaded);
        Assert.Equal((1, 1), (loaded.Instances, loaded.Resident));

        renderer.FinishLoading(atRight, tight, TimeSpan.FromSeconds(10));
        Draw(renderer, atRight, tight, out FrameStats moved);
        Assert.Equal((1, 1), (moved.Instances, moved.Resident)); // the left one went to make room
        Assert.Equal(2, loads);
        Assert.Empty(device.TakeErrors());
    }

    [Fact]
    public void The_benchmark_draws_every_instance_at_full_detail_in_one_draw_per_archetype()
    {
        GpuDevice device = RequireGpu();
        using var renderer = new SceneRenderer(device);
        (RenderScene scene, long triangles) = BenchmarkScene.Create(new BenchmarkScene.Options(BcTextures: device.SupportsBc));
        renderer.SetScene(scene);
        CameraView view = CameraView.FromFly(BenchmarkScene.StartCamera(scene), 16 / 9f);
        RenderSettings settings = RenderSettings.Default with { Lod = LodPolicy.Highest };
        renderer.FinishLoading(view, settings, TimeSpan.FromSeconds(20));

        renderer.RenderToImage(320, 180, view, settings, out FrameStats stats);
        Assert.Equal((20_000, triangles, 240), (stats.Instances, stats.Triangles, stats.DrawCalls));
        Assert.Empty(device.TakeErrors());
    }

    private static GpuDevice RequireGpu() => TestGpu.Require();

    private static byte[] Draw(SceneRenderer renderer, CameraView view, RenderSettings settings, out FrameStats stats) =>
        renderer.RenderToImage(128, 128, view, settings with { Samples = 1 }, out stats);

    private static (int R, int G, int B) Pixel(byte[] rgba, int x, int y)
    {
        int o = ((y * 128) + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2]);
    }

    /// <summary>A 2×2 quad facing −Y (towards <see cref="Front"/>), filling the view.</summary>
    private static RenderScene Quad(MaterialDesc material)
    {
        Vector3[] positions = [new(-2, 0, -2), new(2, 0, -2), new(2, 0, 2), new(-2, 0, 2)];
        Vector2[] uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        var builder = new MeshBuilder();
        builder.AddPart(positions, [0, 1, 2, 0, 2, 3], [], uvs, [], 0);
        var scene = new RenderScene("quad");
        int quad = scene.Add(new Archetype("quad", new ArchetypeContent(builder.Build("quad"), [material])));
        scene.AddInstance(quad, Matrix4x4.Identity);
        return scene;
    }

    private sealed class NearComparer(int tolerance) : IEqualityComparer<(int, int, int)>
    {
        public bool Equals((int, int, int) x, (int, int, int) y) =>
            Math.Abs(x.Item1 - y.Item1) <= tolerance && Math.Abs(x.Item2 - y.Item2) <= tolerance && Math.Abs(x.Item3 - y.Item3) <= tolerance;

        public int GetHashCode((int, int, int) obj) => 0;
    }

    /// <summary>A texture whose every block is the same, with a full mip chain.</summary>
    private sealed class SolidSource : ITextureSource
    {
        private readonly byte[] _block;

        public SolidSource(DxgiFormatInfo format, int size, byte[] block)
        {
            _block = block;
            Info = new TextureInfo { Index = 0, Name = "solid", Width = size, Height = size, MipCount = BitOperations(size), Format = format, TileBytes = 4096, DataOffset = 0, DataLength = 0 };
            Stored = new Angel9.Formats.Models.StoredTexture(this, Info, TilingRules.Default);
        }

        public TextureInfo Info { get; }

        public Angel9.Formats.Models.StoredTexture Stored { get; }

        public IReadOnlyList<TextureInfo> Textures => [Info];

        public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules)
        {
            int blocks = texture.Format.ElementsAcross(TextureExport.LevelWidth(texture, mip)) * texture.Format.ElementsAcross(TextureExport.LevelHeight(texture, mip));
            byte[] data = new byte[blocks * _block.Length];
            for (int i = 0; i < blocks; i++)
            {
                _block.CopyTo(data, i * _block.Length);
            }

            return data;
        }

        private static int BitOperations(int size) => System.Numerics.BitOperations.Log2((uint)size) + 1;
    }
}
