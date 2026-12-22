using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Hashing;
using Angel9.Core.IO;

namespace Angel9.Tests;

public sealed class ModelViewModelTests : IDisposable
{
    private static readonly SyntheticTexture Paint = TextureTestData.Gradient("paint_d", 16, 16, 1);

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-model-vm-").FullName;
    private readonly List<OpenedFileViewModel> _opened = [];

    public void Dispose()
    {
        foreach (OpenedFileViewModel file in _opened)
        {
            file.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private static SyntheticDrawable Crate() =>
        new("prop_crate.#dr", [ModelTestData.One(ModelTestData.Grid(2)), null, ModelTestData.One(ModelTestData.Triangle())])
        {
            Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: Murmur3.AssetKey("paint_d"))],
            Embedded = [Paint],
        };

    private async Task<OpenedFileViewModel> OpenArchive(params (byte[] System, byte[] Graphics)[] resources)
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(resources);
        string path = Path.Combine(_directory, "models.rpf");
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source);
        _opened.Add(file);
        await file.ScanAsync();
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);
        return file;
    }

    [Fact]
    public async Task A_model_resource_shows_its_drawables_and_levels()
    {
        OpenedFileViewModel file = await OpenArchive(ModelTestData.Drawable(Crate()));
        Assert.Equal("prop_crate", file.SelectedEntry!.Entry.Label);

        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;
        ModelPreviewViewModel preview = file.ModelPreview;
        await preview.Decoding;

        Assert.Contains(": drawable, 1 drawables.", preview.Caption);
        Assert.Equal("prop_crate.#dr", Assert.Single(preview.Drawables).Name);
        Assert.Equal([0, 2], preview.Lods);
        Assert.Equal(8, preview.Model!.TriangleCount);
        Assert.Contains("LOD 0: 1 meshes, 9 vertices, 8 triangles, 1 of 1 materials textured.", preview.ModelCaption);
        Assert.Contains(preview.Details, row => row.Label == "Mesh 0" && row.Value.Contains("paint_d", StringComparison.Ordinal));

        preview.SelectedLod = 2;
        await preview.Decoding;
        Assert.Equal(1, preview.Model!.TriangleCount);

        string glb = Path.Combine(_directory, "crate.glb");
        Assert.StartsWith("Saved prop_crate.#dr", await preview.ExportAsync(glb, glb: true));
        Assert.True(new FileInfo(glb).Length > 100);
    }

    [Fact]
    public async Task The_textures_tab_shows_a_models_embedded_textures()
    {
        OpenedFileViewModel file = await OpenArchive(ModelTestData.Drawable(Crate()));
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;
        TexturePreviewViewModel preview = file.TexturePreview;
        await preview.Decoding;

        Assert.Contains(": drawable, 1 embedded textures,", preview.Caption);
        Assert.Equal("paint_d", Assert.Single(preview.Textures).Name);
        Assert.Equal(Paint.Levels[0], preview.Image!.Rgba);
    }

    [Fact]
    public async Task A_resource_that_is_not_a_model_says_so()
    {
        OpenedFileViewModel file = await OpenArchive(TextureTestData.BuildDictionary([Paint]));
        file.PreviewTabIndex = (int)PreviewTab.Model;
        await file.ModelLoading;
        Assert.Contains("is a resource but not a model", file.ModelPreview.Caption);
        Assert.Empty(file.ModelPreview.Drawables);
    }
}
