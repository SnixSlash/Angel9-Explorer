using System.Collections.Concurrent;
using Angel9.App.ViewModels;
using Angel9.App.ViewModels.Search;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Characters;
using Angel9.Formats.Media;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;
using Angel9.Formats.Search;

namespace Angel9.Tests;

/// <summary>Search over characters and sounds, and a scan's progress through its naming stage.</summary>
public sealed class PlatformPolishTests
{
    private sealed class CollectingProgress : IProgress<CarveProgress>
    {
        public ConcurrentQueue<CarveProgress> Reports { get; } = new();

        public void Report(CarveProgress value) => Reports.Enqueue(value);
    }

    [Fact]
    public void A_scan_reports_its_naming_stage_after_walking_the_file()
    {
        SyntheticArchive archive = TestData.BuildArchive(
            TestData.Compressible(150_000, 1),
            TestData.ResourceLike(3_000, 2),
            TestData.Random(700, 3),
            []);
        var progress = new CollectingProgress();

        CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), progress: progress, namer: new Angel9.Formats.Naming.ContentNamer());

        CarveProgress[] reports = [.. progress.Reports];
        CarveProgress[] scanning = [.. reports.Where(r => r.Stage == CarveStage.Scanning)];
        CarveProgress[] naming = [.. reports.Where(r => r.Stage == CarveStage.Naming)];
        Assert.NotEmpty(scanning);
        Assert.NotEmpty(naming);
        Assert.True(Array.IndexOf(reports, naming[0]) > Array.IndexOf(reports, scanning[^1]), "naming comes after walking the file");
        Assert.Equal(CarveStage.Naming, reports[^1].Stage);
        Assert.Equal(1.0, reports[^1].Fraction);
        Assert.Equal(reports[^1].Total, reports[^1].Done);
        Assert.Equal($"Naming {reports[^1].Total:N0} of {reports[^1].Total:N0} entries", reports[^1].ToString());
        Assert.Equal(0.5, new CarveProgress(50, 100, 3).Fraction);
        Assert.StartsWith("Scanning 50%", new CarveProgress(50, 100, 3).ToString(), StringComparison.Ordinal);

        // Without a namer the last report is still the end of the file, as before.
        var plain = new CollectingProgress();
        CarvingScanner.Scan(new MemoryByteSource(archive.Bytes), progress: plain);
        Assert.Equal(new CarveProgress(archive.Bytes.Length, archive.Bytes.Length, archive.Members.Count), plain.Reports.Last());
    }

    [Fact]
    public void The_theme_and_interface_size_are_kept_and_kept_in_range()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-appearance-").FullName;
        try
        {
            string path = Path.Combine(folder, "ui.json");
            UiSettings layout = UiSettings.Load(path);
            Assert.Equal(("System", 1.0), (layout.Theme, layout.Zoom));

            layout.Theme = "Dark";
            layout.Zoom = 1.3; // to the nearest quarter
            Assert.True(layout.Save());
            UiSettings again = UiSettings.Load(path);
            Assert.Equal(("Dark", 1.25), (again.Theme, again.Zoom));

            again.Theme = "purple"; // anything else follows the system
            again.Zoom = 9;
            Assert.Equal(("System", 1.75), (again.Theme, again.Zoom));
            again.Zoom = double.NaN;
            Assert.Equal(1.0, again.Zoom);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Settings_change_the_theme_and_size_at_once()
    {
        string folder = Directory.CreateTempSubdirectory("angel9-appearance-").FullName;
        var main = new MainViewModel(cache: null);
        try
        {
            UiSettings layout = UiSettings.Load(Path.Combine(folder, "ui.json"));
            int applied = 0;
            var settings = new SettingsViewModel(main, layout, folder) { AppearanceChanged = () => applied++ };
            Assert.Equal(["Follow Windows", "Light", "Dark"], SettingsViewModel.Themes);
            Assert.Equal(4, SettingsViewModel.Zooms.Count);

            settings.ThemeIndex = 1;
            settings.ZoomIndex = 2;
            Assert.Equal(("Light", 1.5, 2), (layout.Theme, layout.Zoom, applied));
            Assert.Equal(("Light", 1.5), (UiSettings.Load(layout.FilePath).Theme, UiSettings.Load(layout.FilePath).Zoom));

            settings.ResetLayout(); // the size goes back too; the theme stays
            Assert.Equal(("Light", 1.0, 0), (layout.Theme, layout.Zoom, settings.ZoomIndex));
        }
        finally
        {
            main.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static WardrobeCatalogue OneCharacter()
    {
        (byte[] system, byte[] graphics) = CharacterTestData.Resource(
            [new("feet_template", null, "feet", [new("BASE", "feet_mr1_000_nude_cull", 0x10, 0x11)])],
            [new("look", [("feet_template", null)])]);
        var view = new MetaView();
        Assert.True(view.Open(new ResourceData(system, graphics)));
        Wardrobe wardrobe = Wardrobe.Read(view, 0x1000)!;
        return new WardrobeCatalogue([wardrobe], new Dictionary<ulong, string> { [Murmur3.AssetKey("feet_mr1_000_nude_cull")] = "feet_mr1_000_nude_cull" });
    }

    [Fact]
    public void Search_finds_characters_and_opens_them_in_the_model_tab()
    {
        WardrobeCatalogue catalogue = OneCharacter();
        CharacterInfo character = Assert.Single(catalogue.Characters);
        SearchSegment segment = SearchSources.Characters(Path.Combine("game", "packs.rpf"), catalogue);
        var index = new SearchIndex([segment]);

        SearchGroupResult group = Assert.Single(index.Search(SearchQuery.Parse(character.Name)).Groups);
        Assert.Equal((SearchGroup.Characters, "Characters"), (group.Group, group.Group.Title()));
        (NavTarget target, string name, string context) = SearchTargets.Describe(group.Hits[0]);
        EntryTarget entry = Assert.IsType<EntryTarget>(target);
        Assert.Equal((character.Name, character.EntryOffset, EntryCategory.Characters, PreviewTab.Model), (name, entry.Offset, entry.Category, entry.Tab));
        Assert.Equal($"character, {character.Kind} · packs.rpf", context);
        Assert.Equal(("CHAR", "CHAR"), (SearchTargets.Badge(SearchKind.Character), SearchTargets.Badge(target)));

        // What it is counts as a word too ("man" finds the men).
        Assert.Single(index.Search(SearchQuery.Parse(character.Kind.Split(' ')[0])).Groups);
    }

    [Fact]
    public void Search_finds_single_sounds_in_their_containers()
    {
        var shared = new RadioTrack(0x0041_DE25, 0x1981_3C000, "music", new AudioName("Handcuffs", "Aminé"), 185, []);
        var names = new AudioNames
        {
            Stations =
            [
                new RadioStation(1, "Flash FM", [shared, new RadioTrack(0x0555_6666, 0x2000, "ident", new AudioName(string.Empty, null, "Flash FM", "ident"), 4, [])]),
                new RadioStation(2, "Night FM", [shared]), // the same stream on another station is listed once
            ],
        };
        SearchSegment segment = SearchSources.Sounds(Path.Combine("game", "audio.rpf"), names);
        Assert.Equal(2, segment.Count);
        var index = new SearchIndex([segment]);

        SearchGroupResult group = Assert.Single(index.Search(SearchQuery.Parse("handcuffs flash")).Groups);
        Assert.Equal(SearchGroup.Sounds, group.Group);
        (NavTarget target, string name, string context) = SearchTargets.Describe(Assert.Single(group.Hits));
        SoundTarget sound = Assert.IsType<SoundTarget>(target);
        Assert.Equal(("Aminé – Handcuffs", 0x1981_3C000L, 0x0041_DE25u), (name, sound.ContainerOffset, sound.Stream));
        Assert.Equal("sound, 3:05 · Flash FM music Aminé · audio.rpf", context);
        Assert.Equal(("Sound", "SND"), (sound.Kind, SearchTargets.Badge(sound)));

        // An untitled track is called by its station and kind; the stream's id finds it as a hash.
        Assert.Single(index.Search(SearchQuery.Parse("flash ident")).Groups);
        Assert.Single(index.Search(SearchQuery.Parse("0x05556666")).Groups);

        // Saved with recent places and read back.
        string json = System.Text.Json.JsonSerializer.Serialize<NavTarget>(sound);
        Assert.Equal(sound, System.Text.Json.JsonSerializer.Deserialize<NavTarget>(json));
    }
}
