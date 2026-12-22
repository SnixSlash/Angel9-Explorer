using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;

namespace Angel9.Tests;

public sealed class MetadataViewModelTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-meta-vm-").FullName;
    private readonly List<IDisposable> _opened = [];

    public void Dispose()
    {
        foreach (IDisposable item in _opened)
        {
            item.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>An archive with a PSIN file, a metadata resource, a text table and a keyed texture.</summary>
    private string WriteArchive()
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            (MetaTestData.Resource(), []),
            (MetaTestData.TextTableResource("Welcome home", "Goodbye"), []),
            TextureTestData.BuildDictionary([TextureTestData.SolidBlocks(null, 8, 8, 1, key: 0x1E2C9340E14A7D07)]),
        ]);
        SyntheticArchive members = TestData.BuildArchive(MetaTestData.Psin(), MetaTestData.Rbf());
        string path = Path.Combine(_directory, "meta.rpf");
        File.WriteAllBytes(path, [.. bytes, .. members.Bytes[0x1000..]]);
        return path;
    }

    private async Task<OpenedFileViewModel> Open(NameDictionary? names = null)
    {
        string path = WriteArchive();
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source) { Names = names ?? NameDictionary.Empty };
        _opened.Add(file);
        await file.ScanAsync();
        return file;
    }

    private static async Task<string> TextOf(OpenedFileViewModel file, Func<ArchiveEntry, bool> which)
    {
        file.SelectedEntry = file.VisibleEntries.First(row => which(row.Entry));
        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => !file.PreviewCaption.StartsWith("Reading", StringComparison.Ordinal) && file.PreviewCaption.Length > 0);
        return file.PreviewText;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime timeout = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for the view model.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Entries_are_labelled_by_content()
    {
        OpenedFileViewModel file = await Open();

        string[] names = [.. file.VisibleEntries.Select(row => row.Name)];
        string[] types = [.. file.VisibleEntries.Select(row => row.Kind)];

        // Entries with no name of their own keep their offset; the type column says what they are.
        Assert.Equal(["0000001010.rsc", "text_welcome_home.rsc", "0000003010.rsc", "00000030B0.psin", "root.rbf"], names);
        Assert.Equal(["Metadata (0DRP)", "Text table", "Texture dictionary", "Metadata (PSIN)", "Metadata (RBF)"], types);
    }

    [Fact]
    public async Task Psin_shows_as_xml_with_names()
    {
        OpenedFileViewModel file = await Open(MetaTestData.Names());

        string text = await TextOf(file, e => e.Kind == FileKind.Psin);

        Assert.Contains("<CRoot>", text);
        Assert.Contains("<name>adder</name>", text);
        Assert.Contains("PSIN metadata, checksum matches", file.PreviewCaption);
        Assert.Contains("names known", file.PreviewCaption);
    }

    [Fact]
    public async Task New_names_redraw_the_text()
    {
        OpenedFileViewModel file = await Open();
        string before = await TextOf(file, e => e.Kind == FileKind.Psin);
        Assert.Contains($"hash_{MetaTestData.Root:X8}", before);

        file.Names = MetaTestData.Names();
        await WaitFor(() => file.PreviewText.Contains("<CRoot>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Metadata_resources_and_text_tables_are_decoded()
    {
        OpenedFileViewModel file = await Open(MetaTestData.Names());

        Assert.Contains("<CRoot>", await TextOf(file, e => e.Content == ContentKind.Metadata));
        Assert.Contains("Metadata resource", file.PreviewCaption);
        Assert.Equal("Welcome home\nGoodbye", await TextOf(file, e => e.Label == "text_welcome_home"));
        Assert.Contains("<CRoot count=\"5\"", await TextOf(file, e => e.Kind == FileKind.Rbf));
    }

    [Fact]
    public async Task Show_as_text_anyway_shows_the_raw_bytes()
    {
        OpenedFileViewModel file = await Open(MetaTestData.Names());
        await TextOf(file, e => e.Kind == FileKind.Psin);

        await file.ShowTextAnywayAsync();

        Assert.StartsWith("PSIN", file.PreviewText);
    }

    [Fact]
    public async Task Keyed_textures_take_their_name_from_the_dictionary()
    {
        var names = new NameDictionary();
        names.Add("blank_white");
        OpenedFileViewModel file = await Open(names);
        file.SelectedEntry = file.VisibleEntries.First(row => row.Entry.Content == ContentKind.TextureDictionary);

        file.PreviewTabIndex = (int)PreviewTab.Textures;
        await file.TexturesLoading;

        Assert.Equal("blank_white", file.TexturePreview.Textures[0].Name);
        Assert.Contains(file.TexturePreview.Details, row => row.Label == "Asset key" && row.Value.Contains("blank_white"));
    }

    [Fact]
    public async Task The_main_view_loads_adds_and_harvests_names()
    {
        var store = new NameStore(Path.Combine(_directory, "names"));
        var main = new MainViewModel(cache: null, store);
        _opened.Add(main);
        string list = Path.Combine(_directory, "mine.txt");
        File.WriteAllLines(list, ["adder", "CRoot"]);

        await main.LoadNamesAsync();
        Assert.Equal(0, main.Names.Count);
        await main.AddNameListsAsync([list]);
        Assert.Equal(2, main.Names.Count);
        Assert.Single(store.Lists());

        main.OpenFiles([WriteArchive()]);
        OpenedFileViewModel file = main.SelectedFile!;
        await file.ScanAsync(); // the scan OpenFiles started, until the list is filled
        Assert.Same(main.Names, file.Names);

        await main.HarvestSelectedAsync();

        Assert.Equal(2, store.Lists().Count);
        Assert.Contains("Welcome", main.Names.Names);
        Assert.Contains("harvested", main.Status);
        Assert.Same(main.Names, file.Names);
    }
}
