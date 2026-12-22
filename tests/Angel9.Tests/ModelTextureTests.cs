using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>Models that take their textures from other dictionaries and pools, and normal maps.</summary>
public sealed class ModelTextureTests : IDisposable
{
    private static readonly ulong FarKey = Murmur3.AssetKey("far_d");
    private static readonly SyntheticTexture Far = TextureTestData.Gradient("far_d", 16, 16, 1);
    private static readonly SyntheticTexture Keyed = TextureTestData.SolidBlocks(null, 16, 16, 1, key: 0x7777);
    private static readonly SyntheticTexture Bumps = NormalMap("bumps_n", 0x5555, x: 0.8f);

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-model-textures-").FullName;
    private readonly List<IDisposable> _open = [];

    public void Dispose()
    {
        foreach (IDisposable item in Enumerable.Reverse(_open))
        {
            item.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>An RGBA8 normal map that tilts every normal by <paramref name="x"/> along the tangent.</summary>
    private static SyntheticTexture NormalMap(string name, ulong key, float x)
    {
        byte[] level = new byte[16 * 16 * 4];
        byte r = (byte)MathF.Round((x + 1) * 127.5f), b = (byte)MathF.Round((MathF.Sqrt(1 - (x * x)) + 1) * 127.5f);
        for (int i = 0; i < level.Length; i += 4)
        {
            (level[i], level[i + 1], level[i + 2], level[i + 3]) = (r, 128, b, 255);
        }

        return new SyntheticTexture(name, key, TextureTestData.Rgba8, 16, 16, 1, [level]);
    }

    private static SyntheticDrawable FarModel(ulong? normal = 0x5555) =>
        new("prop_far.#dr", [ModelTestData.One(ModelTestData.Grid(4))])
        {
            Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: FarKey) { NormalKey = normal }],
        };

    private (string Path, ArchiveIndex Index, FileByteSource Source) WriteArchive(string name, params (byte[] System, byte[] Graphics)[] resources)
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(resources);
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        var source = new FileByteSource(path);
        _open.Add(source);
        return (path, ArchiveIndexer.Load(source, null).Index, source);
    }

    private string WritePool(string name, params SyntheticTexture[] textures)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, TextureTestData.BuildPool([.. textures.Select((t, i) => new TextureTestData.PoolTexture(t, Page: (uint)(16 + (i * 16))))]));
        return path;
    }

    private static ArchiveEntry Root(ArchiveIndex index, int n) => index.Entries.Where(ResourceAssembler.LooksLikeRoot).ElementAt(n);

    [Fact]
    public void A_lookup_finds_textures_by_key_hash_or_name_but_not_by_made_up_names()
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary([Far, Keyed]);
        var lookup = new SourceTextureLookup(TextureDictionary.TryRead(new ResourceData(system, graphics))!, "test");

        Assert.Equal("far_d", lookup.Find(new TextureRef(null, AssetKey: FarKey))?.Texture.Name);
        Assert.Equal("far_d", lookup.Find(new TextureRef(null, NameHash: Joaat.HashName("far_d")))?.Texture.Name);
        Assert.Equal("far_d", lookup.Find(new TextureRef("FAR_D"))?.Texture.Name);
        Assert.Equal(0x7777UL, lookup.Find(new TextureRef(null, AssetKey: 0x7777))?.Texture.AssetKey);
        Assert.Null(lookup.Find(new TextureRef("texture_0000000000007777")));
        Assert.Null(lookup.Find(new TextureRef(null, AssetKey: 1, NameHash: 2)));
        Assert.Equal("test", lookup.Find(new TextureRef("far_d"))!.Origin);
    }

    [Fact]
    public void An_archive_index_finds_its_texture_dictionaries_and_reads_pixels_only_when_asked()
    {
        (_, ArchiveIndex index, FileByteSource source) = WriteArchive(
            "models.rpf",
            ModelTestData.Drawable(FarModel()),
            TextureTestData.BuildDictionary([Far, Keyed]),
            (MetaTestData.Resource(), []));

        ArchiveTextureIndex textures = ArchiveTextureIndex.Build(source, index, "models.rpf");

        Assert.Equal(1, textures.DictionaryCount);
        Assert.Equal(2, textures.TextureCount);
        TextureHit hit = textures.Find(new TextureRef(null, AssetKey: FarKey))!;
        Assert.EndsWith(" in models.rpf", hit.Origin);
        Assert.Equal(Far.Levels[0], TextureExport.DecodeRgba(hit.Source, hit.Texture, 0, TilingRules.Default));
        Assert.Same(hit.Source, textures.Find(new TextureRef(null, AssetKey: 0x7777))!.Source);
        Assert.Null(textures.Find(new TextureRef("prop_far")));
    }

    [Fact]
    public void Models_take_textures_from_other_dictionaries_and_pools()
    {
        (_, ArchiveIndex index, FileByteSource source) = WriteArchive("models.rpf", ModelTestData.Drawable(FarModel()), TextureTestData.BuildDictionary([Far]));
        using var library = new TextureLibrary();
        library.Add("archive", "models.rpf", ArchiveTextureIndex.Build(source, index, "models.rpf"));
        library.Add("pool", "bumps.ttpf", SourceTextureLookup.OpenPool(WritePool("bumps.ttpf", Bumps)));
        ModelResource model = ModelResource.TryRead(ResourceAssembler.Assemble(source, index, Root(index, 0)))!;

        Model decoded = model.Decode(model.Drawables[0], 0, NameDictionary.Empty, TilingRules.Default, 1 << 20, library);
        ModelMaterial material = decoded.Materials[0];
        Assert.Equal(Far.Levels[0], material.Image!.Rgba);
        Assert.Equal(Bumps.Levels[0], material.NormalImage!.Rgba);
        Assert.Equal("far_d", material.Diffuse!.Name);
        string came = Assert.Single(decoded.Notes);
        Assert.Contains("bumps.ttpf", came);
        Assert.Contains("in models.rpf", came);

        Model alone = model.Decode(model.Drawables[0], 0, NameDictionary.Empty, TilingRules.Default, 1 << 20);
        Assert.Contains(alone.Notes, n => n.StartsWith("1 of 1 colour textures were not found in this resource, so", StringComparison.Ordinal));
        Assert.Contains("1 of 1 normal maps were not found.", alone.Notes);
    }

    [Fact]
    public async Task The_library_indexes_sources_when_asked_and_keeps_problems()
    {
        (_, ArchiveIndex index, FileByteSource source) = WriteArchive("a.rpf", TextureTestData.BuildDictionary([Far, Keyed]));
        using var library = new TextureLibrary();
        library.AddLater("a", "a.rpf", (progress, token) => ArchiveTextureIndex.Build(source, index, "a.rpf", progress, token));
        library.AddLater("bad", "bad.ttpf", (_, _) => throw new InvalidDataException("Not a pool."));

        Assert.Equal((0, 2), library.Counts);
        Assert.Null(library.Find(new TextureRef("far_d")));

        await library.BuildPendingAsync();

        Assert.Equal((1, 0), library.Counts);
        Assert.False(library.HasPending);
        Assert.Equal(["bad.ttpf: Not a pool."], library.Problems);
        Assert.Equal(["a.rpf: 2 textures in 1 texture dictionaries", "bad.ttpf: Not a pool."], library.Summary);
        Assert.NotNull(library.Find(new TextureRef("far_d")));

        library.Remove("a");
        Assert.Null(library.Find(new TextureRef("far_d")));
    }

    [Fact]
    public async Task A_source_removed_while_it_is_indexed_is_disposed()
    {
        using var library = new TextureLibrary();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lookup = new Tracked();
        library.AddLater("slow", "slow", (_, _) =>
        {
            started.Set();
            release.Wait();
            return lookup;
        });

        Task building = library.BuildPendingAsync();
        started.Wait();
        library.Remove("slow");
        release.Set();
        await building;

        Assert.True(lookup.Disposed);
        Assert.Equal((0, 0), library.Counts);
    }

    private sealed class Tracked : ITextureLookup, IDisposable
    {
        public bool Disposed { get; private set; }

        public TextureHit? Find(TextureRef reference) => null;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Nearby_pools_are_beside_the_archive_then_in_data_ttdb_folders_up_the_tree()
    {
        // The game's layout: pack/<name>/<name>.rpf, its pools in pack/<name>/data/ttdb, shared ones in data/ttdb.
        string[] files =
        [
            "data/ttdb/maps/m.ttpf", "data/ttdb/maps/notes.txt",
            "pack/p1/p1.rpf", "pack/p1/beside.ttpf", "pack/p1/data/ttdb/ui/u.TTPF", "pack/p1/sub/other.ttpf",
            "pack/p2/data/ttdb/x.ttpf",
        ];
        foreach (string file in files)
        {
            string path = Path.Combine(_directory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
        }

        IReadOnlyList<string> pools = TextureLibrary.NearbyPools(Path.Combine(_directory, "pack", "p1", "p1.rpf"));

        Assert.Equal(["beside.ttpf", "u.TTPF", "m.ttpf"], pools.Select(Path.GetFileName));
        Assert.Equal(["beside.ttpf", "p1/data/ttdb/ui/u.TTPF", $"{Path.GetFileName(_directory)}/data/ttdb/maps/m.ttpf"], pools.Select(TextureLibrary.PoolName));
        Assert.DoesNotContain(Path.Combine(_directory, "pack", "p1", "beside.ttpf"), TextureLibrary.NearbyPools(Path.Combine(_directory, "pack", "p1", "beside.ttpf")));
    }

    private static Model Quad(ModelImage? normal)
    {
        SyntheticGeometry grid = ModelTestData.Grid(1, size: 2);
        var mesh = new ModelMesh("quad", grid.Positions, grid.Triangles, texCoords: grid.TexCoords);
        return new Model("quad", [mesh], [new ModelMaterial("grey", Image: TestModels.Solid(200, 200, 200), NormalImage: normal)]);
    }

    private static ModelImage Solid(byte r, byte g, byte b) => TestModels.Solid(r, g, b);

    [Fact]
    public void Normal_maps_shade_the_surface_and_a_flat_one_changes_nothing()
    {
        Model plain = Quad(null);
        OrbitCamera camera = OrbitCamera.Frame(plain) with { Pitch = 1.5f };
        byte[] without = ModelRenderer.Render(plain, camera, 48, 48);
        byte[] flat = ModelRenderer.Render(Quad(Solid(128, 128, 255)), camera, 48, 48);
        byte[] tilted = ModelRenderer.Render(Quad(Solid(230, 128, 204)), camera, 48, 48);
        byte[] ignored = ModelRenderer.Render(Quad(Solid(230, 128, 204)), camera, 48, 48, new RenderStyle(Textured: false));

        int centre = ((24 * 48) + 24) * 4;
        Assert.InRange(Math.Abs(without[centre] - flat[centre]), 0, 2);
        Assert.True(tilted[centre] < without[centre] - 20, $"{tilted[centre]} vs {without[centre]}");
        Assert.Equal(ignored[centre], ignored[centre + 1]); // untextured: plain grey, normal map not used
    }

    [Fact]
    public void Exports_carry_normal_maps_with_green_flipped_for_OpenGL()
    {
        Model model = Quad(Solid(128, 50, 255));
        Assert.Equal(205, ModelExport.ToOpenGlNormals(model.Materials[0].NormalImage!)[1]);

        string obj = Path.Combine(_directory, "quad.obj");
        IReadOnlyList<string> written = ModelExport.WriteObj(model, obj);
        string[] mtl = File.ReadAllLines(Path.Combine(_directory, "quad.mtl"));
        Assert.Contains("map_Bump -bm 1 quad_m0_grey_normal.png", mtl);
        Assert.Contains("norm quad_m0_grey_normal.png", mtl);
        Assert.Contains(Path.Combine(_directory, "quad_m0_grey_normal.png"), written);

        using var stream = new MemoryStream();
        ModelExport.WriteGlb(model, stream);
        byte[] glb = stream.ToArray();
        using JsonDocument json = JsonDocument.Parse(glb.AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12))));
        JsonElement material = json.RootElement.GetProperty("materials")[0];
        Assert.Equal(0, material.GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32());
        Assert.Equal(1, material.GetProperty("normalTexture").GetProperty("index").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("images").GetArrayLength());
    }

    [Theory]
    [InlineData("bumptex", 0x1E77BF4Cu)]
    [InlineData("bumptexture", 0xD7C38241u)]
    [InlineData("normaltexture", 0xCDD79A22u)]
    [InlineData("normaltex", 0x641631D7u)]
    public void Normal_map_parameters_are_joaat_of_their_names(string name, uint hash)
    {
        Assert.Equal(hash, Joaat.HashName(name));
        Assert.Contains(hash, ModelResource.NormalParameters);
    }

    [Fact]
    public async Task The_model_tab_finds_textures_in_the_rest_of_the_archive_and_in_open_pools()
    {
        (string archive, _, _) = WriteArchive("models.rpf", ModelTestData.Drawable(FarModel()), TextureTestData.BuildDictionary([Far]));
        string pool = WritePool("bumps.ttpf", Bumps);
        using var library = new TextureLibrary();
        OpenedFileViewModel models = Open(archive, library), bumps = Open(pool, library);
        await models.ScanAsync();
        Assert.Equal((0, 2), library.Counts);

        models.SelectedEntry = models.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);
        models.PreviewTabIndex = (int)PreviewTab.Model;
        await models.ModelLoading;
        ModelPreviewViewModel preview = models.ModelPreview;
        await preview.Decoding;

        Assert.Equal((2, 0), library.Counts);
        // The tab finds textures but leaves them as stored (the GPU uploads them so); decoding later works.
        ModelMaterial material = preview.Model!.Materials[0];
        Assert.Null(material.Image);
        Assert.NotNull(material.DiffuseTexture);
        Assert.NotNull(material.NormalTexture);
        ModelMaterial decoded = preview.Model.WithImages(1 << 20).Materials[0];
        Assert.NotNull(decoded.Image);
        Assert.NotNull(decoded.NormalImage);
        Assert.Contains("1 of 1 materials textured. Textures came from", preview.ModelCaption);
        Assert.Contains(preview.Details, row => row.Label == "Mesh 0" && row.Value.Contains("normal map (0x0000000000005555)", StringComparison.Ordinal));

        bumps.Dispose();
        Assert.False(library.Contains(bumps));
        Assert.Equal((1, 0), library.Counts);
    }

    private OpenedFileViewModel Open(string path, TextureLibrary library)
    {
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source) { Textures = library };
        _open.Add(file);
        return file;
    }

    [Fact]
    public async Task The_main_view_also_looks_in_pools_beside_an_archive()
    {
        (string archive, _, FileByteSource held) = WriteArchive("models.rpf", ModelTestData.Drawable(FarModel(normal: null)));
        held.Dispose();
        WritePool("far.ttpf", Far with { Key = FarKey });
        var main = new MainViewModel(cache: null);
        _open.Add(main);

        main.OpenFiles([archive]);
        OpenedFileViewModel file = main.SelectedFile!;
        await file.ScanAsync(); // the scan OpenFiles started, until the list is filled
        Assert.Equal((0, 2), main.Textures.Counts);

        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);
        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;
        await file.ModelPreview.Decoding;
        Assert.Equal(Far.Levels[0], file.ModelPreview.Model!.WithImages(1 << 20).Materials[0].Image!.Rgba);
        Assert.Contains("Textures came from far.ttpf.", file.ModelPreview.ModelCaption);

        // Opening the pool itself takes the place of the sibling.
        main.OpenFiles([Path.Combine(_directory, "far.ttpf")]);
        Assert.Equal(2, main.Textures.Counts.Ready + main.Textures.Counts.Pending);

        // The pool's Textures tab opens it on a background thread, and the usage index reads the
        // pools beside the archive. Both must be done before Dispose deletes the folder: closing a
        // file under a read in flight only closes it once that read returns.
        await main.SelectedFile!.TexturesLoading;
        await main.Usage.Building;
    }
}
