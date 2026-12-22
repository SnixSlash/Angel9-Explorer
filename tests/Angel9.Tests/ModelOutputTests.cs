using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Angel9.Formats.Models;

namespace Angel9.Tests;

/// <summary>Small models for tests.</summary>
internal static class TestModels
{
    /// <summary>An axis-aligned box from <paramref name="min"/> to <paramref name="max"/>, 8 vertices, 12 triangles.</summary>
    public static ModelMesh Box(Vector3 min, Vector3 max, int material = 0, string name = "box")
    {
        Vector3[] p =
        [
            new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z), new(max.X, max.Y, min.Z), new(min.X, max.Y, min.Z),
            new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z), new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z),
        ];
        int[] indices =
        [
            0, 2, 1, 0, 3, 2, // bottom
            4, 5, 6, 4, 6, 7, // top
            0, 1, 5, 0, 5, 4, // front (-y)
            2, 3, 7, 2, 7, 6, // back (+y)
            1, 2, 6, 1, 6, 5, // right (+x)
            3, 0, 4, 3, 4, 7, // left (-x)
        ];
        Vector3 centre = (min + max) / 2;
        Vector3[] normals = [.. p.Select(v => Vector3.Normalize(v - centre))];
        Vector2[] uvs = [.. p.Select(v => new Vector2(v.X > centre.X ? 1 : 0, v.Z > centre.Z ? 0 : 1))];
        return new ModelMesh(name, p, indices, normals, uvs, material);
    }

    public static ModelImage Solid(byte r, byte g, byte b, int size = 4)
    {
        byte[] rgba = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = (r, g, b, 255);
        }

        return new ModelImage(rgba, size, size);
    }
}

public class ModelTests
{
    [Fact]
    public void Bounds_and_counts_cover_every_mesh()
    {
        var model = new Model("m", [TestModels.Box(new(-1, -2, 0), new(1, 2, 3)), TestModels.Box(new(5, 0, 0), new(6, 1, 1))]);

        Assert.Equal(new Vector3(-1, -2, 0), model.BoundsMin);
        Assert.Equal(new Vector3(6, 2, 3), model.BoundsMax);
        Assert.Equal(16, model.VertexCount);
        Assert.Equal(24, model.TriangleCount);
    }

    [Fact]
    public void Meshes_reject_bad_indices()
    {
        Assert.Throws<ArgumentException>(() => new ModelMesh("m", [Vector3.Zero], [0, 0]));
        Assert.Throws<ArgumentException>(() => new ModelMesh("m", [Vector3.Zero], [0, 0, 1]));
        Assert.Throws<ArgumentException>(() => new ModelMesh("m", [Vector3.Zero], [0, 0, 0], normals: []));
    }

    [Fact]
    public void Camera_orbits_and_keeps_its_distance()
    {
        var camera = new OrbitCamera(0, 0, 10, Vector3.Zero);

        Assert.Equal(10, camera.Orbit(1.2f, 0.4f).Eye.Length(), 4);
        Assert.Equal(1.55f, camera.Orbit(0, 5).Pitch);
        Assert.Equal(5, camera.Zoom(0.5f).Distance);
        Assert.NotEqual(Vector3.Zero, camera.Pan(0.1f, 0.1f).Target);
    }
}

public sealed class ModelExportTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-models-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Model TexturedBox() => new(
        "box",
        [TestModels.Box(new(0, 0, 0), new(1, 2, 3))],
        [new ModelMaterial("paint", new TextureRef("paint"), TestModels.Solid(200, 10, 10))]);

    [Fact]
    public void Obj_holds_vertices_faces_materials_and_textures()
    {
        string path = Path.Combine(_directory, "box.obj");

        IReadOnlyList<string> written = ModelExport.WriteObj(TexturedBox(), path);

        string[] lines = File.ReadAllLines(path);
        Assert.Equal(8, lines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
        Assert.Equal(8, lines.Count(l => l.StartsWith("vt ", StringComparison.Ordinal)));
        Assert.Equal(8, lines.Count(l => l.StartsWith("vn ", StringComparison.Ordinal)));
        Assert.Equal(12, lines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));
        Assert.Contains("v 1 3 -2", lines); // (1, 2, 3) Z-up is (1, 3, -2) Y-up
        Assert.Contains("usemtl m0_paint", lines);
        Assert.Contains("map_Kd box_m0_paint.png", File.ReadAllLines(Path.Combine(_directory, "box.mtl")));
        Assert.Equal(3, written.Count);
        Assert.True(File.Exists(Path.Combine(_directory, "box_m0_paint.png")));
    }

    [Fact]
    public void Obj_face_indices_continue_across_meshes()
    {
        var model = new Model("two", [TestModels.Box(Vector3.Zero, Vector3.One), TestModels.Box(Vector3.One, new Vector3(2))]);
        string path = Path.Combine(_directory, "two.obj");

        ModelExport.WriteObj(model, path);

        string last = File.ReadAllLines(path).Last(l => l.StartsWith("f ", StringComparison.Ordinal));
        Assert.All(last.Split(' ').Skip(1), corner => Assert.InRange(int.Parse(corner.Split('/')[0]), 9, 16));
    }

    [Fact]
    public void Glb_is_valid_gltf_with_embedded_texture()
    {
        using var stream = new MemoryStream();
        ModelExport.WriteGlb(TexturedBox(), stream);
        byte[] glb = stream.ToArray();

        Assert.Equal(0x46546C67u, BinaryPrimitives.ReadUInt32LittleEndian(glb));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(4)));
        Assert.Equal((uint)glb.Length, BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(8)));
        int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        Assert.Equal(0x4E4F534Au, BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(16)));
        Assert.Equal(0, jsonLength % 4);
        int binStart = 20 + jsonLength;
        int binLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(binStart));
        Assert.Equal(0x004E4942u, BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(binStart + 4)));
        Assert.Equal(glb.Length, binStart + 8 + binLength);

        using JsonDocument json = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
        JsonElement root = json.RootElement;
        Assert.Equal("2.0", root.GetProperty("asset").GetProperty("version").GetString());
        Assert.Equal(binLength, root.GetProperty("buffers")[0].GetProperty("byteLength").GetInt32());
        JsonElement primitive = root.GetProperty("meshes")[0].GetProperty("primitives")[0];
        JsonElement position = root.GetProperty("accessors")[primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
        Assert.Equal(8, position.GetProperty("count").GetInt32());
        Assert.Equal([0f, 0, -2], position.GetProperty("min").EnumerateArray().Select(e => e.GetSingle()));
        Assert.Equal([1f, 3, 0], position.GetProperty("max").EnumerateArray().Select(e => e.GetSingle()));
        Assert.Equal(36, root.GetProperty("accessors")[primitive.GetProperty("indices").GetInt32()].GetProperty("count").GetInt32());
        Assert.Equal("image/png", root.GetProperty("images")[0].GetProperty("mimeType").GetString());
        Assert.Equal(0, root.GetProperty("materials")[0].GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32());

        foreach (JsonElement view in root.GetProperty("bufferViews").EnumerateArray())
        {
            Assert.InRange(view.GetProperty("byteOffset").GetInt32() + view.GetProperty("byteLength").GetInt32(), 0, binLength);
            Assert.Equal(0, view.GetProperty("byteOffset").GetInt32() % 4);
        }
    }

    [Fact]
    public void Glb_without_normals_uvs_or_materials_still_works()
    {
        var model = new Model("bare", [new ModelMesh("tri", [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2])]);
        using var stream = new MemoryStream();

        ModelExport.WriteGlb(model, stream);

        using JsonDocument json = JsonDocument.Parse(stream.ToArray().AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(stream.ToArray().AsSpan(12))));
        Assert.False(json.RootElement.TryGetProperty("materials", out _));
        Assert.Single(json.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0].GetProperty("attributes").EnumerateObject());
    }

    [Fact]
    public void Glb_carries_vertex_colours_only_for_meshes_without_texture_coordinates()
    {
        uint[] colours = [0xFF0000FF, 0xFF00FF00, 0xFFFF0000];
        var plain = new ModelMesh("plain", [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2], colors: colours);
        var mapped = new ModelMesh("mapped", [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0, 1, 2], texCoords: [Vector2.Zero, Vector2.UnitX, Vector2.UnitY], colors: colours);
        using var stream = new MemoryStream();

        ModelExport.WriteGlb(new Model("coloured", [plain, mapped]), stream);

        byte[] glb = stream.ToArray();
        int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        using JsonDocument json = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
        JsonElement root = json.RootElement;
        JsonElement attributes = root.GetProperty("meshes")[0].GetProperty("primitives")[0].GetProperty("attributes");
        JsonElement colour = root.GetProperty("accessors")[attributes.GetProperty("COLOR_0").GetInt32()];
        Assert.Equal(5121, colour.GetProperty("componentType").GetInt32());
        Assert.True(colour.GetProperty("normalized").GetBoolean());
        Assert.Equal("VEC4", colour.GetProperty("type").GetString());
        JsonElement view = root.GetProperty("bufferViews")[colour.GetProperty("bufferView").GetInt32()];
        int binStart = 20 + jsonLength + 8;
        Assert.Equal([255, 0, 0, 255], glb.AsSpan(binStart + view.GetProperty("byteOffset").GetInt32(), 4).ToArray().Select(b => (int)b));
        Assert.False(root.GetProperty("meshes")[1].GetProperty("primitives")[0].GetProperty("attributes").TryGetProperty("COLOR_0", out _));
    }
}

public class ModelRendererTests
{
    private static (byte R, byte G, byte B) Pixel(byte[] rgba, int width, int x, int y)
    {
        int o = ((y * width) + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2]);
    }

    private static (int Left, int Top, int Right, int Bottom) Drawn(byte[] rgba, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (Pixel(rgba, width, x, y) != ModelRenderer.Background)
                {
                    (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
                }
            }
        }

        return (left, top, right, bottom);
    }

    [Fact]
    public void A_framed_model_fills_the_middle_and_leaves_the_corners()
    {
        var model = new Model("box", [TestModels.Box(new(-1), new(1))]);

        byte[] rgba = ModelRenderer.Render(model, OrbitCamera.Frame(model), 64, 48);

        Assert.NotEqual(ModelRenderer.Background, Pixel(rgba, 64, 32, 24));
        Assert.Equal(ModelRenderer.Background, Pixel(rgba, 64, 0, 0));
        Assert.Equal(ModelRenderer.Background, Pixel(rgba, 64, 63, 47));
    }

    [Fact]
    public void Up_is_z()
    {
        // A tall thin column must come out taller than wide.
        var model = new Model("column", [TestModels.Box(new(-0.2f, -0.2f, 0), new(0.2f, 0.2f, 4))]);

        byte[] rgba = ModelRenderer.Render(model, OrbitCamera.Frame(model) with { Pitch = 0.1f }, 100, 100);

        (int left, int top, int right, int bottom) = Drawn(rgba, 100, 100);
        Assert.True(bottom - top > 3 * (right - left), $"{right - left} wide, {bottom - top} tall");
    }

    [Fact]
    public void Nearer_surfaces_hide_farther_ones()
    {
        // Red box in front of a blue one, as seen from the -y side.
        var model = new Model(
            "two",
            [TestModels.Box(new(-1, -1, -1), new(1, 0, 1), material: 0), TestModels.Box(new(-2, 2, -2), new(2, 3, 2), material: 1)],
            [new ModelMaterial("red", null, TestModels.Solid(255, 0, 0)), new ModelMaterial("blue", null, TestModels.Solid(0, 0, 255))]);
        var camera = new OrbitCamera(-MathF.PI / 2, 0, 12, Vector3.Zero);

        byte[] rgba = ModelRenderer.Render(model, camera, 80, 80);

        (byte r, byte g, byte b) = Pixel(rgba, 80, 40, 40);
        Assert.True(r > 100 && b == 0, $"centre is ({r}, {g}, {b})");
        Assert.True(Pixel(rgba, 80, 40, 28).B > 100, "the blue box shows above the red one");
    }

    [Fact]
    public void Untextured_and_wireframe_styles_change_the_image()
    {
        var model = new Model("box", [TestModels.Box(new(-1), new(1))], [new ModelMaterial("red", null, TestModels.Solid(255, 0, 0))]);
        OrbitCamera camera = OrbitCamera.Frame(model);

        byte[] textured = ModelRenderer.Render(model, camera, 64, 64);
        byte[] plain = ModelRenderer.Render(model, camera, 64, 64, new RenderStyle(Textured: false));
        byte[] wire = ModelRenderer.Render(model, camera, 64, 64, new RenderStyle(Wireframe: true));

        Assert.Equal(0, Pixel(textured, 64, 32, 32).B);
        Assert.NotEqual(0, Pixel(plain, 64, 32, 32).B);
        Assert.NotEqual(textured, wire);
    }

    [Fact]
    public void An_empty_model_draws_the_background() =>
        Assert.All(ModelRenderer.Render(new Model("none", []), new OrbitCamera(0, 0, 1, Vector3.Zero), 4, 4).Chunk(4), p => Assert.Equal(30, p[0]));
}
