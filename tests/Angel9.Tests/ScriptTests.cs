using System.Numerics;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;
using Angel9.Formats.Scripts;

namespace Angel9.Tests;

/// <summary>Script archives on synthetic data: script-data trees, the object graph, the layout, and the Script tab.</summary>
public sealed class ScriptTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "angel9-scripts-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    public ScriptTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private static ScriptDataTree ReadTree(byte[] psin) =>
        ScriptDataTree.TryRead(PsinFile.Read(psin).Document!) ?? throw new InvalidDataException("not script data");

    [Fact]
    public void A_script_data_tree_reads_its_nodes_attributes_and_values()
    {
        byte[] psin = ScriptTestData.DataPsin(ScriptTestData.SampleTree());
        Assert.True(ScriptCatalogue.HasScriptDataBlock(psin));
        Assert.True(ScriptDataTree.IsScriptData(PsinFile.Read(psin).Document!));

        ScriptDataTree tree = ReadTree(psin);
        Assert.Empty(tree.Notes);
        Assert.Equal(4, tree.Nodes.Count);
        ScriptDataNode root = tree.Root!;
        Assert.Equal(Joaat.HashName("root"), root.Name);
        Assert.Equal(2, root.Children.Count);

        ScriptDataNode spawn = root.Children[0];
        Assert.Equal(Joaat.HashName("spawn"), spawn.Name);
        Assert.Same(root, spawn.Parent);
        Assert.Equal(5, spawn.Attributes.Count);
        Assert.Equal([ScriptValueKind.Hash, ScriptValueKind.Vector, ScriptValueKind.Float, ScriptValueKind.Integer, ScriptValueKind.Boolean], spawn.Attributes.Select(a => a.Kind));
        Assert.Equal(new Vector3(1, 2, 3), tree.Vector(spawn.Attributes[1]));
        Assert.Equal(Murmur3.AssetKey("car_01"), tree.Hash64(spawn.Attributes[0]));

        NameDictionary names = ScriptTestData.Names();
        Assert.Equal(["car_01", "1, 2, 3", "1.5", "7", "true"], spawn.Attributes.Select(a => tree.ValueText(a, names.Find)));
        Assert.Equal(new Vector3(10, 20, 30), tree.Vector(Assert.Single(spawn.Children).Attributes[0]));
        Assert.Equal("-5", tree.ValueText(root.Children[1].Attributes[1], names.Find));
    }

    [Fact]
    public void Field_offsets_come_from_the_files_own_schema()
    {
        ScriptDataTree tree = ReadTree(ScriptTestData.DataPsin(ScriptTestData.SampleTree(), shuffleNodeFields: true));
        Assert.Equal(4, tree.Nodes.Count);
        Assert.Equal(Joaat.HashName("point"), tree.Root!.Children[0].Children[0].Name);
        Assert.Equal(2, tree.Root.Children[1].Attributes.Count);
    }

    [Fact]
    public void Script_data_writes_as_xml_and_sums_up_its_places()
    {
        ScriptDataTree tree = ReadTree(ScriptTestData.DataPsin(ScriptTestData.SampleTree()));
        NameDictionary names = ScriptTestData.Names();
        string xml = ScriptDataXml.Write(tree, names);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml, StringComparison.Ordinal);
        Assert.Contains("<spawn id=\"car_01\" position=\"1, 2, 3\" heading=\"1.5\" flags=\"7\" active=\"true\">", xml, StringComparison.Ordinal);
        Assert.Contains($"id=\"0x{Joaat.HashName("mystery"):X8} #{Murmur3.AssetKey("mystery"):X16}\"", xml, StringComparison.Ordinal);
        Assert.Contains("<point position=\"10, 20, 30\" />", xml, StringComparison.Ordinal);

        ScriptDataSummary summary = ScriptDataSummary.Of(tree, names);
        Assert.Equal(2, summary.Positions.Count);
        Assert.Equal("spawn car_01", summary.Positions[0].Label);
        Assert.Equal(1.5f, summary.Positions[0].Heading);
        Assert.Null(summary.Positions[1].Heading);
        Assert.Equal("scriptdata_car_01", ScriptDataSummary.Title(tree, names));
        Assert.Contains("car_01", summary.Text, StringComparison.Ordinal);

        // Named hashes: 4 tags, 8 attribute names and 2 values; all but "mystery" known.
        Assert.Equal(14, summary.Hashes);
        Assert.Equal(13, summary.NamedHashes);
    }

    [Fact]
    public void The_object_graph_reads_its_records_trees_and_arrays()
    {
        byte[] data = ScriptTestData.SampleGraph();
        Assert.True(ScriptObjectGraph.LooksLikeGraph(data));
        Assert.False(ScriptObjectGraph.LooksLikeGraph(new byte[64]));

        ScriptObjectGraph graph = ScriptObjectGraph.Read(data);
        Assert.Equal(5, graph.Records.Count);
        Assert.Equal([0, 4], graph.Roots.Select(r => r.Index));
        Assert.Equal(0x11111111u, graph.Roots[0].RootId);
        Assert.Equal(3, graph.PointerCount);
        Assert.Contains(graph.Notes, n => n.Contains("lead to no record", StringComparison.Ordinal));

        GraphRecord array = Assert.Single(graph.Children(graph.Records[0]));
        Assert.True(array.IsArray);
        Assert.Equal((2, 16), graph.ArrayShape(array));
        Assert.Equal([2, 3], graph.Children(array).Select(r => r.Index));
        Assert.Equal(graph.Records[0], graph.Parent(array));
        Assert.Equal(3, graph.MaxDepth());
        Assert.Equal(4, ScriptGraphText.Count(graph, graph.Roots[0]));
        Assert.Equal("10f", ScriptGraphText.Word(0x4120_0000));

        string[] lines = [.. ScriptGraphText.Lines(graph, graph.Roots[0], NameDictionary.Empty, 10)];
        Assert.Equal("#0 0xAAAA0001 (root 0x11111111)", lines[0]);
        Assert.Contains(lines, l => l.Contains("#1 array of 2 x 16 bytes", StringComparison.Ordinal));
    }

    [Fact]
    public void The_layout_finds_nested_archives_and_protected_files()
    {
        ScriptTestData.SyntheticScriptArchive archive = ScriptTestData.ScriptArchive();
        var source = new MemoryByteSource(archive.Bytes);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());
        Assert.Contains(index.Entries, e => e.Offset == archive.Data);
        Assert.Contains(index.Entries, e => e.Offset == archive.Graph);

        ScriptArchiveLayout layout = ScriptArchiveLayout.Read(source, index);
        NestedArchive nested = Assert.Single(layout.Archives);
        Assert.Equal(0x1000, nested.Offset);
        Assert.Equal(0x1200, nested.PayloadStart);
        Assert.Equal(4, nested.EntryCount);
        Assert.Equal(7, nested.Level);
        Assert.Equal(
            [(archive.ProtectedA, (long)archive.LengthA), (archive.ProtectedB, (long)archive.LengthB)],
            layout.ProtectedFiles.Select(p => (p.Offset, p.Length)));

        // An archive without nested archives has no protected files.
        var plain = new MemoryByteSource(TestData.BuildArchive(TestData.Random(5000, seed: 1)).Bytes);
        Assert.Empty(ScriptArchiveLayout.Read(plain, CarvingScanner.Scan(plain)).ProtectedFiles);
    }

    [Fact]
    public void The_catalogue_types_and_labels_the_entries_and_feeds_search()
    {
        ScriptTestData.SyntheticScriptArchive archive = ScriptTestData.ScriptArchive();
        var source = new MemoryByteSource(archive.Bytes);
        ArchiveIndex index = CarvingScanner.Scan(source, namer: new ContentNamer());
        ScriptCatalogue catalogue = ScriptCatalogue.Build(source, index, ScriptTestData.Names());

        Assert.Equal([archive.Data], catalogue.DataEntries);
        Assert.Equal([archive.Graph], catalogue.GraphEntries);
        Assert.Equal("scriptdata_car_01", catalogue.LabelOf(archive.Data));
        Assert.Equal("object_graph", catalogue.LabelOf(archive.Graph));
        Assert.Equal(["protected_001", "protected_002"], catalogue.ProtectedEntries.Select(e => e.Label));
        Assert.All(catalogue.ProtectedEntries, e => Assert.Equal(ContentKind.ProtectedScript, e.Content));
        Assert.Equal(EntryCategory.Scripts, catalogue.ProtectedEntries[0].Category);

        // The bytes of a protected entry read as stored.
        byte[] read = new byte[archive.LengthB];
        new EntryByteSource(source, catalogue.ProtectedEntries[1]).Read(0, read);
        Assert.Equal(archive.Bytes.AsSpan((int)archive.ProtectedB, archive.LengthB).ToArray(), read);

        Formats.Search.SearchSegment segment = catalogue.SearchSegment("script.rpf");
        Assert.Equal(4, segment.Count);
        Assert.Contains("scriptdata_car_01", Enumerable.Range(0, segment.Count).Select(segment.NameAt));
        Assert.True(ScriptCatalogue.IsScriptArchive(@"x\pack\story000\story000_script.rpf"));
        Assert.False(ScriptCatalogue.IsScriptArchive("levels.rpf"));
    }

    [Fact]
    public async Task The_script_tab_shows_trees_the_graph_and_protected_files()
    {
        ScriptTestData.SyntheticScriptArchive archive = ScriptTestData.ScriptArchive();
        string path = Path.Combine(_directory, "script.rpf");
        File.WriteAllBytes(path, archive.Bytes);
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source) { Names = ScriptTestData.Names() };
        _owned.Add(file);
        await file.ScanAsync();
        await file.ScriptsFound;

        Assert.Contains(file.Categories, c => c.Category == EntryCategory.Scripts && c.Count == 4);
        EntryRowViewModel data = Assert.Single(file.VisibleEntries, r => r.Entry.Content == ContentKind.ScriptData);
        Assert.Equal("Script data", data.Kind);

        // A tree: its rows, the selected row's attributes, a place, the XML; a filter keeps matches and the rows above them.
        file.SelectedEntry = data;
        Assert.Equal((int)PreviewTab.Script, file.PreviewTabIndex);
        await file.ScriptLoading;
        ScriptPreviewViewModel script = file.ScriptPreview;
        Assert.True(script.ShowRows);
        Assert.Equal(["root", "spawn car_01", "point", $"spawn 0x{Joaat.HashName("mystery"):X8}"], script.Rows.Select(r => r.Title));
        script.SelectedRow = script.Rows[1];
        Assert.True(script.CanShowOnMap);
        Assert.Equal(new Vector3(1, 2, 3), script.SelectedRow.Position);
        Assert.Equal(["id", "position", "heading", "flags", "active"], script.Fields.Select(f => f.Name));
        Assert.True(script.Fields[1].CanOpen); // a position opens the map there
        script.ShowXml = true;
        Assert.True(script.ShowXmlText);
        Assert.Contains("<spawn id=\"car_01\"", script.Xml, StringComparison.Ordinal);
        Assert.Contains(script.XmlLines, l => l.Contains("<point", StringComparison.Ordinal));
        script.ShowXml = false;
        script.FilterText = "point";
        Assert.Equal(["root", "spawn car_01", "point"], script.Rows.Select(r => r.Title));
        script.FilterText = string.Empty;
        script.Toggle(script.Rows[1]);
        Assert.Equal(3, script.Rows.Count);

        string saved = await script.ExportAsync(Path.Combine(_directory, script.ExportFileName()));
        Assert.EndsWith("scriptdata_car_01.xml", saved, StringComparison.Ordinal);
        Assert.Contains("<point", File.ReadAllText(saved), StringComparison.Ordinal);

        // The object graph, with its trees opened on request.
        file.SelectedEntry = Assert.Single(file.VisibleEntries, r => r.Entry.Content == ContentKind.ScriptObjectGraph);
        await file.ScriptLoading;
        Assert.False(script.IsData);
        Assert.Equal(2, script.Rows.Count);
        script.Toggle(script.Rows[0]);
        Assert.Equal(3, script.Rows.Count);
        script.SelectedRow = script.Rows[1];
        Assert.Contains(script.Fields, f => f.Kind == "pointer");
        ScriptFieldRow pointer = script.Fields.First(f => f.Record is not null);
        Assert.Equal("Go to", pointer.OpenLabel);
        script.Reveal(pointer.Record!.Value);
        Assert.Equal(pointer.Record.Value.Index, ((GraphRecord)script.SelectedRow!.Item).Index);
        Assert.Equal(5, script.Rows.Count);

        // A protected file says what it is, and its bytes are one click away.
        file.SelectedEntry = file.VisibleEntries.First(r => r.Entry.Content == ContentKind.ProtectedScript);
        await file.ScriptLoading;
        Assert.True(script.IsProtected);
        Assert.Contains("encrypted", script.Message, StringComparison.Ordinal);
        script.RequestHex();
        Assert.Equal((int)PreviewTab.Hex, file.PreviewTabIndex);
    }

    [Fact]
    public async Task Search_finds_script_entries_and_opens_them_in_the_script_tab_with_their_links()
    {
        ScriptTestData.SyntheticScriptArchive archive = ScriptTestData.ScriptArchive();
        string path = Path.Combine(_directory, "script.rpf");
        File.WriteAllBytes(path, archive.Bytes);
        var main = new MainViewModel(cache: null) { Names = ScriptTestData.Names() };
        main.OpenFiles([path]);
        OpenedFileViewModel file = main.SelectedFile!;
        await file.WhenScanned;
        await file.ScriptsFound;
        await WaitFor(() => !main.SearchIndex.IsBuilding && main.SearchIndex.Index.CountByKind().ContainsKey(Formats.Search.SearchKind.Entry)
            && main.SearchIndex.Index.Segments.Any(s => Enumerable.Range(0, s.Count).Any(i => s.NameAt(i) == "scriptdata_car_01")));

        // Ctrl+K: the label finds the tree, and Enter opens it in the Script tab.
        App.ViewModels.Search.SearchPaletteViewModel palette = main.Palette;
        palette.Open("scriptdata car_01");
        await palette.Searching;
        var first = Assert.IsType<App.ViewModels.Search.PaletteItemRow>(palette.SelectedRow);
        Assert.Equal("scriptdata_car_01", first.Name);
        await palette.ActivateAsync();
        Assert.Equal((int)PreviewTab.Script, file.PreviewTabIndex);
        Assert.Equal(archive.Data, file.SelectedEntry!.Entry.Offset);
        await file.ScriptLoading;
        Assert.True(file.ScriptPreview.IsData);

        // Related: the places it names, and (with nothing else open) no names it links.
        App.ViewModels.Search.RelatedViewModel related = main.Related;
        related.Refresh(force: true);
        await related.Updating;
        Assert.Equal("Places (2)", related.Sections[0].Title);
        Assert.Equal(new App.ViewModels.Search.CoordinatesTarget(1, 2, null), related.Sections[0].Links[0].Target);
        Assert.StartsWith("Names it links", related.Sections[1].Title, StringComparison.Ordinal);

        // A protected file is found by its label too.
        palette.Open("protected_002");
        await palette.Searching;
        Assert.Equal("protected_002", Assert.IsType<App.ViewModels.Search.PaletteItemRow>(palette.SelectedRow).Name);
        await palette.ActivateAsync();
        await file.ScriptLoading;
        Assert.True(file.ScriptPreview.IsProtected);
        main.Dispose();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime timeout = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for the view model.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public void A_tree_whose_arrays_point_outside_the_file_is_refused()
    {
        byte[] psin = ScriptTestData.DataPsin(ScriptTestData.SampleTree());
        MetaDocument document = PsinFile.Read(psin).Document!;

        // Point the node array at block 3 (the vectors), too small for four nodes.
        byte[] root = document.Blocks[0].Data.ToArray();
        root[0x48] = 3;
        var broken = new MetaDocument("PSIN", [.. document.Structs.Values], [], [document.Blocks[0] with { Data = root }, .. document.Blocks.Skip(1)], 1);
        Assert.Throws<InvalidDataException>(() => ScriptDataTree.TryRead(broken));
    }
}
