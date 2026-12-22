using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>The geometry decoder against the vectors PercyStar's tests describe (re-created from the description).</summary>
public sealed class GeometryDecoderTests
{
    private static readonly Vector3[] TrianglePositions = [new(-4, 0, 3), new(4, 0, 3), new(0, 5, -1)];

    private static void W32(byte[] data, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);

    private static void WF(byte[] data, int at, params float[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at + (i * 4)), values[i]);
        }
    }

    /// <summary>Float positions at <paramref name="s"/>, float texture coordinates 36 bytes later.</summary>
    private static byte[] FloatFixture(int s)
    {
        byte[] blob = new byte[s + 60];
        W32(blob, 0, ((uint)s << 7) | 99);
        W32(blob, 12, ((uint)(s + 36) << 7) | 66);
        WF(blob, s, -4, 0, 3, 4, 0, 3, 0, 5, -1);
        WF(blob, s + 36, 0, 0, 1, 0, 0.5f, 1);
        return blob;
    }

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public void Float_positions_and_texture_coordinates(int s)
    {
        VertexStreams streams = GeometryDecoder.DecodeVertices(FloatFixture(s), declaredCount: null);
        Assert.Equal(TrianglePositions, streams.Positions);
        Assert.Equal([new Vector2(0, 0), new Vector2(1, 0), new Vector2(0.5f, 1)], streams.TexCoords!);
        Assert.False(streams.Packed);
        Assert.Null(streams.Note);
    }

    [Fact]
    public void A_compact_buffer_without_texture_coordinates_still_decodes()
    {
        byte[] blob = FloatFixture(64)[..100];
        W32(blob, 12, 0);
        VertexStreams streams = GeometryDecoder.DecodeVertices(blob, null);
        Assert.Equal(TrianglePositions, streams.Positions);
        Assert.Null(streams.TexCoords);
    }

    [Fact]
    public void Float_positions_ignore_the_packing_header()
    {
        byte[] blob = FloatFixture(128);
        WF(blob, 96, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN);
        Assert.Equal(TrianglePositions, GeometryDecoder.DecodeVertices(blob, null).Positions);
    }

    [Fact]
    public void The_next_stream_ends_the_positions()
    {
        byte[] blob = FloatFixture(96);
        W32(blob, 12, 0);
        W32(blob, 48, (132u << 7) | 17);
        Assert.Equal(3, GeometryDecoder.DecodeVertices(blob, null).Positions.Length);

        // Without that word the positions would run to the end of the buffer.
        W32(blob, 48, 0);
        Assert.Equal(5, GeometryDecoder.DecodeVertices(blob, null).Positions.Length);
    }

    [Fact]
    public void A_declared_count_wins_and_a_count_that_does_not_fit_is_noted()
    {
        byte[] blob = FloatFixture(128);
        Assert.Equal(2, GeometryDecoder.DecodeVertices(blob, declaredCount: 2).Positions.Length);

        VertexStreams streams = GeometryDecoder.DecodeVertices(blob, declaredCount: 50);
        Assert.Equal(3, streams.Positions.Length);
        Assert.Contains("declared 50 vertices do not fit", streams.Note);
    }

    [Fact]
    public void Broken_vertex_buffers_are_rejected()
    {
        byte[] far = FloatFixture(128);
        W32(far, 0, (4096u << 7) | 99);
        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(far, null));

        byte[] notNumber = FloatFixture(128);
        WF(notNumber, 128 + 4, float.NaN);
        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(notNumber, null));

        byte[] unknown = FloatFixture(128);
        W32(unknown, 0, (128u << 7) | 98);
        Assert.Contains("0x62", Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(unknown, null)).Message);

        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(new byte[63], null));
        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(new byte[256], null));
    }

    /// <summary>164 bytes: packed positions at 128 (scale 0.001, origin 0), SNORM16 texture coordinates at 152.</summary>
    private static byte[] PackedFixture(uint axis)
    {
        byte[] blob = new byte[164];
        W32(blob, 0, (128u << 7) | 66);
        W32(blob, 12, (152u << 7) | 40);
        W32(blob, 108, axis);
        WF(blob, 112, 0.001f, 0.001f, 0.001f);
        byte[] vertex = [0x56, 0x12, 0x34, 0x05, 0x78, 0x09, 0xBC, 0x0A];
        vertex.CopyTo(blob, 128);
        BinaryPrimitives.WriteInt16LittleEndian(blob.AsSpan(152), -4096);
        return blob;
    }

    [Fact]
    public void Packed_fields_split_as_reported()
    {
        Assert.Equal((0x053412u, 0x097856u, 0x0ABCu), GeometryDecoder.Unpack(BinaryPrimitives.ReadUInt64LittleEndian(PackedFixture(2).AsSpan(128))));
    }

    [Theory]
    [InlineData(2u, 0, 1, 2)]
    [InlineData(1u, 1, 2, 0)]
    [InlineData(0u, 2, 1, 0)]
    public void Packed_positions_are_reordered_by_the_axis_value(uint axis, int x, int y, int z)
    {
        VertexStreams streams = GeometryDecoder.DecodeVertices(PackedFixture(axis), null);
        float[] p = [0x053412 * 0.001f, 0x097856 * 0.001f, 0x0ABC * 0.001f];
        Assert.True(streams.Packed);
        Assert.Equal(3, streams.Positions.Length);
        Assert.Equal(p[x], streams.Positions[0].X, 2);
        Assert.Equal(p[y], streams.Positions[0].Y, 2);
        Assert.Equal(p[z], streams.Positions[0].Z, 2);

        // No scale at +124, so SNORM16 divides by 8192 as PercyStar does.
        Assert.Equal(-0.5f, streams.TexCoords![0].X);
    }

    [Fact]
    public void A_zero_scale_is_allowed_and_a_missing_one_is_not()
    {
        byte[] blob = new byte[152];
        W32(blob, 0, (128u << 7) | 66);
        W32(blob, 108, 2);
        WF(blob, 112, 1, 1, 0);
        blob[129] = 1;
        blob[134] = 1;
        Assert.Equal(new Vector3(1, 0, 0), GeometryDecoder.DecodeVertices(blob, null).Positions[0]);

        WF(blob, 112, float.NaN);
        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeVertices(blob, null));
    }

    [Fact]
    public void Snorm_texture_coordinates_use_the_scale_at_124()
    {
        byte[] blob = PackedFixture(2);
        WF(blob, 124, 2f);
        BinaryPrimitives.WriteInt16LittleEndian(blob.AsSpan(152), 32767);
        BinaryPrimitives.WriteInt16LittleEndian(blob.AsSpan(154), -32768);
        Vector2 uv = GeometryDecoder.DecodeVertices(blob, null).TexCoords![0];
        Assert.Equal(2f, uv.X, 4);
        Assert.Equal(-2f, uv.Y, 4); // clamped to -1 before scaling
    }

    [Fact]
    public void One_meshlet_from_PercyStars_test()
    {
        byte[] blob = new byte[12 + 16 + 4 + 6];
        W32(blob, 0, 0x8000_0001);
        W32(blob, 4, 1);
        W32(blob, 8, 3);
        W32(blob, 28, (1u << 7) | (2u << 14));
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(32), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(34), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(36), 2);

        Assert.Equal([0, 1, 2], GeometryDecoder.DecodeMeshlets(blob, 3, out MeshletStats stats));
        Assert.Equal(new MeshletStats(1, 0, 0, 0), stats);
    }

    [Theory]
    [InlineData(190, 128, false)]
    [InlineData(190, 128, true)]
    [InlineData(140, 3, false)]
    public void Many_clusters_round_trip_including_17_bit_starts(int cells, int clusterVertices, bool wide)
    {
        // 190² cells make 72,200 triangles, so triangle starts pass 65,535. With one triangle
        // per cluster, 140² cells make 117,600 references, so reference starts do too (starts
        // have 17 bits, so 131,071 is as far as they go).
        SyntheticGeometry grid = ModelTestData.Grid(cells) with { ClusterVertices = clusterVertices, WideReferences = wide };
        (byte[] blob, int clusters, int triangles, int references) = ModelTestData.MeshletBlob(grid);
        Assert.True(clusterVertices == 3 ? references > 65536 : triangles > 65536);

        int[] indices = GeometryDecoder.DecodeMeshlets(blob, grid.Positions.Length, out MeshletStats stats);
        Assert.Equal(grid.Triangles, indices);
        Assert.Equal(new MeshletStats(clusters, 0, 0, 0), stats);
    }

    [Fact]
    public void Bad_triangles_are_counted_and_left_out()
    {
        SyntheticGeometry quad = new([new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)], [0, 1, 2, 0, 2, 3, 1, 1, 2]);
        (byte[] blob, _, _, _) = ModelTestData.MeshletBlob(quad);

        // Three vertices only: the second triangle's last corner is out of range.
        int[] indices = GeometryDecoder.DecodeMeshlets(blob, 3, out MeshletStats stats);
        Assert.Equal([0, 1, 2], indices);
        Assert.Equal(1, stats.Dropped);
        Assert.Equal(1, stats.Degenerate);

        W32(blob, 4, 1_000_000);
        Assert.Throws<InvalidDataException>(() => GeometryDecoder.DecodeMeshlets(blob, 4, out _));
        Assert.Empty(GeometryDecoder.DecodeMeshlets(new byte[12], 4, out _));
    }
}

public sealed class ModelResourceTests
{
    private static readonly SyntheticTexture Paint = TextureTestData.Gradient("paint_d", 16, 16, 1);

    private static ResourceData Data((byte[] System, byte[] Graphics) parts) => new(parts.System, parts.Graphics);

    private static SyntheticShader PaintShader(string shader = "default") =>
        new(ModelTestData.Hash(shader), TextureKey: Murmur3.AssetKey("paint_d"), TextureHash: ModelTestData.Hash("paint_d"));

    private static SyntheticDrawable Textured(string? name, params SyntheticGeometry[] geometries) =>
        new(name, [ModelTestData.One(geometries)]) { Shaders = [PaintShader()], Embedded = [Paint] };

    private static ModelResource Read((byte[] System, byte[] Graphics) parts, NameDictionary? names = null) =>
        ModelResource.TryRead(Data(parts), names) ?? throw new Xunit.Sdk.XunitException("Not read as a model.");

    private static Model Decode(ModelResource resource, int drawable = 0, int lod = 0, NameDictionary? names = null) =>
        resource.Decode(resource.Drawables[drawable], lod, names ?? NameDictionary.Empty, TilingRules.Default, 1 << 20);

    [Fact]
    public void A_drawable_decodes_with_its_embedded_texture()
    {
        ModelResource resource = Read(ModelTestData.Drawable(Textured("prop_test.#dr", ModelTestData.Triangle())));
        Assert.Equal("drawable", resource.Kind);
        DrawableInfo drawable = Assert.Single(resource.Drawables);
        Assert.Equal("prop_test.#dr", drawable.Name);
        Assert.Equal([0], drawable.Lods);
        Assert.Empty(resource.Notes);

        Model model = Decode(resource);
        ModelMesh mesh = Assert.Single(model.Meshes);
        Assert.Equal(ModelTestData.Triangle().Positions, mesh.Positions);
        Assert.Equal([0, 1, 2], mesh.Indices);
        Assert.Equal(ModelTestData.Triangle().TexCoords, mesh.TexCoords);
        ModelMaterial material = Assert.IsType<ModelMaterial>(model.MaterialOf(mesh));
        Assert.Equal("0x" + ModelTestData.Hash("default").ToString("X8"), material.Name);
        Assert.Equal("paint_d", material.Diffuse!.Name);
        Assert.Equal(Murmur3.AssetKey("paint_d"), material.Diffuse.AssetKey);
        Assert.Equal(Paint.Levels[0], material.Image!.Rgba);
        Assert.Empty(model.Notes);
    }

    [Fact]
    public void Shader_names_come_from_name_lists()
    {
        var names = new NameDictionary();
        names.Add("vehicle_paint");
        ModelResource resource = Read(ModelTestData.Drawable(Textured("car", ModelTestData.Triangle()) with { Shaders = [PaintShader("vehicle_paint")] }));
        Assert.Equal("vehicle_paint", Decode(resource, names: names).Materials[0].Name);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    public void Packed_positions_and_snorm_texture_coordinates_round_trip(uint axis)
    {
        SyntheticGeometry grid = ModelTestData.Grid(6, size: 12, z: 3) with { Packed = true, Axis = axis, SnormTexCoords = true };
        ModelMesh mesh = Assert.Single(Decode(Read(ModelTestData.Drawable(Textured("packed", grid)))).Meshes);
        for (int i = 0; i < grid.Positions.Length; i++)
        {
            Assert.True(Vector3.Distance(grid.Positions[i], mesh.Positions[i]) < 1e-3f, $"vertex {i}: {mesh.Positions[i]} vs {grid.Positions[i]}");
            Assert.True(Vector2.Distance(grid.TexCoords![i], mesh.TexCoords![i]) < 1e-3f, $"uv {i}");
        }
    }

    [Fact]
    public void Levels_of_detail_list_only_levels_with_models()
    {
        var drawable = new SyntheticDrawable("lods", [ModelTestData.One(ModelTestData.Grid(4)), null, ModelTestData.One(ModelTestData.Triangle()), null])
        {
            Shaders = [PaintShader()],
            Embedded = [Paint],
        };
        ModelResource resource = Read(ModelTestData.Drawable(drawable));
        Assert.Equal([0, 2], resource.Drawables[0].Lods);
        Assert.Equal(32, Decode(resource, lod: 0).TriangleCount);
        Assert.Equal(1, Decode(resource, lod: 2).TriangleCount);
        Assert.Throws<InvalidDataException>(() => Decode(resource, lod: 1));
    }

    [Fact]
    public void A_drawable_dictionary_lists_its_entries_by_name_or_hash()
    {
        var names = new NameDictionary();
        names.Add("hills_02");
        ModelResource resource = Read(ModelTestData.Dictionary(
        [
            (ModelTestData.Hash("bk_04_slod"), Textured("bk_04_slod.#dr", ModelTestData.Triangle())),
            (ModelTestData.Hash("hills_02"), Textured(null, ModelTestData.Grid(2))),
            (0xDEADBEEF, Textured(null, ModelTestData.Triangle(lift: 1))),
        ]), names);

        Assert.Equal("drawable dictionary", resource.Kind);
        Assert.Equal(["bk_04_slod.#dr", "hills_02", "0xDEADBEEF"], resource.Drawables.Select(d => d.Name));
        Assert.Equal(8, Decode(resource, drawable: 1).TriangleCount);
        Assert.Equal(new Vector3(4, 5, 4), Decode(resource, drawable: 2).BoundsMax);
    }

    [Fact]
    public void A_drawable_dictionary_is_not_taken_for_a_texture_dictionary()
    {
        ResourceData data = Data(ModelTestData.Dictionary([(1, Textured("a", ModelTestData.Triangle())), (2, Textured("b", ModelTestData.Triangle()))]));
        Assert.False(TextureDictionary.LooksLikeDictionary(data));
        Assert.Null(TextureDictionary.TryRead(data));

        // And the other way round.
        Assert.Null(ModelResource.TryRead(Data(TextureTestData.BuildDictionary([Paint]))));
    }

    [Fact]
    public void A_fragment_lists_its_drawables()
    {
        SyntheticDrawable part = Textured(null, ModelTestData.Triangle()) with { NoShaderGroup = true, Shaders = [], Embedded = [] };
        ModelResource resource = Read(ModelTestData.Fragment("crate", [Textured("crate.#ft", ModelTestData.Grid(2)), part, part]));
        Assert.Equal("fragment", resource.Kind);
        Assert.Equal(["crate", "crate [1]", "crate [2]"], resource.Drawables.Select(d => d.Name));
        Assert.Equal([0, 1, 2], resource.Drawables.Select(d => d.Index));
        Assert.Equal(ModelTestData.Stride, resource.Drawables[1].Offset - resource.Drawables[0].Offset);

        Model child = Decode(resource, drawable: 1);
        Assert.Empty(child.Materials);
        Assert.Equal(1, child.TriangleCount);
    }

    [Fact]
    public void A_fragment_with_an_empty_first_slot_uses_the_second()
    {
        ModelResource resource = Read(ModelTestData.Fragment("cheetah", [null, Textured(null, ModelTestData.Triangle())]));
        DrawableInfo drawable = Assert.Single(resource.Drawables);
        Assert.Equal("cheetah", drawable.Name);
        Assert.Equal(1, drawable.Index);
        Assert.Empty(resource.Notes);
        Assert.Equal(1, Decode(resource).TriangleCount);
    }

    [Fact]
    public void Shared_geometry_is_drawn_once_and_other_pass_models_are_left_out()
    {
        SyntheticGeometry shared = ModelTestData.Triangle();
        var drawable = new SyntheticDrawable("shared", [[new SyntheticModel([shared]), new SyntheticModel([shared, ModelTestData.Grid(2)]), new SyntheticModel([ModelTestData.Triangle(lift: 10)]) { Mask = 0x02 }]])
        {
            Shaders = [PaintShader()],
            Embedded = [Paint],
        };

        Model model = Decode(Read(ModelTestData.Drawable(drawable)));
        Assert.Equal(["m0_g0", "m1_g1"], model.Meshes.Select(m => m.Name));
        Assert.Contains(model.Notes, n => n.Contains("1 geometries used only outside the main pass", StringComparison.Ordinal));
    }

    [Fact]
    public void When_no_model_is_marked_main_pass_all_are_drawn()
    {
        var drawable = new SyntheticDrawable("unmarked", [[new SyntheticModel([ModelTestData.Triangle()]) { Mask = 0 }, new SyntheticModel([ModelTestData.Grid(1)]) { Mask = 0 }]]);
        Assert.Equal(2, Decode(Read(ModelTestData.Drawable(drawable))).Meshes.Count);
    }

    [Fact]
    public void Unused_padding_vertices_are_dropped()
    {
        SyntheticGeometry padded = ModelTestData.Triangle() with { Declared = false, PaddingVertices = 5 };
        Model model = Decode(Read(ModelTestData.Drawable(Textured("padded", padded) with { Bounds = (new(-4, 0, -1), new(4, 5, 3)) })));
        ModelMesh mesh = Assert.Single(model.Meshes);
        Assert.Equal(3, mesh.Positions.Length);
        Assert.Equal(new Vector3(4, 5, 3), model.BoundsMax);
        Assert.Empty(model.Notes);
    }

    [Fact]
    public void Textures_kept_elsewhere_are_named_and_noted()
    {
        var names = new NameDictionary();
        names.Add("far_away_d");
        var shader = new SyntheticShader(ModelTestData.Hash("default"), TextureKey: Murmur3.AssetKey("far_away_d"), TextureHash: ModelTestData.Hash("far_away_d"));
        Model model = Decode(Read(ModelTestData.Drawable(Textured("far", ModelTestData.Triangle()) with { Shaders = [shader] })), names: names);
        ModelMaterial material = model.Materials[0];
        Assert.Equal("far_away_d", material.Diffuse!.Name);
        Assert.Null(material.Image);
        Assert.Contains(model.Notes, n => n.Contains("1 of 1 colour textures were not found in this resource", StringComparison.Ordinal));
    }

    [Fact]
    public void Textures_are_found_by_key_by_hash_or_by_name()
    {
        SyntheticTexture keyed = TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x1122334455667788);
        SyntheticShader[] shaders =
        [
            new(1, TextureKey: 0x1122334455667788),
            new(2, Parameter: 0x2D14F172, TextureHash: ModelTestData.Hash("paint_d"), TextureKey: 99),
            new(3, TextureName: "paint_d"),
        ];
        var models = new SyntheticModel[] { new([ModelTestData.Triangle(), ModelTestData.Triangle(1), ModelTestData.Triangle(2)]) { Shaders = [0, 1, 2] } };
        Model model = Decode(Read(ModelTestData.Drawable(new SyntheticDrawable("three", [models]) { Shaders = shaders, Embedded = [keyed, Paint] })));

        Assert.Equal([0, 1, 2], model.Meshes.Select(m => m.Material));
        Assert.All(model.Materials, m => Assert.NotNull(m.Image));
        Assert.Equal(Paint.Levels[0], model.Materials[1].Image!.Rgba);
        Assert.Equal(Paint.Levels[0], model.Materials[2].Image!.Rgba);
        Assert.Empty(model.Notes);
    }

    [Fact]
    public void Vertex_colours_are_kept_and_drawn_on_meshes_without_texture_coordinates()
    {
        SyntheticGeometry red = ModelTestData.Grid(2) with { TexCoords = null, Colors = [.. Enumerable.Repeat(0xFF0000FFu, 9)] };
        Model model = Decode(Read(ModelTestData.Drawable(new SyntheticDrawable("red", [ModelTestData.One(red)]))));
        ModelMesh mesh = Assert.Single(model.Meshes);
        Assert.True(mesh.ShowsColors);

        byte[] image = ModelRenderer.Render(model, OrbitCamera.Frame(model) with { Pitch = 1.5f }, 64, 64);
        int centre = ((32 * 64) + 32) * 4;
        Assert.True(image[centre] > 150 && image[centre + 1] < 30 && image[centre + 2] < 30, $"{image[centre]},{image[centre + 1]},{image[centre + 2]}");

        // Without the Textures style the mesh is plain grey.
        byte[] plain = ModelRenderer.Render(model, OrbitCamera.Frame(model) with { Pitch = 1.5f }, 64, 64, new RenderStyle(Textured: false));
        Assert.Equal(plain[centre], plain[centre + 1]);
    }

    [Fact]
    public void A_vertex_buffer_inside_the_geometry_is_found_without_a_pointer()
    {
        SyntheticGeometry inside = ModelTestData.Triangle() with { EmbeddedVertexBuffer = true };
        Assert.Equal(1, Decode(Read(ModelTestData.Drawable(Textured("inside", inside)))).TriangleCount);
    }

    [Fact]
    public void A_large_mesh_spans_many_clusters()
    {
        SyntheticGeometry grid = ModelTestData.Grid(40);
        ModelMesh mesh = Assert.Single(Decode(Read(ModelTestData.Drawable(Textured("grid", grid)))).Meshes);
        Assert.Equal(grid.Triangles, mesh.Indices);
        Assert.Equal(grid.Positions, mesh.Positions);
    }

    [Fact]
    public void Skeletons_and_odd_bounds_are_mentioned()
    {
        Model model = Decode(Read(ModelTestData.Drawable(Textured("odd", ModelTestData.Triangle()) with { Bones = 12, Bounds = (Vector3.Zero, Vector3.One) })));
        Assert.Equal(12, model.Skeleton?.Count);
        Assert.Contains(model.Notes, n => n.Contains("1 of 1 meshes reach outside the bounds", StringComparison.Ordinal));
    }

    [Fact]
    public void Other_resources_are_not_models()
    {
        Assert.Null(ModelResource.TryRead(Data(TextureTestData.BuildDictionary([Paint]))));
        Assert.Null(ModelResource.TryRead(new ResourceData(MetaTestData.Resource(), [])));
        Assert.Null(ModelResource.TryRead(new ResourceData(new byte[0x100], [])));
        Assert.Null(ModelResource.TryRead(new ResourceData(new byte[16], [])));
    }

    [Fact]
    public void Embedded_textures_feed_the_textures_tab()
    {
        ResourceTextures drawable = ResourceTextures.Find(Data(ModelTestData.Drawable(Textured("prop", ModelTestData.Triangle()))));
        Assert.Equal("drawable", drawable.Kind);
        Assert.True(drawable.Embedded);
        Assert.Equal("drawable, 1 embedded textures", drawable.Describe());

        SyntheticTexture other = TextureTestData.Gradient("bark_d", 8, 8, 2);
        ResourceTextures set = ResourceTextures.Find(Data(ModelTestData.Dictionary(
        [
            (1, Textured("a", ModelTestData.Triangle())),
            (2, Textured("b", ModelTestData.Triangle()) with { Embedded = [other] }),
        ])));
        ITextureSource textures = Assert.IsType<TextureSet>(set.Textures);
        Assert.Equal(["paint_d", "bark_d"], textures.Textures.Select(t => t.Name));
        Assert.Equal([0, 1], textures.Textures.Select(t => t.Index));
        Assert.Equal(other.Levels[1], TextureExport.DecodeRgba(textures, textures.Textures[1], 1, TilingRules.Default));

        ResourceTextures dictionary = ResourceTextures.Find(Data(TextureTestData.BuildDictionary([Paint])));
        Assert.Equal("texture dictionary, 1 textures", dictionary.Describe());
        Assert.False(dictionary.Embedded);
        Assert.Null(ResourceTextures.Find(new ResourceData(new byte[0x100], [])).Kind);
    }

    [Fact]
    public void Models_get_content_labels()
    {
        var namer = new ContentNamer();
        Assert.Equal("prop_test", namer.Suggest(ModelTestData.Drawable(Textured("prop_test.#dr", ModelTestData.Triangle())).System, FileKind.Resource));
        Assert.Equal("bk_04", namer.Suggest(ModelTestData.Dictionary(
        [
            (1, Textured("bk_04_slod.#dr", ModelTestData.Triangle())),
            (2, Textured("bk_04_lod.#dr", ModelTestData.Triangle())),
        ]).System, FileKind.Resource));
        Assert.Equal("crate", namer.Suggest(ModelTestData.Fragment("crate", [Textured(null, ModelTestData.Triangle())]).System, FileKind.Resource));
        Assert.Null(namer.Suggest(ModelTestData.Dictionary([(7, Textured(null, ModelTestData.Triangle()))]).System, FileKind.Resource));

        Assert.Equal(ContentKind.Drawable, namer.Describe(ModelTestData.Drawable(Textured("prop_test.#dr", ModelTestData.Triangle())).System, FileKind.Resource).Content);
        Assert.Equal(ContentKind.Fragment, namer.Describe(ModelTestData.Fragment("crate", [Textured(null, ModelTestData.Triangle())]).System, FileKind.Resource).Content);
        Assert.Equal(ContentKind.DrawableDictionary, namer.Describe(ModelTestData.Dictionary([(7, Textured(null, ModelTestData.Triangle()))]).System, FileKind.Resource).Content);
    }

    [Theory]
    [InlineData("diffusetex", 0xC8E8C282u)]
    [InlineData("diffusetexture", 0x2D14F172u)]
    [InlineData("diffusetex2", 0x0DF47048u)]
    [InlineData("diffusetexture_layer0", 0xCE7B968Eu)]
    public void Colour_map_parameters_are_joaat_of_their_names(string name, uint hash)
    {
        Assert.Equal(hash, Joaat.HashName(name));
        Assert.Contains(hash, ModelResource.DiffuseParameters);
    }

    [Fact]
    public void Damaged_models_fail_cleanly()
    {
        SyntheticGeometry packed = ModelTestData.Grid(5) with { Packed = true, SnormTexCoords = true, Colors = [.. Enumerable.Repeat(0xFF808080u, 36)] };
        (byte[] system, byte[] graphics) = ModelTestData.Dictionary(
        [
            (1, Textured("a", ModelTestData.Grid(3), packed)),
            (2, Textured("b", ModelTestData.Triangle()) with { Bones = 3 }),
        ]);
        var random = new Random(5);
        for (int round = 0; round < 400; round++)
        {
            byte[] s = (byte[])system.Clone(), g = (byte[])graphics.Clone();
            for (int flips = 0; flips < 1 + (round % 6); flips++)
            {
                byte[] target = random.Next(3) == 0 ? g : s;
                target[random.Next(target.Length)] = (byte)random.Next(256);
            }

            var data = new ResourceData(s, g);
            ModelResource? resource = ModelResource.TryRead(data);
            _ = ResourceTextures.Find(data);
            if (resource is null)
            {
                continue;
            }

            _ = resource.EmbeddedTextures();
            foreach (DrawableInfo drawable in resource.Drawables)
            {
                foreach (int lod in drawable.Lods)
                {
                    try
                    {
                        Model model = resource.Decode(drawable, lod, NameDictionary.Empty, TilingRules.Default, 1 << 16);
                        _ = ModelRenderer.Render(model, OrbitCamera.Frame(model), 16, 16);
                    }
                    catch (InvalidDataException)
                    {
                        // Expected for some damage.
                    }
                }
            }
        }
    }
}
