using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.Controls;
using Angel9.App.ViewModels.Search;
using Angel9.Core;
using Angel9.Formats.Animation;
using Angel9.Formats.Media;
using Angel9.Formats.Physics;
using Angel9.Formats.Search;
using Angel9.Formats.World;

namespace Angel9.App.ViewModels;

/// <summary>Something the overview can do: show a category, the pools, the map, search, a recent place.</summary>
public abstract record HomeAction;

/// <summary>One archive's category in the Archives tab.</summary>
public sealed record OpenCategoryAction(string ArchivePath, EntryCategory Category) : HomeAction;

/// <summary>Every texture pool together, in the Textures tab.</summary>
public sealed record OpenPoolsAction : HomeAction;

public sealed record OpenMapAction(bool ThreeD) : HomeAction;

public sealed record OpenSearchAction(string? Text) : HomeAction;

/// <summary>A recent place, through the navigator.</summary>
public sealed record GoAction(NavTarget Target) : HomeAction;

/// <summary>Reads the map's world now, staying on the overview.</summary>
public sealed record ReadMapAction : HomeAction;

/// <summary>A file or folder opened before.</summary>
public sealed record OpenRecentPathAction(string Path) : HomeAction;

/// <summary>
/// A row of the overview that is updated in place as the numbers come in, so the view changes a
/// text rather than remaking the row (which, many times a second while archives open, stalled it).
/// </summary>
public interface IHomeRow<in T>
{
    string Title { get; }

    void Update(T from);
}

/// <summary>A big way in: the map, search, the texture pools, models, clips, audio.</summary>
public sealed partial class HomeTile : ObservableObject, IHomeRow<HomeTile>
{
    public HomeTile(string title, string detail, string icon, HomeAction action, bool isEnabled = true)
    {
        Title = title;
        Icon = icon;
        Detail = detail;
        Action = action;
        IsEnabled = isEnabled;
    }

    public string Title { get; }

    public string Icon { get; }

    [ObservableProperty]
    public partial string Detail { get; set; }

    [ObservableProperty]
    public partial HomeAction Action { get; set; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    public void Update(HomeTile from)
    {
        Detail = from.Detail;
        Action = from.Action;
        IsEnabled = from.IsEnabled;
    }

    public override string ToString() => $"{Title}: {Detail}";
}

/// <summary>A line that goes somewhere: an archive's category, a recent place.</summary>
public sealed record HomeLink(string Title, string Detail, HomeAction Action);

/// <summary>One kind of content in the open game, how much of it, and where it is.</summary>
public sealed partial class HomeKindRow : ObservableObject, IHomeRow<HomeKindRow>
{
    public HomeKindRow(string title, string count, string detail, IBrush brush, IReadOnlyList<HomeLink> places)
    {
        Title = title;
        Brush = brush;
        Count = count;
        Detail = detail;
        Places = places;
    }

    public string Title { get; }

    public IBrush Brush { get; }

    [ObservableProperty]
    public partial string Count { get; set; }

    [ObservableProperty]
    public partial string Detail { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<HomeLink> Places { get; set; }

    public bool HasPlaces => Places.Count > 0;

    partial void OnPlacesChanged(IReadOnlyList<HomeLink> value) => OnPropertyChanged(nameof(HasPlaces));

    public void Update(HomeKindRow from)
    {
        Count = from.Count;
        Detail = from.Detail;
        if (!Places.SequenceEqual(from.Places))
        {
            Places = from.Places;
        }
    }

    public override string ToString() => $"{Title}: {Count}";
}

public enum HomeWorkState
{
    /// <summary>Waits for something else (the archives, the map being opened).</summary>
    Waiting,
    Running,
    Done,
    Failed,
}

/// <summary>A background pass: what it is, where it stands, how far it got and, while it runs, about how long is left.</summary>
public sealed partial class HomeWorkRow : ObservableObject, IHomeRow<HomeWorkRow>
{
    public HomeWorkRow(string title, string status, double progress, HomeWorkState state, HomeAction? action = null, string? actionText = null)
    {
        Title = title;
        Status = status;
        Progress = progress;
        State = state;
        Action = action;
        ActionText = actionText;
    }

    public string Title { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial string Status { get; set; }

    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsDone), nameof(IsWaiting), nameof(IsFailed), nameof(Mark))]
    public partial HomeWorkState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAction))]
    public partial HomeAction? Action { get; set; }

    [ObservableProperty]
    public partial string? ActionText { get; set; }

    public void Update(HomeWorkRow from)
    {
        Status = from.Status;
        Progress = from.Progress;
        State = from.State;
        Action = from.Action;
        ActionText = from.ActionText;
    }

    public bool IsRunning => State == HomeWorkState.Running;

    public bool IsDone => State == HomeWorkState.Done;

    public bool IsWaiting => State == HomeWorkState.Waiting;

    public bool IsFailed => State == HomeWorkState.Failed;

    public bool HasAction => Action is not null;

    /// <summary>A mark for the state: done, running, waiting, failed.</summary>
    public string Mark => State switch
    {
        HomeWorkState.Done => "✓",
        HomeWorkState.Running => "…",
        HomeWorkState.Failed => "!",
        _ => "·",
    };

    public string AccessibleName => $"{Title}: {Status}";

    public override string ToString() => AccessibleName;
}

/// <summary>
/// The overview of what is open, shown after opening a game folder (and by Home): what the game
/// holds, with counts from the indexes Angel9 already keeps, the big ways in, recent places, and
/// how far each background pass has got. Refreshed by the view while it shows; cheap, since every
/// number comes from an index already in memory.
/// </summary>
public sealed partial class HomeViewModel(MainViewModel main) : ObservableObject
{
    private readonly Dictionary<string, (DateTime Start, double Progress)> _runs = [];
    private readonly HashSet<string> _runsSeen = [];
    private string? _worldCacheFolder;
    private bool? _worldCached;
    private object? _physicsSource;
    private (int Bounds, int Tiles, bool Roads) _physicsCounts;
    private object? _clipSource;
    private (int Dictionaries, int Clips) _clipCounts;
    private object? _searchSource;
    private int _strings;

    [ObservableProperty]
    public partial string Title { get; private set; } = "Angel9";

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = string.Empty;

    /// <summary>"22 archives · 209 GB · 1,249,521 entries · 57 texture pools".</summary>
    [ObservableProperty]
    public partial string Totals { get; private set; } = string.Empty;

    /// <summary>The ways in. Rows are replaced one by one, only when they change, so the view redraws little.</summary>
    public System.Collections.ObjectModel.ObservableCollection<HomeTile> Tiles { get; } = [];

    /// <summary>What the game holds, by kind.</summary>
    public System.Collections.ObjectModel.ObservableCollection<HomeKindRow> Kinds { get; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HomeLink> Recent { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HomeLink> OpenedBefore { get; private set; } = [];

    /// <summary>The background passes.</summary>
    public System.Collections.ObjectModel.ObservableCollection<HomeWorkRow> Work { get; } = [];

    /// <summary>How many passes are still running, for the status bar.</summary>
    [ObservableProperty]
    public partial int Running { get; private set; }

    /// <summary>One line for the status bar: what runs, or that all is done.</summary>
    [ObservableProperty]
    public partial string WorkSummary { get; private set; } = string.Empty;

    /// <summary>The running passes' progress together, 0–100.</summary>
    [ObservableProperty]
    public partial double WorkProgress { get; private set; }

    public bool HasRecent => Recent.Count > 0;

    public bool HasOpenedBefore => OpenedBefore.Count > 0;

    public bool IsBusy => Running > 0;

    partial void OnRecentChanged(IReadOnlyList<HomeLink> value) => OnPropertyChanged(nameof(HasRecent));

    partial void OnOpenedBeforeChanged(IReadOnlyList<HomeLink> value) => OnPropertyChanged(nameof(HasOpenedBefore));

    partial void OnRunningChanged(int value) => OnPropertyChanged(nameof(IsBusy));

    /// <summary>Looks at what is open again; only lists that changed are replaced, so the view keeps its state.</summary>
    public void Refresh() => Refresh(DateTime.UtcNow);

    /// <param name="now">The time, for the estimates of what is left; tests pass their own.</param>
    internal void Refresh(DateTime now)
    {
        OpenedFileViewModel[] archives = [.. main.Files.Where(f => f.IsArchive)];
        string? folder = main.OpenedFolder ?? (archives.Length == 0 ? null : MainViewModel.CommonFolder(archives.Select(a => a.Path)));
        Title = folder is null ? "Nothing open" : (Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name ? name : folder);
        Subtitle = folder ?? "Open a game folder or some archives.";
        Totals = BuildTotals(archives);
        Sync(Tiles, BuildTiles(archives));
        Sync(Kinds, BuildKinds(archives));

        Replace(Recent, [.. main.Navigator.Recent.Take(8).Select(t => new HomeLink(t.Title, $"{t.Kind} · {t.Where}", new GoAction(t)))], v => Recent = v);
        Replace(OpenedBefore, [.. main.RecentPaths.Where(p => !string.Equals(p, folder, StringComparison.OrdinalIgnoreCase)).Take(5)
            .Select(p => new HomeLink(Path.GetFileName(p) is { Length: > 0 } n ? n : p, p, new OpenRecentPathAction(p)))], v => OpenedBefore = v);

        IReadOnlyList<HomeWorkRow> work = BuildWork(archives, now);
        Sync(Work, work);
        HomeWorkRow[] running = [.. work.Where(w => w.IsRunning)];
        Running = running.Length;
        WorkProgress = running.Length == 0 ? 100 : running.Average(w => w.Progress);
        HomeWorkRow? failed = work.FirstOrDefault(w => w.IsFailed);
        WorkSummary = running.Length switch
        {
            0 => failed is null ? string.Empty : $"{failed.Title}: {failed.Status}",
            1 => $"{running[0].Title}: {running[0].Status}",
            _ => $"{running.Length} background tasks: {string.Join(", ", running.Select(r => r.Title.ToLowerInvariant()))}",
        };
    }

    /// <summary>
    /// Makes <paramref name="rows"/> hold <paramref name="next"/>, by title: a row that stays is
    /// updated in place (only what changed raises a change), so the view remakes nothing.
    /// </summary>
    private static void Sync<T>(System.Collections.ObjectModel.ObservableCollection<T> rows, IReadOnlyList<T> next)
        where T : IHomeRow<T>
    {
        for (int i = 0; i < next.Count; i++)
        {
            string wanted = next[i].Title;
            int at = -1;
            for (int j = i; j < rows.Count; j++)
            {
                if (rows[j].Title == wanted)
                {
                    at = j;
                    break;
                }
            }

            if (at < 0)
            {
                rows.Insert(i, next[i]);
                continue;
            }

            if (at != i)
            {
                rows.Move(at, i);
            }

            rows[i].Update(next[i]);
        }

        while (rows.Count > next.Count)
        {
            rows.RemoveAt(rows.Count - 1);
        }
    }

    private static void Replace<T>(IReadOnlyList<T> current, IReadOnlyList<T> next, Action<IReadOnlyList<T>> set)
    {
        if (!current.SequenceEqual(next))
        {
            set(next);
        }
    }

    private string BuildTotals(OpenedFileViewModel[] archives)
    {
        var parts = new List<string>();
        if (archives.Length > 0)
        {
            long bytes = archives.Sum(a => a.FileSource?.Length ?? 0);
            parts.Add($"{archives.Length:N0} {(archives.Length == 1 ? "archive" : "archives")} · {Format.Size(bytes)}");
            long entries = archives.Sum(a => (long)(a.Index?.Entries.Count ?? 0));
            if (entries > 0)
            {
                parts.Add($"{entries:N0} entries");
            }
        }

        if (main.HasPools)
        {
            int textures = main.Usage.Pools.Count;
            long bytes = main.Pools.Categories.Sum(c => c.Pools.Sum(p => p.Size));
            parts.Add(textures > 0
                ? $"{PoolsText(main.Pools.PoolCount)} · {Format.Size(bytes)} · {textures:N0} {(textures == 1 ? "texture" : "textures")}"
                : $"{PoolsText(main.Pools.PoolCount)} · {Format.Size(bytes)}");
        }

        return string.Join(" · ", parts);
    }

    private static string PoolsText(int pools) => pools == 1 ? "1 texture pool" : $"{pools:N0} texture pools";

    /// <summary>How many entries of a category each archive has, most first.</summary>
    private static List<(OpenedFileViewModel File, int Count)> Holding(OpenedFileViewModel[] archives, EntryCategory category) =>
        [.. archives
            .Select(a => (File: a, Count: a.Categories.FirstOrDefault(c => c.Category == category)?.Count ?? 0))
            .Where(p => p.Count > 0)
            .OrderByDescending(p => p.Count)
            .ThenBy(p => p.File.Name, StringComparer.OrdinalIgnoreCase)];

    private static string Spread(List<(OpenedFileViewModel File, int Count)> holders) => holders.Count switch
    {
        0 => string.Empty,
        1 => $"in {holders[0].File.Name}",
        _ => $"most in {holders[0].File.Name}, in {holders.Count:N0} archives",
    };

    private IReadOnlyList<HomeTile> BuildTiles(OpenedFileViewModel[] archives)
    {
        var tiles = new List<HomeTile>();
        MapViewModel map = main.Map;
        string mapDetail = map.State switch
        {
            MapState.Ready when map.World is { } world => $"{world.Entities.Length:N0} entities, {world.InstanceCount:N0} props",
            MapState.Loading => "Reading the world…",
            MapState.Failed => "Could not be read; see the Map",
            MapState.NotLoaded when _worldCached == false => "2D and 3D; the first time takes about 75 s",
            MapState.NotLoaded => "2D map and 3D fly-through",
            _ => "Needs a game folder with levels.rpf",
        };
        tiles.Add(new HomeTile("Map", mapDetail, "map", new OpenMapAction(false), map.HasGame));

        int items = main.SearchIndex.Index.Count;
        tiles.Add(new HomeTile("Search everything", items > 0 ? $"Ctrl+K · {items:N0} items" : "Ctrl+K · indexing…", "search", new OpenSearchAction(null)));

        if (main.HasPools)
        {
            int textures = main.Usage.Pools.Count;
            tiles.Add(new HomeTile("Texture pools", textures > 0 ? $"{textures:N0} textures as thumbnails" : $"{main.Pools.PoolCount:N0} pools as thumbnails", "textures", new OpenPoolsAction()));
        }

        void Browse(string title, string icon, EntryCategory category, string noun)
        {
            List<(OpenedFileViewModel File, int Count)> holders = Holding(archives, category);
            if (holders.Count > 0)
            {
                (OpenedFileViewModel file, int count) = holders[0];
                tiles.Add(new HomeTile(title, $"{count:N0} {noun} in {file.Name}", icon, new OpenCategoryAction(file.Path, category)));
            }
        }

        Browse("Models", "models", EntryCategory.Models, "models");
        Browse("Characters", "characters", EntryCategory.Characters, "characters");
        Browse("Clips", "clips", EntryCategory.Animations, "clip dictionaries");
        Browse("Audio and video", "media", EntryCategory.AudioVideo, "streams and videos");
        Browse("Collision", "collision", EntryCategory.Collisions, "bounds");
        return tiles;
    }

    private IReadOnlyList<HomeKindRow> BuildKinds(OpenedFileViewModel[] archives)
    {
        var rows = new List<HomeKindRow>();
        HomeKindRow? Row(EntryCategory category, string title, Func<int, string> count, string detail, IEnumerable<HomeLink>? first = null)
        {
            List<(OpenedFileViewModel File, int Count)> holders = Holding(archives, category);
            int total = holders.Sum(h => h.Count);
            List<HomeLink> places = [.. first ?? []];
            if (total == 0 && places.Count == 0)
            {
                return null;
            }

            places.AddRange(holders.Take(4).Select(h => new HomeLink(h.File.Name, $"{h.Count:N0}", new OpenCategoryAction(h.File.Path, category))));
            string more = holders.Count > 4 ? $" {holders.Count - 4:N0} more archives hold some too." : string.Empty;
            return new HomeKindRow(title, count(total), detail + more, CategoryBrush.For(category), places);
        }

        void Add(HomeKindRow? row)
        {
            if (row is not null)
            {
                rows.Add(row);
            }
        }

        Add(Row(EntryCategory.Models, "Models", n => $"{n:N0}", "Drawables, fragments and drawable dictionaries, shown in the Model tab."));
        Add(Row(EntryCategory.Characters, "Characters", n => $"{n:N0}", "People and animals put together from their wardrobes, in the Model tab; its Parts tab picks the outfit."));

        int textures = main.Usage.Pools.Count;
        List<HomeLink> pools = main.HasPools ? [new HomeLink("All texture pools", textures > 0 ? $"{textures:N0}" : PoolsText(main.Pools.PoolCount), new OpenPoolsAction())] : [];
        Add(Row(
            EntryCategory.Textures,
            "Textures",
            n => textures > 0 ? $"{textures + n:N0}" : $"{n:N0}",
            main.HasPools
                ? $"{(textures > 0 ? $"{textures:N0} in {PoolsText(main.Pools.PoolCount)}" : PoolsText(main.Pools.PoolCount))}, and texture dictionaries in the archives."
                : "Texture dictionaries.",
            pools));

        (int dictionaries, int clips) = ClipCounts();
        Add(Row(EntryCategory.Animations, "Clips", n => clips > 0 ? $"{clips:N0}" : $"{n:N0}", clips > 0 ? $"In {Math.Max(dictionaries, 0):N0} clip dictionaries; picking one plays it on a model that fits." : "Clip dictionaries; their clips are listed once catalogued."));

        (int bounds, int tiles, bool roads) = PhysicsCounts();
        Add(Row(EntryCategory.Collisions, "Collision", n => $"{Math.Max(n, bounds):N0}", "Collision bounds, coloured by surface in the Model tab and on the map."));
        Add(Row(EntryCategory.Navigation, "Navmeshes", n => $"{Math.Max(n, tiles):N0}", roads ? "Navmesh tiles, and the road graph (Paths on the map)." : "Navmesh tiles, one per 128 m square."));

        if (main.Map.HasGame)
        {
            (long entities, long props, int models, int files) = PlacementCounts();
            string count = main.Map.World is { } world ? $"{world.Entities.Length + world.InstanceCount:N0}"
                : entities + props > 0 ? $"{entities + props:N0}" : "—";
            string detail = main.Map.World is { } w
                ? $"{w.Entities.Length:N0} entities and {w.InstanceCount:N0} props in {w.MapFiles.Length:N0} map files."
                : entities + props > 0
                    ? $"{entities:N0} entities and {props:N0} props of {models:N0} models, in {files:N0} map files."
                    : "Placements of the world, read when the Map first opens.";
            rows.Add(new HomeKindRow("Map placements", count, detail, MapBrush, [new HomeLink("2D map", string.Empty, new OpenMapAction(false)), new HomeLink("3D view", string.Empty, new OpenMapAction(true))]));
        }

        Add(Row(EntryCategory.Metadata, "Metadata", n => $"{n:N0}", "PSIN, 0DRP and RBF0, shown as XML in the Text tab."));
        int strings = StringCount();
        Add(Row(EntryCategory.Text, "Text and XML", n => $"{n:N0}", strings > 0 ? $"Text tables with {strings:N0} strings, and XML." : "Text tables and XML."));
        Add(Row(EntryCategory.AudioVideo, "Audio and video", n => $"{n:N0}", "AWC audio (Opus) and Bink 2 videos, in the Media tab."));
        Add(Row(EntryCategory.Resources, "Other resources", n => $"{n:N0}", "Resources Angel9 does not decode yet; the Hex tab shows them."));
        Add(Row(EntryCategory.Other, "Other data", n => $"{n:N0}", "Streams that are not resources."));
        return rows;
    }

    private static readonly IBrush MapBrush = new SolidColorBrush(Color.FromRgb(0xFA, 0xC7, 0x5C));

    private (int Dictionaries, int Clips) ClipCounts()
    {
        IReadOnlyList<AnimationCatalogue> catalogues = main.Animations.Catalogues;
        if (!ReferenceEquals(catalogues, _clipSource))
        {
            _clipSource = catalogues;
            _clipCounts = (catalogues.Sum(c => c.Dictionaries.Count), catalogues.Sum(c => c.Clips.Count));
        }

        return _clipCounts;
    }

    private (int Bounds, int Tiles, bool Roads) PhysicsCounts()
    {
        IReadOnlyList<PhysicsCatalogue> catalogues = main.Physics.Catalogues;
        if (!ReferenceEquals(catalogues, _physicsSource))
        {
            _physicsSource = catalogues;
            _physicsCounts = (catalogues.Sum(c => c.Count(PhysicsKind.Bounds)), catalogues.Sum(c => c.Count(PhysicsKind.NavMesh)), catalogues.Any(c => c.HasRoads));
        }

        return _physicsCounts;
    }

    private object? _worldSource;
    private (long Entities, long Props, int Models, int Files) _placements;

    /// <summary>The world's placements as search summarised them, without reading the world itself.</summary>
    private (long Entities, long Props, int Models, int Files) PlacementCounts()
    {
        WorldSummary? summary = main.SearchIndex.World;
        if (!ReferenceEquals(summary, _worldSource))
        {
            _worldSource = summary;
            _placements = summary is null ? default
                : (summary.Models.Sum(m => (long)m.Entities), summary.Models.Sum(m => m.Props), summary.Models.Count, summary.MapFiles.Count);
        }

        return _placements;
    }

    private int StringCount()
    {
        SearchIndex index = main.SearchIndex.Index;
        if (!ReferenceEquals(index, _searchSource))
        {
            _searchSource = index;
            _strings = index.CountByKind().GetValueOrDefault(SearchKind.Text);
        }

        return _strings;
    }

    private IReadOnlyList<HomeWorkRow> BuildWork(OpenedFileViewModel[] archives, DateTime now)
    {
        var rows = new List<HomeWorkRow>();
        _runsSeen.Clear();
        if (archives.Length > 0)
        {
            int ready = archives.Count(a => a.Index is not null);
            // Opening or scanning, or scanning again (Rescan keeps the old index meanwhile).
            OpenedFileViewModel? busy = archives.FirstOrDefault(a => a.IsBusy);
            string opened = $"{ready:N0} of {archives.Length:N0} open";

            // The bar, its percentage and the time left are all the archive being scanned: archives
            // differ in size by a million times and most come from the cache, so a share of them says nothing.
            rows.Add(busy is { StatusText.Length: > 0 }
                ? Run("Archives", $"{opened} · {busy.StatusText}", busy.BusyProgress, now, key: busy.Path)
                : ready == archives.Length
                    ? Done("Archives", $"{archives.Length:N0} open, {archives.Sum(a => (long)a.Index!.Entries.Count):N0} entries")
                    : Run("Archives", opened, 100.0 * ready / archives.Length, now));
        }

        bool scanned = archives.Any(a => a.Index is not null);
        TextureUsageViewModel usage = main.Usage;
        rows.Add(usage.IsBuilding
            ? Run("Texture usage", usage.StatusText, usage.Progress, now)
            : usage.Index.ModelCount > 0
                ? Done("Texture usage", $"{usage.Index.ModelCount:N0} models read; {usage.Index.NameCount:N0} texture names found")
                : Wait("Texture usage", scanned ? "No models in the open archives." : "Starts once an archive is open."));

        AnimationCatalogueViewModel animations = main.Animations;
        (int dictionaries, int clips) = ClipCounts();
        rows.Add(animations.IsBuilding
            ? Run("Clips", animations.StatusText, animations.Progress, now)
            : clips > 0
                ? Done("Clips", $"{clips:N0} clips in {dictionaries:N0} clip dictionaries")
                : Wait("Clips", scanned ? "No clip dictionaries in the open archives." : "Starts once an archive is open."));

        PhysicsCatalogueViewModel physics = main.Physics;
        (int bounds, int tiles, bool roads) = PhysicsCounts();
        rows.Add(physics.IsBuilding
            ? Run("Collision and navmeshes", physics.StatusText, physics.Progress, now)
            : bounds + tiles > 0 || roads
                ? Done("Collision and navmeshes", $"{bounds:N0} collision bounds, {tiles:N0} navmesh tiles{(roads ? ", the road graph" : string.Empty)}")
                : Wait("Collision and navmeshes", scanned ? "None in the open archives." : "Starts once an archive is open."));

        // Sound names (stations, songs, containers) are read for an audio archive only.
        AudioLibraryViewModel audio = main.Audio;
        if (audio.IsBuilding)
        {
            rows.Add(new HomeWorkRow("Sound names", string.IsNullOrWhiteSpace(audio.StatusText) ? "Naming sounds…" : audio.StatusText, 0, HomeWorkState.Running));
        }
        else if (main.NamedSounds is { } named)
        {
            AudioNameStats sounds = named.Stats;
            rows.Add(Done("Sound names", $"{sounds.RowsNamed:N0} of {sounds.Rows:N0} music and streamed sounds, {sounds.ContainersNamed:N0} of {sounds.Containers:N0} containers in {named.Archive}"));
        }

        SearchIndexViewModel search = main.SearchIndex;
        rows.Add(search.IsBuilding
            ? Run("Search index", search.StatusText, search.Progress, now)
            : search.Index.Count > 0
                ? Done("Search index", $"{search.Index.Count:N0} items; Ctrl+K searches them")
                : Wait("Search index", "Starts once an archive is open."));

        MapViewModel map = main.Map;
        if (map.HasGame)
        {
            CheckWorldCache(map.GameFolder!);
            rows.Add(map.State switch
            {
                MapState.Loading => Run("Map world", map.StatusText, map.Progress, now),
                MapState.Ready => Done("Map world", map.StatusText),
                MapState.Failed => new HomeWorkRow("Map world", map.StatusText, 0, HomeWorkState.Failed, new ReadMapAction(), "Try again"),
                _ when _worldCached == false => new HomeWorkRow("Map world", "Not built yet. The Map builds it the first time it opens: about 75 s on all cores, then about a second from the world cache.", 0, HomeWorkState.Waiting, new ReadMapAction(), "Build now"),
                _ when _worldCached == true => new HomeWorkRow("Map world", "In the world cache; the Map reads it in about a second when it opens.", 0, HomeWorkState.Waiting, new ReadMapAction(), "Read now"),
                _ => new HomeWorkRow("Map world", "Read when the Map first opens: about a second from the world cache, about 75 s the first time.", 0, HomeWorkState.Waiting, new ReadMapAction(), "Read now"),
            });
        }

        // Estimates of passes that stopped are let go.
        foreach (string title in _runs.Keys.Where(k => !_runsSeen.Contains(k)).ToList())
        {
            _runs.Remove(title);
        }

        return rows;
    }

    private static HomeWorkRow Done(string title, string status) => new(title, status, 100, HomeWorkState.Done);

    private static HomeWorkRow Wait(string title, string status) => new(title, status, 0, HomeWorkState.Waiting);

    /// <summary>A running pass, with about how long is left once it has run a few seconds.</summary>
    /// <param name="key">What the progress is of (an archive), so the estimate starts again for the next one; the title by default.</param>
    private HomeWorkRow Run(string title, string status, double progress, DateTime now, string? key = null)
    {
        progress = double.IsFinite(progress) ? Math.Clamp(progress, 0, 100) : 0;
        key = $"{title}|{key}";
        _runsSeen.Add(key);
        if (!_runs.TryGetValue(key, out (DateTime Start, double Progress) run) || progress < run.Progress)
        {
            _runs[key] = run = (now, progress);
        }

        string text = string.IsNullOrWhiteSpace(status) ? "Working…" : status.TrimEnd();
        if (Remaining(run, progress, now) is { } left)
        {
            text = $"{text.TrimEnd('…', '.')} · {left}";
        }

        return new HomeWorkRow(title, text, progress, HomeWorkState.Running);
    }

    /// <summary>"about 40 s left", from the rate so far; null until there is enough to go on.</summary>
    public static string? Remaining((DateTime Start, double Progress) run, double progress, DateTime now)
    {
        double elapsed = (now - run.Start).TotalSeconds;
        double done = progress - run.Progress;
        if (elapsed < 4 || done < 2 || progress >= 100)
        {
            return null;
        }

        double seconds = elapsed * (100 - progress) / done;
        return seconds switch
        {
            < 10 => "a few seconds left",
            < 90 => $"about {Math.Ceiling(seconds / 5) * 5:0} s left",
            < 3600 => $"about {Math.Ceiling(seconds / 60):0} min left",
            _ => "over an hour left",
        };
    }

    /// <summary>Whether the world was built before, so the overview can say how long the map takes; looked up once per folder, off the UI thread.</summary>
    private void CheckWorldCache(string folder)
    {
        if (string.Equals(folder, _worldCacheFolder, StringComparison.OrdinalIgnoreCase) || !main.CachesOn)
        {
            return;
        }

        _worldCacheFolder = folder;
        _worldCached = null;
        SynchronizationContext? ui = SynchronizationContext.Current;
        _ = Task.Run(() =>
        {
            bool cached;
            try
            {
                cached = File.Exists(new WorldCache(WorldCache.DefaultDirectory).FileFor(WorldIndexBuilder.FindArchives(folder)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                cached = false;
            }

            void Set()
            {
                if (string.Equals(folder, _worldCacheFolder, StringComparison.OrdinalIgnoreCase))
                {
                    _worldCached = cached;
                }
            }

            if (ui is null)
            {
                Set();
            }
            else
            {
                ui.Post(_ => Set(), null);
            }
        });
    }

    /// <summary>Does what a tile or link is for.</summary>
    public async Task OpenAsync(HomeAction action)
    {
        if (action is OpenCategoryAction or OpenPoolsAction or OpenMapAction)
        {
            // Not a jump to a place, but Back should still come back here.
            main.Navigator.RememberHere();
        }

        switch (action)
        {
            case OpenCategoryAction category:
                await main.ShowCategoryAsync(category.ArchivePath, category.Category);
                break;
            case OpenPoolsAction:
                main.IsMapMode = false;
                main.SelectedNode = main.Pools;
                break;
            case OpenMapAction open:
                main.IsMapMode = true;
                if (open.ThreeD)
                {
                    await main.Map.EnsureLoadedAsync();
                    main.Map.Is3D = main.Map.IsReady;
                }

                break;
            case OpenSearchAction search:
                main.Palette.Open(search.Text);
                break;
            case GoAction go:
                await main.Navigator.GoAsync(go.Target);
                break;
            case ReadMapAction:
                _ = main.Map.EnsureLoadedAsync();
                Refresh();
                break;
            case OpenRecentPathAction recent:
                main.OpenRecent(recent.Path);
                break;
        }
    }
}
