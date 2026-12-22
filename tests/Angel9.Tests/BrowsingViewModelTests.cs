using System.Text;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Export;

namespace Angel9.Tests;

/// <summary>The sidebar's categories, the preview tab following the selection, exporting, folders and recent files.</summary>
public sealed class BrowsingViewModelTests : IDisposable
{
    private static readonly byte[] Xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\n<CVehicleModelInfo>\n  <Item>adder</Item>\n</CVehicleModelInfo>\n");

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-browsing-").FullName;
    private readonly List<IDisposable> _opened = [];

    public void Dispose()
    {
        foreach (IDisposable item in _opened)
        {
            item.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private static SyntheticDrawable Crate() =>
        new("prop_crate.#dr", [ModelTestData.One(ModelTestData.Grid(2))])
        {
            Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: Murmur3.AssetKey("paint_d"))],
            Embedded = [TextureTestData.Gradient("paint_d", 16, 16, 1)],
        };

    /// <summary>A model, a texture dictionary, an XML file and a binary blob.</summary>
    private string WriteArchive(string name = "mixed.rpf", string? folder = null)
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Drawable(Crate()),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("rock_diffuse", 32, 32, 1), TextureTestData.Gradient("rock_normal", 32, 32, 1)]),
        ]);
        string directory = folder ?? _directory;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive(Xml, TestData.Random(700, seed: 1)).Bytes[0x1000..]]);
        return path;
    }

    private async Task<OpenedFileViewModel> OpenScanned()
    {
        string path = WriteArchive();
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source);
        _opened.Add(file);
        await file.ScanAsync();
        return file;
    }

    [Fact]
    public async Task Scanning_again_while_a_scan_runs_waits_for_that_scan()
    {
        var main = new MainViewModel(cache: null);
        _opened.Add(main);
        main.OpenFiles([WriteArchive()]);
        OpenedFileViewModel file = main.SelectedFile!;

        Task running = file.ScanAsync(); // OpenFiles started the scan; this is that scan
        Assert.Same(running, file.ScanAsync());
        await running;

        // Once it has finished, the list is filled and the file is free again.
        Assert.False(file.IsBusy);
        Assert.Contains(file.VisibleEntries, row => row.Entry.Kind == FileKind.Resource);
        Assert.NotSame(running, file.ScanAsync(rescan: true));
        await file.ScanAsync();
    }

    private static EntryRowViewModel Row(OpenedFileViewModel file, EntryCategory category) =>
        file.VisibleEntries.First(row => row.Entry.Category == category);

    [Fact]
    public async Task The_sidebar_lists_the_categories_found_with_counts()
    {
        OpenedFileViewModel file = await OpenScanned();

        Assert.Equal(
            [(EntryCategory.Models, 1), (EntryCategory.Textures, 1), (EntryCategory.Text, 1), (EntryCategory.Other, 1)],
            file.Categories.Select(node => (node.Category, node.Count)));
        Assert.Equal("Models", file.Categories[0].Title);
        Assert.Equal("All entries", file.ScopeTitle);

        file.Category = EntryCategory.Textures;

        EntryRowViewModel row = Assert.Single(file.VisibleEntries);
        Assert.Equal("Texture dictionary", row.Kind);
        Assert.Equal("rock", row.Entry.Label);
        Assert.Equal("1 of 4 entries", file.CountText);
        Assert.Equal("Textures", file.ScopeTitle);

        // The filter works within the category.
        file.FilterText = "nothing-like-this";
        Assert.Empty(file.VisibleEntries);
        Assert.Equal("No entries match the filter.", file.EmptyText);

        file.FilterText = string.Empty;
        file.Category = null;
        Assert.Equal(4, file.VisibleEntries.Count);
    }

    [Fact]
    public async Task Selecting_an_entry_opens_the_tab_that_shows_it()
    {
        OpenedFileViewModel file = await OpenScanned();

        file.SelectedEntry = Row(file, EntryCategory.Models);
        Assert.Equal(PreviewTab.Model, (PreviewTab)file.PreviewTabIndex);
        await file.ModelLoading;
        await file.ModelPreview.Decoding;
        Assert.NotNull(file.ModelPreview.Model);

        file.SelectedEntry = Row(file, EntryCategory.Textures);
        Assert.Equal(PreviewTab.Textures, (PreviewTab)file.PreviewTabIndex);
        await file.TexturesLoading;
        Assert.Equal(2, file.TexturePreview.Textures.Count);

        file.SelectedEntry = Row(file, EntryCategory.Text);
        Assert.Equal(PreviewTab.Text, (PreviewTab)file.PreviewTabIndex);

        file.SelectedEntry = Row(file, EntryCategory.Other);
        Assert.Equal(PreviewTab.Hex, (PreviewTab)file.PreviewTabIndex);

        // Viewing a model's textures stays on Textures when moving to a model.
        file.PreviewTabIndex = (int)PreviewTab.Textures;
        file.SelectedEntry = Row(file, EntryCategory.Models);
        Assert.Equal(PreviewTab.Textures, (PreviewTab)file.PreviewTabIndex);
        await file.TexturesLoading;
        Assert.Contains("paint_d", file.TexturePreview.Textures.Select(t => t.Name));
    }

    [Fact]
    public async Task Hex_or_details_picked_by_hand_stay_until_a_content_tab_is_picked()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = Row(file, EntryCategory.Text);

        file.PreviewTabIndex = (int)PreviewTab.Details;
        file.SelectedEntry = Row(file, EntryCategory.Models);
        Assert.Equal(PreviewTab.Details, (PreviewTab)file.PreviewTabIndex);
        Assert.Contains(file.Details, row => row.Label == "Kind" && row.Value == "Resource");

        // Double-clicking an entry shows it properly, and following resumes.
        file.ShowBestTab();
        Assert.Equal(PreviewTab.Model, (PreviewTab)file.PreviewTabIndex);
        await file.ModelLoading;
        await file.ModelPreview.Decoding;
        Assert.NotNull(file.ModelPreview.Model);

        file.SelectedEntry = Row(file, EntryCategory.Textures);
        Assert.Equal(PreviewTab.Textures, (PreviewTab)file.PreviewTabIndex);
    }

    [Fact]
    public async Task Export_writes_each_entry_in_the_form_that_suits_it()
    {
        OpenedFileViewModel file = await OpenScanned();
        string output = Path.Combine(_directory, "out");

        await file.ExportAsync([.. file.VisibleEntries.Select(row => row.Entry)], output, new ExportOptions());

        string[] written = [.. Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(output, path).Replace('\\', '/')).Order()];
        Assert.Contains(written, path => path.StartsWith("prop_crate_", StringComparison.Ordinal) && path.EndsWith(".glb", StringComparison.Ordinal));
        Assert.Contains(written, path => path.StartsWith("rock_", StringComparison.Ordinal) && path.EndsWith("/rock_diffuse.png", StringComparison.Ordinal));
        Assert.Contains(written, path => path.StartsWith("rock_", StringComparison.Ordinal) && path.EndsWith("/rock_normal.png", StringComparison.Ordinal));
        Assert.Contains(written, path => path.EndsWith(".xml", StringComparison.Ordinal));
        Assert.Contains(written, path => path.EndsWith(".bin", StringComparison.Ordinal));
        Assert.DoesNotContain(written, path => path.EndsWith(".partial", StringComparison.Ordinal));
        Assert.Equal(5, written.Length);
        Assert.Equal(output, file.ResultFolder);

        byte[] glb = File.ReadAllBytes(Path.Combine(output, written.First(path => path.EndsWith(".glb", StringComparison.Ordinal))));
        Assert.Equal("glTF"u8.ToArray(), glb[..4]);

        // Again: everything is there already, so nothing is overwritten.
        DateTime[] before = [.. written.Select(path => File.GetLastWriteTimeUtc(Path.Combine(output, path)))];
        await Task.Delay(20);
        await file.ExportAsync([.. file.VisibleEntries.Select(row => row.Entry)], output, new ExportOptions());
        Assert.Equal(before, written.Select(path => File.GetLastWriteTimeUtc(Path.Combine(output, path))));
    }

    [Fact]
    public async Task Export_can_write_obj_models_and_dds_textures()
    {
        OpenedFileViewModel file = await OpenScanned();
        string output = Path.Combine(_directory, "out");
        var options = new ExportOptions { Models = ModelFileFormat.Obj, Textures = TextureFileFormat.Dds };

        await file.ExportAsync([Row(file, EntryCategory.Models).Entry, Row(file, EntryCategory.Textures).Entry], output, options);

        string[] names = [.. Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OfType<string>()];
        Assert.Contains(names, name => name.EndsWith(".obj", StringComparison.Ordinal));
        Assert.Contains(names, name => name.EndsWith(".mtl", StringComparison.Ordinal));
        Assert.Contains("rock_diffuse.dds", names);
        Assert.Equal("DDS "u8.ToArray(), File.ReadAllBytes(Directory.EnumerateFiles(output, "rock_diffuse.dds", SearchOption.AllDirectories).Single())[..4]);
    }

    [Fact]
    public async Task Every_texture_shown_can_be_exported_at_once()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = Row(file, EntryCategory.Textures);
        await file.TexturesLoading;
        string output = Path.Combine(_directory, "textures");

        await file.ExportTexturesAsync(output, new ExportOptions());

        Assert.Equal(["rock_diffuse.png", "rock_normal.png"], Directory.GetFiles(output).Select(Path.GetFileName).Order());
        Assert.Equal(output, file.ResultFolder);
    }

    [Fact]
    public void Exports_say_what_each_entry_becomes()
    {
        var options = new ExportOptions();
        ArchiveEntry Entry(FileKind kind, ContentKind content) => new("x", kind, [new EntryChunk(16, 1, 1)], null, content);

        Assert.Equal("GLB", EntryExporter.Describe(Entry(FileKind.Resource, ContentKind.Fragment), options));
        Assert.Equal("OBJ", EntryExporter.Describe(Entry(FileKind.Resource, ContentKind.Drawable), options with { Models = ModelFileFormat.Obj }));
        Assert.Equal("PNG images", EntryExporter.Describe(Entry(FileKind.Resource, ContentKind.TextureDictionary), options));
        Assert.Equal("XML", EntryExporter.Describe(Entry(FileKind.Psin, ContentKind.Other), options));
        Assert.Equal("text", EntryExporter.Describe(Entry(FileKind.Resource, ContentKind.TextTable), options));
        Assert.Equal("raw data", EntryExporter.Describe(Entry(FileKind.Xml, ContentKind.Other), options));
        Assert.Equal("raw data", EntryExporter.Describe(Entry(FileKind.Resource, ContentKind.Other), options));
    }

    [Fact]
    public async Task A_folder_opens_its_archives_and_is_remembered()
    {
        string game = Path.Combine(_directory, "game");
        WriteArchive("a.rpf", Path.Combine(game, "pack", "a"));
        WriteArchive("b.rpf", Path.Combine(game, "pack", "b"));
        File.WriteAllBytes(Path.Combine(game, "readme.txt"), [1, 2, 3]);
        var recent = new RecentFiles(Path.Combine(_directory, "recent.txt"));
        var main = new MainViewModel(null, recent: recent);
        _opened.Add(main);

        main.OpenFolder(game);

        Assert.Equal(["a.rpf", "b.rpf"], main.Files.Select(file => file.Name));
        Assert.True(main.HasFiles);

        // The overview shows, with no file selected and every archive folded until selected.
        Assert.True(main.IsHomeShown);
        Assert.Null(main.SelectedFile);
        Assert.Equal(Path.GetFullPath(game), main.OpenedFolder);
        Assert.Equal([false, false], main.Files.Select(file => file.IsExpanded));
        main.SelectedNode = main.Files[1];
        Assert.True(main.Files[1].IsExpanded);
        Assert.False(main.IsHomeShown);
        Assert.Equal([game], main.RecentPaths);
        Assert.Equal([game], recent.Load());
        await Task.WhenAll(main.Files.Select(file => file.ScanAsync()));
        await WaitFor(() => main.Files.All(file => file.Index is not null));
        Assert.All(main.Files, file => Assert.Equal(4, file.Index!.Entries.Count));

        main.OpenFolder(Path.Combine(_directory, "nowhere-" + Guid.NewGuid()));
        Assert.StartsWith("Could not open", main.Status);
    }

    [Fact]
    public async Task The_sidebar_selection_picks_the_file_and_its_category()
    {
        var main = new MainViewModel(null);
        _opened.Add(main);
        main.OpenFiles([WriteArchive()]);
        OpenedFileViewModel file = main.Files.Single();
        Assert.Same(file, main.SelectedNode);
        Assert.Equal("mixed.rpf – Angel9", main.WindowTitle);
        await WaitFor(() => file.Categories.Count > 0);

        main.SelectedNode = file.Categories.Single(node => node.Category == EntryCategory.Models);
        Assert.Same(file, main.SelectedFile);
        Assert.Equal(EntryCategory.Models, file.Category);
        Assert.Single(file.VisibleEntries);

        main.SelectedNode = file;
        Assert.Null(file.Category);
        Assert.Equal(4, file.VisibleEntries.Count);

        main.CloseSelectedFile();
        Assert.Null(main.SelectedNode);
        Assert.False(main.HasFiles);
        Assert.Equal("Angel9", main.WindowTitle);
    }

    [Fact]
    public void Recent_files_keep_the_newest_first_without_repeats()
    {
        var recent = new RecentFiles(Path.Combine(_directory, "sub", "recent.txt"));
        Assert.Empty(recent.Load());

        recent.Add(["a", "b"]);
        Assert.Equal(["b", "a"], recent.Load());

        recent.Add(["A"]);
        Assert.Equal(["A", "b"], recent.Load());

        recent.Add(Enumerable.Range(0, 20).Select(i => $"f{i}"));
        Assert.Equal(RecentFiles.MaxCount, recent.Load().Count);
        Assert.Equal("f19", recent.Load()[0]);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for the view model.");
            await Task.Delay(10);
        }
    }
}
