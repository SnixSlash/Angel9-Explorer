using Angel9.App.ViewModels;
using Angel9.Core.IO;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>Browsing a game's texture pools: the sidebar section, pool sets, the filter, the grid and its thumbnails.</summary>
public sealed class TextureBrowsingTests : IDisposable
{
    private readonly string _game = Directory.CreateTempSubdirectory("angel9-pools-").FullName;
    private readonly List<IDisposable> _opened = [];

    public void Dispose()
    {
        foreach (IDisposable item in _opened)
        {
            item.Dispose();
        }

        Directory.Delete(_game, recursive: true);
    }

    /// <summary>A pool of <paramref name="count"/> small textures (the second of each pair 256 wide, to filter on).</summary>
    private string WritePool(string relative, int count)
    {
        TextureTestData.PoolTexture[] textures =
        [
            .. Enumerable.Range(0, count).Select(i => new TextureTestData.PoolTexture(
                TextureTestData.Gradient(string.Empty, i % 2 == 0 ? 64 : 256, 64, 1), Page: (uint)(16 + (i * 16)), Mode: 2)),
        ];
        string path = Path.Combine(_game, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, TextureTestData.BuildPool(textures));
        return path;
    }

    private (string Terrain0, string Terrain1, string Props, string Pack) WriteGame() => (
        WritePool(Path.Combine("data", "ttdb", "terrain", "ttdb_terrain_0_1.ttpf"), 3),
        WritePool(Path.Combine("data", "ttdb", "terrain", "ttdb_terrain_1_1.ttpf"), 2),
        WritePool(Path.Combine("data", "ttdb", "props", "ttdb_props.ttpf"), 4),
        WritePool(Path.Combine("pack", "story000", "data", "ttdb", "maps", "ttdb_maps.ttpf"), 1));

    [Fact]
    public void A_set_of_pools_reads_each_texture_from_its_own_pool()
    {
        (string terrain0, string terrain1, _, _) = WriteGame();
        string broken = Path.Combine(_game, "broken.ttpf");
        File.WriteAllBytes(broken, new byte[100]);

        using var set = TextureSetSource.Open([(terrain0, "terrain_0"), (terrain1, "terrain_1"), (broken, "broken")]);

        Assert.Equal(5, set.Textures.Count);
        Assert.Equal(2, set.PoolCount);
        Assert.StartsWith("broken: ", Assert.Single(set.Notes));
        Assert.Equal("terrain_1", set.PoolOf(set.Textures[3]));
        using var source = new FileByteSource(terrain1);
        TexturePool alone = TexturePool.Open(source);
        Assert.Equal(alone.ReadLevel(alone.Textures[0], 0, 0, TilingRules.Default), set.ReadLevel(set.Textures[3], 0, 0, TilingRules.Default));
        Assert.Throws<ArgumentException>(() => set.ReadLevel(alone.Textures[0], 0, 0, TilingRules.Default));
    }

    [Fact]
    public void The_pools_section_groups_pools_by_folder()
    {
        (string terrain0, string terrain1, string props, string pack) = WriteGame();
        var library = new PoolLibraryViewModel((_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException());

        Assert.True(library.Add([props, terrain1, pack, terrain0]));
        Assert.False(library.Add([terrain0]));

        Assert.Equal(4, library.PoolCount);
        Assert.Equal(["maps", "props", "terrain"], library.Categories.Select(c => c.Name));
        Assert.Equal(["ttdb_terrain_0_1", "ttdb_terrain_1_1"], library.Categories[2].Pools.Select(p => p.Title));
        Assert.Equal("story000 · ttdb_maps", library.Categories[0].Pools[0].Title);
        Assert.Equal(("loose", "core · textures_loose"), PoolLibraryViewModel.Describe(Path.Combine("pack", "core", "data", "ttdb", "textures_loose.ttpf")));
        Assert.Equal(Path.Combine(_game, "data", "ttdb"), MainViewModel.CommonFolder([terrain0, props]));
    }

    [Fact]
    public async Task Opening_a_game_folder_lists_its_pools_and_shows_a_folder_of_them_together()
    {
        (_, _, _, string pack) = WriteGame();
        var main = new MainViewModel(null);
        _opened.Add(main);

        main.OpenFolder(_game);

        // No archives: the pools section is selected, with every pool as one set.
        Assert.Same(main.Pools, main.SelectedNode);
        Assert.True(main.HasFiles);
        Assert.Equal(SidebarTab.Pools, main.SidebarTab);
        Assert.Empty(main.ArchiveItems);
        Assert.Equal([main.Pools, .. main.Pools.Categories], main.PoolItems);
        OpenedFileViewModel all = main.SelectedFile!;
        Assert.True(all.IsPoolSet);
        await all.TexturesLoading;
        Assert.Equal(10, all.TexturePreview.Textures.Count);
        Assert.Equal("4 texture pools", all.ScopeTitle);

        main.SelectedNode = main.Pools.Categories.Single(c => c.Name == "terrain");
        OpenedFileViewModel terrain = main.SelectedFile!;
        Assert.Equal("terrain", terrain.Name);
        await terrain.TexturesLoading;
        Assert.Equal(5, terrain.TexturePreview.Textures.Count);
        Assert.Contains("2 texture pools, 5 textures", terrain.TexturePreview.Caption);
        Assert.Equal(["terrain_0_1 #000000", "terrain_0_1 #000001"], terrain.TexturePreview.Textures.Take(2).Select(t => t.Name));
        terrain.TexturePreview.SelectedTexture = terrain.TexturePreview.Textures[4];
        Assert.Contains(terrain.TexturePreview.Details, row => row.Label == "Pool" && row.Value == "ttdb_terrain_1_1");
        Assert.Contains(terrain.TexturePreview.Details, row => row.Label == "Name" && row.Value == "terrain_1_1 #000001");

        // Exporting the set names the files as shown, so textures of different pools do not collide.
        terrain.TexturePreview.Filter = "64×64";
        Assert.Same(terrain.TexturePreview.Visible[0], terrain.TexturePreview.SelectedTexture); // the hidden selection moved
        string output = Path.Combine(_game, "out");
        await terrain.ExportTexturesAsync(output, new Angel9.Formats.Export.ExportOptions());
        Assert.Equal(
            [.. terrain.TexturePreview.Visible.Select(row => SafePath.SanitizeSegment(row.Name) + ".png")],
            Directory.GetFiles(output).Select(Path.GetFileName).Order());
        Assert.Equal(3, Directory.GetFiles(output).Length);

        PoolNodeViewModel maps = main.Pools.Categories.Single(c => c.Name == "maps").Pools.Single();
        main.SelectedNode = maps;
        Assert.Equal(pack, main.SelectedFile!.Path);
        Assert.False(main.SelectedFile.IsPoolSet);
        await main.SelectedFile.TexturesLoading;
        Assert.Single(main.SelectedFile.TexturePreview.Textures);
        Assert.Same(maps, main.SelectedNode);
    }

    [Fact]
    public async Task The_sidebar_has_a_tab_for_archives_in_their_folders_and_one_for_pools()
    {
        WriteGame();
        byte[] archive = TestData.BuildArchive(TestData.Compressible(2_000, seed: 1)).Bytes;
        foreach (string relative in new[] { "levels.rpf", Path.Combine("pack", "story000", "story000.rpf"), Path.Combine("pack", "story000", "story000_script.rpf"), Path.Combine("pack", "core", "core.rpf") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_game, relative))!);
            File.WriteAllBytes(Path.Combine(_game, relative), archive);
        }

        var main = new MainViewModel(null);
        _opened.Add(main);
        main.OpenFolder(_game);

        // The archives as on disk: the pack folder before the main archives. A pack folder holding
        // one archive shows the archive in its place; story000 holds two, so it stays a folder.
        Assert.Equal(SidebarTab.Archives, main.SidebarTab);
        FolderNodeViewModel pack = Assert.IsType<FolderNodeViewModel>(main.ArchiveItems[0]);
        Assert.Equal("pack", pack.Name);
        FolderNodeViewModel story = Assert.IsType<FolderNodeViewModel>(pack.Children[0]);
        Assert.Equal("story000", story.Name);
        Assert.Equal(["story000.rpf", "story000_script.rpf"], story.Children.Cast<OpenedFileViewModel>().Select(a => a.Name));
        Assert.Equal("core.rpf", Assert.IsType<OpenedFileViewModel>(pack.Children[1]).Name);
        Assert.Equal(3, pack.ArchiveCount);
        Assert.Equal("levels.rpf", Assert.IsType<OpenedFileViewModel>(main.ArchiveItems[1]).Name);
        Assert.Equal(("Archives (4)", "Texture pools (4)"), (main.ArchivesTabTitle, main.PoolsTabTitle));
        Assert.True(main.IsHomeShown); // a game folder opens on the overview
        Assert.Null(main.SelectedFile);

        // Selecting a folder row changes nothing on the right.
        main.SelectedNode = pack;
        Assert.True(main.IsHomeShown);
        Assert.Null(main.SelectedFile);

        // The pools tab starts on all pools together, and each tab keeps its own selection.
        main.SidebarTab = SidebarTab.Pools;
        Assert.Same(main.Pools, main.SelectedNode);
        Assert.True(main.SelectedFile!.IsPoolSet);
        PoolCategoryViewModel props = main.Pools.Categories.Single(c => c.Name == "props");
        main.SelectedPoolNode = props;
        Assert.Same(props, main.SelectedNode);
        Assert.StartsWith("1 pool · ", props.Summary);

        OpenedFileViewModel core = main.Files.Single(f => f.Name == "core.rpf");
        main.SidebarTab = SidebarTab.Archives;
        Assert.Same(pack, main.SelectedNode);
        main.SelectedArchiveNode = core;
        Assert.Same(core, main.SelectedFile);
        main.SidebarTab = SidebarTab.Pools;
        Assert.Same(props, main.SelectedNode);
        Assert.Equal("props", main.SelectedFile!.Name);
        main.SidebarTab = SidebarTab.Archives;
        Assert.Same(core, main.SelectedFile);

        // Closing an archive takes it out of its folder.
        main.CloseSelectedFile();
        Assert.Equal([story], pack.Children);
        Assert.Equal("Archives (3)", main.ArchivesTabTitle);
        await Task.WhenAll(main.Files.Select(f => f.ScanAsync()));
    }

    [Fact]
    public async Task The_texture_filter_and_grid_follow_the_textures_shown()
    {
        string props = WritePool(Path.Combine("data", "ttdb", "props", "ttdb_props.ttpf"), 7);
        var source = new FileByteSource(props);
        var file = new OpenedFileViewModel(Angel9.Core.FileProbe.Probe(props, source), source);
        _opened.Add(file);
        await file.TexturesLoading;
        TexturePreviewViewModel textures = file.TexturePreview;

        Assert.Equal("7 textures", textures.VisibleText);
        textures.Columns = 3;
        Assert.Equal([3, 3, 1], textures.GridRows.Select(row => row.Tiles.Count));

        textures.Filter = "256";
        Assert.Equal("3 of 7 textures", textures.VisibleText);
        Assert.All(textures.Visible, row => Assert.Equal("256×64", row.Size));
        Assert.Equal([3], textures.GridRows.Select(row => row.Tiles.Count));
        textures.Filter = "-256 r8g8b8a8";
        Assert.Equal(4, textures.Visible.Count);
        textures.Filter = string.Empty;

        // Moving through the grid by keyboard: across, down a row, and clamped at the ends.
        textures.SelectedTexture = textures.Visible[0];
        Assert.True(textures.Visible[0].IsSelected);
        Assert.Same(textures.GridRows[1], textures.MoveSelection(3));
        Assert.Same(textures.Visible[3], textures.SelectedTexture);
        Assert.False(textures.Visible[0].IsSelected);
        Assert.True(textures.Visible[3].IsSelected);
        textures.MoveSelection(100);
        Assert.Same(textures.Visible[6], textures.SelectedTexture);
        Assert.Same(textures.GridRows[2], textures.SelectedRow);
        textures.MoveSelection(-100);
        Assert.Same(textures.Visible[0], textures.SelectedTexture);
    }

    [Fact]
    public async Task Thumbnails_decode_when_asked_for_and_stay_small()
    {
        string props = WritePool(Path.Combine("data", "ttdb", "props", "ttdb_props.ttpf"), 4);
        var source = new FileByteSource(props);
        var file = new OpenedFileViewModel(Angel9.Core.FileProbe.Probe(props, source), source);
        _opened.Add(file);
        await file.TexturesLoading;
        TextureRowViewModel wide = file.TexturePreview.Textures[1];

        Assert.Null(wide.Thumbnail); // asking starts the decode
        await file.TexturePreview.Thumbnails!.Idle;

        DecodedImage thumbnail = wide.Thumbnail!;
        Assert.Equal((128, 32), (thumbnail.Width, thumbnail.Height)); // 256×64, halved to fit 128
        Assert.Null(file.TexturePreview.Textures[0].ThumbnailProblem);

        DecodedImage big = new(new byte[2048 * 1024 * 4], 2048, 1024);
        Assert.Equal((128, 64), (ThumbnailLoader.Shrink(big).Width, ThumbnailLoader.Shrink(big).Height));
    }

    [Fact]
    public async Task A_cube_shows_its_six_faces_as_a_cross_and_a_click_picks_one()
    {
        SyntheticTexture cube = TextureTestData.Gradient("sky", 64, 64, 7) with { Depth = 6, Dimension = 2 };
        string path = Path.Combine(_game, "lighting.ttpf");
        File.WriteAllBytes(path, TextureTestData.BuildPool([new TextureTestData.PoolTexture(cube, Page: 16, Mode: 2, Streamed: 1)]));
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(Angel9.Core.FileProbe.Probe(path, source), source);
        _opened.Add(file);
        await file.TexturesLoading;
        TexturePreviewViewModel preview = file.TexturePreview;
        await preview.Decoding;

        Assert.Equal(["All six faces", "Face 0 (+X)", "Face 1 (−X)", "Face 2 (+Y)", "Face 3 (−Y)", "Face 4 (+Z)", "Face 5 (−Z)"], preview.SliceChoices);
        Assert.Equal(0, preview.SelectedSlice);
        Assert.True(preview.ShowsCross);
        Assert.Equal((256, 192), (preview.Image!.Width, preview.Image.Height));
        Assert.Contains("all six faces, 64×64 each", preview.ImageCaption);

        // The +X face sits right of +Z, in the middle row; the top-left corner of the cross is empty.
        Assert.Equal(0, preview.FaceAt(160, 100));
        Assert.Equal(-1, preview.FaceAt(10, 10));
        Assert.False(preview.ShowFaceAt(10, 10));
        Assert.True(preview.ShowFaceAt(160, 100));
        await preview.Decoding;
        Assert.Equal(1, preview.SelectedSlice);
        Assert.False(preview.ShowsCross);
        Assert.Equal(TextureTestData.ArraySliceLevels(cube, 0)[0], preview.Image!.Rgba);
        Assert.Equal(-1, preview.FaceAt(160, 100)); // a single face has no cross to click

        // PNG export writes what is shown: the face now, the cross once it is chosen again.
        string png = Path.Combine(_game, "face.png");
        Assert.Contains("face 0 (+x)", await preview.ExportAsync(png, dds: false));
        Assert.Equal(64, PngWidth(png));
        preview.SelectedSlice = 0;
        await preview.Decoding;
        Assert.Contains("all six faces", await preview.ExportAsync(png, dds: false));
        Assert.Equal(256, PngWidth(png));
        Assert.Contains("a cube with all six faces", await preview.ExportAsync(Path.Combine(_game, "sky.dds"), dds: true));

        // The grid's preview is the cross too.
        TextureRowViewModel row = preview.Textures[0];
        Assert.Null(row.Thumbnail);
        await preview.Thumbnails!.Idle;
        Assert.Equal((128, 96), (row.Thumbnail!.Width, row.Thumbnail.Height));

        static int PngWidth(string path) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(path).AsSpan(16));
    }

    [Fact]
    public async Task A_level_that_cannot_be_decoded_gives_way_to_the_largest_that_can()
    {
        // The BC1 texture's top level lies in BC6H BCPack chunks, which are not shown; mip 1 is readable.
        SyntheticTexture blocks = TextureTestData.SolidBlocks("b", 512, 512, 10);
        TextureTestData.PoolTexture[] textures = [new(blocks, Page: 16, Mode: 0)];
        TexturePool probe = TexturePool.Open(new MemoryByteSource(TextureTestData.BuildPool(textures)));
        TextureLayout layout = TextureLayout.Compute(DxgiFormats.Get(71), 512, 512, 10, TextureLayout.LargeTile);
        long mip0 = probe.Textures[0].DataOffset + layout.Mips[0].Offset;
        HashSet<int> packed = [.. Enumerable.Range(0, probe.Chunks.Count).Where(i => probe.Chunks[i].VirtualOffset >= mip0 && probe.Chunks[i].VirtualOffset < mip0 + (128 * 128 * 8))];
        string path = Path.Combine(_game, "packed.ttpf");
        File.WriteAllBytes(path, TextureTestData.BuildPool(textures, packed, bcPackMode: Angel9.Formats.Textures.BcPack.BcPackMode.Bc6H));
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(Angel9.Core.FileProbe.Probe(path, source), source);
        _opened.Add(file);
        await file.TexturesLoading;
        TexturePreviewViewModel preview = file.TexturePreview;
        await preview.Decoding;

        Assert.Equal(0, preview.SelectedMip);
        Assert.Equal((256, 256), (preview.Image!.Width, preview.Image.Height));
        Assert.Contains("mip 1 (mip 0 cannot be shown: This level is compressed with Xbox BCPack BC6H.", preview.ImageCaption);
    }

    [Fact]
    public void Closing_a_set_of_pools_while_it_opens_leaves_no_file_open()
    {
        // The set opens its pools on another thread when it is made; closing it at once must stop
        // that and close what it opened, so the pools can be deleted straight away.
        for (int round = 0; round < 5; round++)
        {
            string folder = Path.Combine(_game, $"round{round}");
            string[] pools = [.. Enumerable.Range(0, 8).Select(i => WritePool(Path.Combine($"round{round}", $"ttdb_maps_{i}.ttpf"), 20))];
            OpenedFileViewModel set = OpenedFileViewModel.ForPoolSet("maps", folder, [.. pools.Select(p => (p, Path.GetFileNameWithoutExtension(p)))]);

            set.Dispose();

            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Shrinking_keeps_small_previews_as_they_are()
    {
        DecodedImage big = new(new byte[2048 * 1024 * 4], 2048, 1024);
        Assert.Equal((128, 64), (ThumbnailLoader.Shrink(big).Width, ThumbnailLoader.Shrink(big).Height));
        DecodedImage pixels = new([10, 20, 30, 255, 30, 40, 50, 255], 2, 1);
        Assert.Same(pixels, ThumbnailLoader.Shrink(pixels));
    }
}
