using System.Numerics;
using Angel9.Render.Gpu;
using Silk.NET.WebGPU;

namespace Angel9.Render.Scene;

/// <summary>
/// A synthetic city for measuring the renderer: towers, rocks and rings, each archetype with
/// three levels of detail and a procedural BC1 texture, scattered as instances over a square.
/// The defaults give 20,000 instances and about 15 million triangles at level 0, the load the
/// 6stars Metal viewer was reported drawing at 35 fps.
/// </summary>
public static class BenchmarkScene
{
    public sealed record Options(int Instances = 20_000, int Archetypes = 240, int TrianglesPerInstance = 750, int Seed = 1, bool BcTextures = true);

    /// <summary>The scene and how many triangles it has with every instance at level 0.</summary>
    public static (RenderScene Scene, long Triangles) Create(Options? options = null)
    {
        options ??= new Options();
        var random = new Random(options.Seed);
        var scene = new RenderScene("Benchmark") { Floor = 0 };
        PreparedTexture[] textures = [.. Enumerable.Range(0, 8).Select(i => MakeTexture(i, options.BcTextures))];

        var archetypes = new int[options.Archetypes];
        var levelZero = new int[options.Archetypes];
        for (int a = 0; a < options.Archetypes; a++)
        {
            // Spread triangle counts ±30% around the target, so the mean stays on it.
            float detail = options.TrianglesPerInstance * (0.7f + (0.6f * a / Math.Max(1, options.Archetypes - 1)));
            (MeshData mesh, int triangles) = MakeArchetype(a % 3, detail, random);
            levelZero[a] = triangles;
            var material = new MaterialDesc($"bench {a}", new PreparedTextureDesc(textures[a % textures.Length]));
            float radius = mesh.Bounds.Radius;
            float[] distances = LodPolicy.DistancesFor(radius, [.. mesh.Lods.Select(l => l.TriangleCount)], pixelsPerUnitAtOne: 1300);
            archetypes[a] = scene.Add(new Archetype($"bench_{a:000}", new ArchetypeContent(mesh, [material]), distances));
        }

        // Instances on a jittered grid, 14 m apart, turned and scaled at random.
        int side = (int)MathF.Ceiling(MathF.Sqrt(options.Instances));
        const float spacing = 14;
        long total = 0;
        var batch = new List<Matrix4x4>[options.Archetypes];
        for (int i = 0; i < options.Instances; i++)
        {
            int a = random.Next(options.Archetypes);
            float x = ((i % side) - (side / 2f)) * spacing + ((random.NextSingle() - 0.5f) * spacing * 0.5f);
            float y = ((i / side) - (side / 2f)) * spacing + ((random.NextSingle() - 0.5f) * spacing * 0.5f);
            float scale = 0.8f + (random.NextSingle() * 0.5f);
            Matrix4x4 transform = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationZ(random.NextSingle() * MathF.Tau) * Matrix4x4.CreateTranslation(x, y, 0);
            (batch[a] ??= []).Add(transform);
            total += levelZero[a];
        }

        for (int a = 0; a < options.Archetypes; a++)
        {
            if (batch[a] is { } list)
            {
                scene.AddInstances(archetypes[a], list.ToArray());
            }
        }

        return (scene, total);
    }

    /// <summary>Where to start: above one corner, looking across the whole field, with every instance in view.</summary>
    public static FlyCamera StartCamera(RenderScene scene)
    {
        BoundingSphere bounds = scene.Bounds();
        float r = bounds.Radius;
        // Far enough back that every instance is in view at 4:3 and wider, so the whole load is drawn.
        return new FlyCamera(bounds.Center + new Vector3(-r * 1.15f, -r * 1.15f, r * 0.9f), MathF.PI / 4, -0.56f, Speed: 60, Near: 0.25f);
    }

    private static (MeshData Mesh, int Triangles) MakeArchetype(int kind, float triangles, Random random)
    {
        var builder = new MeshBuilder();
        int levelZero = 0;
        for (int lod = 0; lod < 3; lod++)
        {
            float t = triangles / MathF.Pow(4, lod);
            Primitives.Shape shape = kind switch
            {
                // Tower: 2·s·stories + s triangles; stories ≈ s / 1.7.
                0 => Tower(t, random),
                // Rock: 2·s·(r − 1), r ≈ s / 2.
                1 => Rock(t, random),
                // Ring: 2·major·minor, minor ≈ major / 1.5.
                _ => Ring(t),
            };
            builder.AddPart(shape.Positions, shape.Indices, [], shape.TexCoords, [], 0);
            builder.EndLod();
            levelZero = lod == 0 ? shape.TriangleCount : levelZero;
        }

        return (builder.Build($"bench kind {kind}"), levelZero);

        static Primitives.Shape Tower(float t, Random random)
        {
            int s = Math.Max(4, (int)MathF.Round(MathF.Sqrt(t * 0.85f)));
            int stories = Math.Max(1, (int)MathF.Round((t - s) / (2f * s)));
            return Primitives.Tower(3 + (random.NextSingle() * 3), 10 + (random.NextSingle() * 30), s, stories);
        }

        static Primitives.Shape Rock(float t, Random random)
        {
            int s = Math.Max(4, (int)MathF.Round(MathF.Sqrt(t)));
            int rings = Math.Max(2, (int)MathF.Round(t / (2f * s)) + 1);
            Primitives.Shape sphere = Primitives.Sphere(4 + (random.NextSingle() * 3), s, rings, 0.12f, random.Next(100));
            return sphere with { Positions = [.. sphere.Positions.Select(p => p + new Vector3(0, 0, 3))] };
        }

        static Primitives.Shape Ring(float t)
        {
            int major = Math.Max(3, (int)MathF.Round(MathF.Sqrt(t * 0.75f)));
            int minor = Math.Max(3, (int)MathF.Round(t / (2f * major)));
            Primitives.Shape torus = Primitives.Torus(5, 1.4f, major, minor);
            return torus with { Positions = [.. torus.Positions.Select(p => new Vector3(p.X, p.Z, p.Y + 6.5f))] };
        }
    }

    /// <summary>A 256² texture with every mip: bricks, tiles or stripes in one of eight colour pairs, as BC1 blocks or RGBA.</summary>
    public static PreparedTexture MakeTexture(int index, bool bc)
    {
        (Vector3 A, Vector3 B)[] palettes =
        [
            (new(0.70f, 0.38f, 0.28f), new(0.82f, 0.78f, 0.70f)),
            (new(0.36f, 0.48f, 0.62f), new(0.80f, 0.84f, 0.88f)),
            (new(0.42f, 0.56f, 0.30f), new(0.70f, 0.74f, 0.50f)),
            (new(0.60f, 0.58f, 0.55f), new(0.30f, 0.30f, 0.32f)),
            (new(0.78f, 0.66f, 0.38f), new(0.50f, 0.36f, 0.22f)),
            (new(0.55f, 0.32f, 0.52f), new(0.85f, 0.80f, 0.84f)),
            (new(0.25f, 0.55f, 0.55f), new(0.85f, 0.85f, 0.70f)),
            (new(0.85f, 0.85f, 0.85f), new(0.45f, 0.40f, 0.36f)),
        ];
        (Vector3 a, Vector3 b) = palettes[index % palettes.Length];
        const int size = 256;
        var levels = new List<byte[]>();
        for (int level = 0; (size >> level) >= 1; level++)
        {
            int width = size >> level;
            if (bc)
            {
                int blocks = Math.Max(1, width / 4);
                byte[] data = new byte[blocks * blocks * 8];
                for (int by = 0; by < blocks; by++)
                {
                    for (int bx = 0; bx < blocks; bx++)
                    {
                        // One colour per block, from the pattern at the block's centre in level-0 texels.
                        float scale = size / (float)(blocks * 4);
                        Vector3 colour = Pattern(index, ((bx * 4) + 2) * scale, ((by * 4) + 2) * scale, a, b);
                        ushort c = Rgb565(colour);
                        int o = ((by * blocks) + bx) * 8;
                        data[o] = (byte)c;
                        data[o + 1] = (byte)(c >> 8);
                        data[o + 2] = (byte)c;
                        data[o + 3] = (byte)(c >> 8);
                    }
                }

                levels.Add(data);
            }
            else
            {
                byte[] data = new byte[width * width * 4];
                float scale = size / (float)width;
                for (int y = 0; y < width; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        Vector3 colour = Pattern(index, (x + 0.5f) * scale, (y + 0.5f) * scale, a, b);
                        int o = ((y * width) + x) * 4;
                        (data[o], data[o + 1], data[o + 2], data[o + 3]) = ((byte)(colour.X * 255), (byte)(colour.Y * 255), (byte)(colour.Z * 255), 255);
                    }
                }

                levels.Add(data);
            }
        }

        GpuFormat format = bc ? new GpuFormat(TextureFormat.BC1RgbaUnormSrgb, 4, 8, TextureChannels.Rgba, Srgb: true) : GpuFormat.Rgba8Srgb;
        return new PreparedTexture($"bench texture {index}", format, size, size, levels, Decoded: !bc);
    }

    private static Vector3 Pattern(int kind, float x, float y, Vector3 a, Vector3 b) => (kind % 3) switch
    {
        // Bricks 32×16 with 4-texel mortar, every other row offset.
        0 => ((int)(y / 16) % 2 == 0 ? x : x + 16) % 32 < 28 && y % 16 < 12 ? a : b,
        // Tiles 32×32 with a 4-texel gap.
        1 => x % 32 < 28 && y % 32 < 28 ? a : b,
        // Stripes.
        _ => (x + y) % 48 < 24 ? a : b,
    };

    private static ushort Rgb565(Vector3 c) =>
        (ushort)(((int)(Math.Clamp(c.X, 0, 1) * 31) << 11) | ((int)(Math.Clamp(c.Y, 0, 1) * 63) << 5) | (int)(Math.Clamp(c.Z, 0, 1) * 31));
}
