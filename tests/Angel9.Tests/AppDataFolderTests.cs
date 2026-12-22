using Angel9.App.ViewModels;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Search;
using Angel9.Formats.World;

namespace Angel9.Tests;

public sealed class AppDataFolderTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("angel9-appdata-").FullName;

    private string Current => Path.Combine(_parent, "Angel9");

    private string Edge9 => Path.Combine(_parent, "Edge9");

    private string Rpf9 => Path.Combine(_parent, "Rpf9");

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    /// <summary>What a user of an earlier build has: a scan cache, a world cache, a name list and recent files.</summary>
    private static void WriteOldData(string folder, string recent = @"D:\Game")
    {
        Directory.CreateDirectory(Path.Combine(folder, "scan-cache"));
        Directory.CreateDirectory(Path.Combine(folder, "world-cache"));
        Directory.CreateDirectory(Path.Combine(folder, "names"));
        File.WriteAllBytes(Path.Combine(folder, "scan-cache", "0123abcd.rpf9idx"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(folder, "world-cache", "world.bin"), [5, 6, 7]);
        File.WriteAllText(Path.Combine(folder, "names", "harvested.txt"), "prop_tree_01\n");
        File.WriteAllText(Path.Combine(folder, "recent.txt"), recent + "\n");
    }

    [Theory]
    [InlineData("Edge9")]
    [InlineData("Rpf9")]
    public void An_old_folder_moves_to_the_new_name_with_everything_in_it(string oldName)
    {
        string old = Path.Combine(_parent, oldName);
        WriteOldData(old);

        string root = AppDataFolder.Migrate(_parent);

        Assert.Equal(Current, root);
        Assert.False(Directory.Exists(old));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Path.Combine(root, "scan-cache", "0123abcd.rpf9idx")));
        Assert.Equal([5, 6, 7], File.ReadAllBytes(Path.Combine(root, "world-cache", "world.bin")));
        Assert.Equal("prop_tree_01\n", File.ReadAllText(Path.Combine(root, "names", "harvested.txt")));
        Assert.Equal(@"D:\Game" + "\n", File.ReadAllText(Path.Combine(root, "recent.txt")));
    }

    [Fact]
    public void With_both_old_folders_the_newer_Edge9_one_moves_and_Rpf9_is_left_alone()
    {
        WriteOldData(Edge9, recent: "edge9");
        WriteOldData(Rpf9, recent: "rpf9");

        Assert.Equal(Current, AppDataFolder.Migrate(_parent));
        Assert.Equal("edge9\n", File.ReadAllText(Path.Combine(Current, "recent.txt")));
        Assert.False(Directory.Exists(Edge9));
        Assert.Equal("rpf9\n", File.ReadAllText(Path.Combine(Rpf9, "recent.txt")));
    }

    [Fact]
    public void An_existing_new_folder_wins_and_the_old_ones_are_left_alone()
    {
        WriteOldData(Edge9);
        WriteOldData(Rpf9);
        Directory.CreateDirectory(Current);
        File.WriteAllText(Path.Combine(Current, "recent.txt"), "newer\n");

        Assert.Equal(Current, AppDataFolder.Migrate(_parent));
        Assert.Equal("newer\n", File.ReadAllText(Path.Combine(Current, "recent.txt")));
        Assert.True(File.Exists(Path.Combine(Edge9, "names", "harvested.txt")));
        Assert.True(File.Exists(Path.Combine(Rpf9, "names", "harvested.txt")));
    }

    [Fact]
    public void An_empty_new_folder_does_not_block_the_move()
    {
        WriteOldData(Edge9);
        Directory.CreateDirectory(Current);

        Assert.Equal(Current, AppDataFolder.Migrate(_parent));
        Assert.True(File.Exists(Path.Combine(Current, "names", "harvested.txt")));
        Assert.False(Directory.Exists(Edge9));
    }

    [Fact]
    public void With_no_old_folder_nothing_is_created()
    {
        Assert.Equal(Current, AppDataFolder.Migrate(_parent));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_parent));
    }

    [Fact]
    public void A_folder_that_cannot_be_moved_is_used_where_it_is()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rename a folder with a file open in it.");
        WriteOldData(Edge9);

        using (File.Open(Path.Combine(Edge9, "recent.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(Edge9, AppDataFolder.Migrate(_parent));
        }

        // Once the file is closed, the next start moves it.
        Assert.Equal(Current, AppDataFolder.Migrate(_parent));
        Assert.True(File.Exists(Path.Combine(Current, "recent.txt")));
    }

    [Fact]
    public void Every_default_location_is_inside_the_app_folder()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.StartsWith(Path.Combine(local, "Angel9"), AppDataFolder.Root, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "scan-cache"), ScanCache.DefaultDirectory);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "world-cache"), WorldCache.DefaultDirectory);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "search-cache"), SearchCache.DefaultDirectory);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "wardrobe-cache"), Angel9.Formats.Characters.WardrobeCatalogueCache.DefaultDirectory);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "names"), NameStore.DefaultDirectory);
        Assert.Equal(Path.Combine(AppDataFolder.Root, "recent.txt"), RecentFiles.DefaultPath);
    }
}
