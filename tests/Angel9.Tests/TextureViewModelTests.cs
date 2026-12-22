using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.IO;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

public sealed class TextureViewModelTests : IDisposable
{
    private static readonly SyntheticTexture Gradient = TextureTestData.Gradient("paint", 64, 64, 7);
    private static readonly SyntheticTexture Blocks = TextureTestData.SolidBlocks("wheel", 128, 128, 8);

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-texture-vm-").FullName;
    private readonly List<OpenedFileViewModel> _opened = [];

    public void Dispose()
    {
        foreach (OpenedFileViewModel file in _opened)
        {
            file.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private OpenedFileViewModel Open(string name, byte[] bytes)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source);
        _opened.Add(file);
        return file;
    }

    private async Task<OpenedFileViewModel> OpenArchive()
    {
        (byte[] System, byte[] Graphics) dictionary = TextureTestData.BuildDictionary([Gradient, Blocks]);
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([dictionary]);
        OpenedFileViewModel file = Open("textures.rpf", [.. bytes, .. TestData.BuildArchive(TestData.Compressible(500, seed: 1)).Bytes[0x1000..]]);
        await file.ScanAsync();
        return file;
    }

    [Fact]
    public async Task A_resource_entry_shows_its_texture_dictionary()
    {
        OpenedFileViewModel file = await OpenArchive();
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);

        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;
        TexturePreviewViewModel preview = file.TexturePreview;
        await preview.Decoding;

        Assert.Contains("texture dictionary, 2 textures", preview.Caption);
        Assert.Equal(["paint", "wheel"], preview.Textures.Select(row => row.Name));
        Assert.Equal("64×64", preview.Textures[0].Size);
        Assert.Equal("R8G8B8A8", preview.Textures[0].Format);
        Assert.Same(preview.Textures[0], preview.SelectedTexture);
        Assert.Equal(7, preview.MipChoices.Count);
        Assert.Equal(0, preview.SelectedMip);
        Assert.Equal(Gradient.Levels[0], preview.Image!.Rgba);
        Assert.Contains("mip 0, 64×64", preview.ImageCaption);
    }

    [Fact]
    public async Task Choosing_a_texture_and_a_mip_redecodes()
    {
        OpenedFileViewModel file = await OpenArchive();
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;
        TexturePreviewViewModel preview = file.TexturePreview;

        preview.SelectedMip = 3;
        await preview.Decoding;
        Assert.Equal(Gradient.Levels[3], preview.Image!.Rgba);
        Assert.Contains("mip 3, 8×8", preview.ImageCaption);

        preview.SelectedTexture = preview.Textures[1];
        await preview.Decoding;
        Assert.Equal((128, 128), (preview.Image!.Width, preview.Image.Height));
        Assert.Contains(preview.Details, row => row.Label == "Format" && row.Value.StartsWith("BC1_UNORM", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Other_entries_say_why_there_are_no_textures()
    {
        OpenedFileViewModel file = await OpenArchive();
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;
        Assert.Contains("Select a resource entry", file.TexturePreview.Caption);

        // Selecting it opens its own tab; coming back to Textures says why there is nothing.
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind != FileKind.Resource);
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;

        Assert.Contains("not the start of a resource", file.TexturePreview.Caption);
        Assert.False(file.TexturePreview.HasTextures);
        Assert.Null(file.TexturePreview.Image);
    }

    [Fact]
    public async Task A_texture_pool_opens_on_its_textures()
    {
        byte[] pool = TextureTestData.BuildPool(
        [
            new(TextureTestData.Gradient("a", 256, 256, 9), Page: 16, Mode: 2),
            new(TextureTestData.Gradient("b", 8, 8, 1), Page: 0, Unmapped: true),
        ]);

        OpenedFileViewModel file = Open("vehicles.ttpf", pool);
        await file.TexturesLoading;
        await file.TexturePreview.Decoding;

        Assert.Equal((int)PreviewTab.Textures, file.PreviewTabIndex);
        Assert.Contains("Texture pool, 2 textures (1 viewable)", file.TexturePreview.Caption);
        Assert.Equal("", file.TexturePreview.Textures[0].Flag);
        Assert.Equal("⛔", file.TexturePreview.Textures[1].Flag);
        Assert.Equal((256, 256), (file.TexturePreview.Image!.Width, file.TexturePreview.Image.Height));

        file.TexturePreview.SelectedTexture = file.TexturePreview.Textures[1];
        await file.TexturePreview.Decoding;
        Assert.Null(file.TexturePreview.Image);
        Assert.Contains("not in this file", file.TexturePreview.ImageCaption);
    }

    [Fact]
    public async Task Export_writes_png_and_dds()
    {
        OpenedFileViewModel file = await OpenArchive();
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Kind == FileKind.Resource);
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;
        string png = Path.Combine(_directory, "paint.png");
        string dds = Path.Combine(_directory, "paint.dds");

        string pngMessage = await file.TexturePreview.ExportAsync(png, dds: false);
        string ddsMessage = await file.TexturePreview.ExportAsync(dds, dds: true);

        Assert.StartsWith("Saved paint (mip 0)", pngMessage);
        Assert.StartsWith("Saved paint (every level)", ddsMessage);
        Assert.Equal(0x89, File.ReadAllBytes(png)[0]);
        Assert.Equal(148 + Gradient.Levels.Sum(level => level.Length), new FileInfo(dds).Length);
    }
}
