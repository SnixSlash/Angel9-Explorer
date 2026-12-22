using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Textures;
using Angel9.Formats.World;
using Angel9.Render.Rendering;
using Angel9.Render.World;

namespace Angel9.App.ViewModels;

/// <summary>Where the map stands.</summary>
public enum MapState
{
    /// <summary>No game folder is open.</summary>
    NoGame,

    /// <summary>A game folder is open; its world is read when the map is first shown.</summary>
    NotLoaded,

    Loading,
    Ready,
    Failed,
}

/// <summary>A model found by search, with how often it is placed.</summary>
public sealed record MapModelRow(WorldModelHit Hit)
{
    public string Name => Hit.Name;

    public string CountText => Hit.Props == 0 ? $"{Hit.Entities:N0}" : Hit.Entities == 0 ? $"{Hit.Props:N0} props" : $"{Hit.Entities:N0} + {Hit.Props:N0} props";
}

/// <summary>One placement in a list (search hits, LOD parent and children).</summary>
public sealed record MapPlacementRow(WorldPlacement Placement, string Label, string Where);

/// <summary>A saved camera: its name can be edited in the list.</summary>
public sealed partial class MapBookmarkRow(WorldViewpoint view) : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = view.Name;

    public WorldViewpoint View => view with { Name = Name };

    public string Where => $"{view.Position.X:0}, {view.Position.Y:0}, {view.Position.Z:0}";
}

/// <summary>Keeps bookmarks in a JSON file in the app's data folder.</summary>
public sealed class MapBookmarkStore(string path)
{
    public static string DefaultPath => Path.Combine(AppDataFolder.Root, "map-bookmarks.json");

    public string FilePath { get; } = path;

    public IReadOnlyList<WorldViewpoint> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            using FileStream stream = File.OpenRead(FilePath);
            return JsonSerializer.Deserialize<List<Saved>>(stream)?.Select(s => new WorldViewpoint(s.Name, new Vector3(s.X, s.Y, s.Z), s.Yaw, s.Pitch, s.Speed)).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public bool Save(IEnumerable<WorldViewpoint> views)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string partial = FilePath + ".partial";
            File.WriteAllText(partial, JsonSerializer.Serialize(views.Select(v => new Saved(v.Name, v.Position.X, v.Position.Y, v.Position.Z, v.Yaw, v.Pitch, v.Speed)).ToList(), new JsonSerializerOptions { WriteIndented = true }));
            File.Move(partial, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record Saved(string Name, float X, float Y, float Z, float Yaw, float Pitch, float Speed);
}

/// <summary>
/// The map explorer: a game folder's world (read from the world cache, or built once with
/// progress), the 2D map's style and layers, search for models and their placements, the
/// selected placement and what it is, the 3D view's streaming, start views and bookmarks.
/// The view hosts the 2D canvas and the GPU view and listens to the requests raised here.
/// </summary>
/// <param name="names">Name lists, for models and map files the world itself has no name for.</param>
/// <param name="textures">Where materials' textures are found (the app's pools and dictionaries).</param>
/// <param name="archives">Opens the world's archives for its models; by default each is opened again with its cached index.</param>
public sealed partial class MapViewModel(
    WorldCache? cache,
    ScanCache? scanCache,
    Func<NameDictionary> names,
    Func<ITextureLookup?> textures,
    Func<WorldIndex, IWorldArchiveSource>? archives = null,
    MapBookmarkStore? bookmarks = null) : ObservableObject, IDisposable
{
    /// <summary>Batches whose props are kept in memory for the 2D map and the inspector.</summary>
    private const int KeptBatches = 60000;

    private readonly ConcurrentDictionary<int, PropInstance[]> _batches = new();
    private Task? _loading;
    private CancellationTokenSource? _cancel;
    private IWorldArchiveSource? _openArchives;
    private bool _bookmarksLoaded;

    /// <summary>Uses the default caches and bookmark file, with no name lists or textures.</summary>
    public MapViewModel()
        : this(new WorldCache(WorldCache.DefaultDirectory), new ScanCache(ScanCache.DefaultDirectory), () => NameDictionary.Empty, () => null, null, new MapBookmarkStore(MapBookmarkStore.DefaultPath))
    {
    }


    /// <summary>Gets the texture sources ready (indexing pools waiting to be read); run once the world is loaded.</summary>
    public Func<Task>? PrepareTextures { get; init; }

    /// <summary>Finishes when textures can be found; the 3D view waits for it before reading models.</summary>
    public Task TexturesReady { get; private set; } = Task.CompletedTask;

    /// <summary>The game folder whose world the map shows.</summary>
    [ObservableProperty]
    public partial string? GameFolder { get; private set; }

    [ObservableProperty]
    public partial MapState State { get; private set; } = MapState.NoGame;

    /// <summary>What the map is doing or why it cannot show anything.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Open a game folder (File, then Open a game folder, or Ctrl+Shift+O) to explore its map.";

    /// <summary>0–100 while the world is built.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    public WorldIndex? World { get; private set; }

    [ObservableProperty]
    public partial MapRaster? Raster { get; private set; }

    public WorldSearch? Search { get; private set; }

    public bool IsReady => State == MapState.Ready;

    public bool IsLoading => State == MapState.Loading;

    public bool HasGame => GameFolder is not null;

    /// <summary>Shows the 3D view rather than the 2D map.</summary>
    [ObservableProperty]
    public partial bool Is3D { get; set; }

    /// <summary>The 2D map's colouring.</summary>
    [ObservableProperty]
    public partial MapStyle Style { get; set; } = MapStyle.Lod;

    public int StyleIndex
    {
        get => (int)Style;
        set => Style = (MapStyle)Math.Clamp(value, 0, 2);
    }

    [ObservableProperty]
    public partial bool ShowDetailed { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowLod { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowSlod { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowProps { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowInteriors { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowMapFiles { get; set; }

    /// <summary>The layers the 2D map draws.</summary>
    public MapLayers Layers =>
        (ShowDetailed ? MapLayers.Detailed : 0) | (ShowLod ? MapLayers.Lod : 0) | (ShowSlod ? MapLayers.Slod : 0)
        | (ShowProps ? MapLayers.Props : 0) | (ShowInteriors ? MapLayers.Interiors : 0) | (ShowMapFiles ? MapLayers.MapFiles : 0)
        | (ShowWater ? MapLayers.Water : 0) | (ShowRelief ? MapLayers.Relief : 0);

    /// <summary>Under the 2D pointer: coordinates, and the scale.</summary>
    [ObservableProperty]
    public partial string PointerText { get; set; } = string.Empty;

    // ---- Selection ----

    [ObservableProperty]
    public partial WorldPlacement? Selected { get; set; }

    [ObservableProperty]
    public partial PlacementInfo? Info { get; private set; }

    public bool HasSelection => Info is not null;

    public bool CanOpenModel => Info?.Model is not null;

    [ObservableProperty]
    public partial IReadOnlyList<Vector2>? SelectionOutline { get; private set; }

    [ObservableProperty]
    public partial Vector2? SelectionPoint { get; private set; }

    /// <summary>The selection's LOD parent, as a row to click.</summary>
    [ObservableProperty]
    public partial MapPlacementRow? ParentRow { get; private set; }

    public ObservableCollection<MapPlacementRow> ChildRows { get; } = [];

    public bool HasChildren => ChildRows.Count > 0;

    public bool HasModelPlacements => ModelPlacements.Count > 0;

    public bool HasBookmarks => Bookmarks.Count > 0;

    public string ChildrenTitle => Info is { Children.Count: > 0 } info
        ? (info.Placement.IsProp ? $"Stands in for {info.Children.Count:N0}" : $"LOD children ({info.Children.Count:N0})")
        : string.Empty;

    // ---- Search ----

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    public ObservableCollection<MapModelRow> SearchResults { get; } = [];

    [ObservableProperty]
    public partial MapModelRow? SelectedModel { get; set; }

    /// <summary>Where the model chosen in the results is placed.</summary>
    public ObservableCollection<MapPlacementRow> ModelPlacements { get; } = [];

    [ObservableProperty]
    public partial MapPlacementRow? SelectedPlacementRow { get; set; }

    /// <summary>The chosen model's placements, marked on the 2D map.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Vector2>? HitPoints { get; private set; }

    [ObservableProperty]
    public partial string SearchSummary { get; private set; } = string.Empty;

    // ---- 3D ----

    public WorldStreamer? Streamer { get; private set; }

    /// <summary>The 3D view's settings: sun light, haze, a texture size and GPU memory that suit the world.</summary>
    [ObservableProperty]
    public partial RenderSettings Settings3D { get; private set; } = WorldRenderSettings(vsync: true, DefaultHours);

    [ObservableProperty]
    public partial bool VSync { get; set; } = true;

    /// <summary>The time of day the 3D view is lit for, in hours (0 to 24): where the sun is, the sky, night.</summary>
    [ObservableProperty]
    public partial double TimeOfDay { get; set; } = DefaultHours;

    /// <summary>The time of day as a clock reads it, "13:00".</summary>
    public string TimeText => FormatTime(TimeOfDay);

    public const double DefaultHours = 13;

    /// <summary>A time of day in hours as a 24-hour clock reads it, to the quarter hour.</summary>
    public static string FormatTime(double hours)
    {
        int minutes = (int)Math.Round(((hours % 24) + 24) % 24 * 4) * 15 % (24 * 60);
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    /// <summary>Flying speed in metres per second (the wheel changes it while flying).</summary>
    [ObservableProperty]
    public partial double FlySpeed { get; set; } = 30;

    /// <summary>The speed slider's position: the logarithm of the speed.</summary>
    public double FlySpeedLog
    {
        get => Math.Log10(Math.Max(0.1, FlySpeed));
        set => FlySpeed = Math.Pow(10, value);
    }

    /// <summary>Scales every LOD distance in 3D.</summary>
    [ObservableProperty]
    public partial double DetailBias { get; set; } = 1;

    /// <summary>The 3D view's readout: frame rate, draws, triangles, memory, streaming.</summary>
    [ObservableProperty]
    public partial string Readout { get; set; } = string.Empty;

    /// <summary>Where the 3D camera is, for the 2D map's marker (set once 3D has been used).</summary>
    [ObservableProperty]
    public partial Controls.MapCameraMarker? CameraMarker { get; set; }

    // ---- Views ----

    [ObservableProperty]
    public partial IReadOnlyList<WorldViewpoint> StartViews { get; private set; } = [];

    public ObservableCollection<MapBookmarkRow> Bookmarks { get; } = [];

    /// <summary>The view should show the 3D view from this camera.</summary>
    public event EventHandler<WorldViewpoint>? FlyToRequested;

    /// <summary>The 2D map should centre on a world point, at a scale (metres per pixel) if given.</summary>
    public event EventHandler<(Vector2 Point, double? Scale)>? CenterRequested;

    /// <summary>The app should show a model in the Model tab.</summary>
    public event EventHandler<TextureUser>? OpenModelRequested;

    /// <summary>The app should show a map file's metadata.</summary>
    public event EventHandler<(string ArchivePath, long Offset, string Name)>? OpenMapFileRequested;

    /// <summary>Batch props, read once and kept (thread-safe).</summary>
    public PropInstance[] ReadBatch(int batch)
    {
        if (World is not { } world)
        {
            return [];
        }

        if (_batches.Count > KeptBatches)
        {
            _batches.Clear();
        }

        return _batches.GetOrAdd(batch, world.ReadInstances);
    }

    /// <summary>Uses this folder's archives as the world, if it holds the game's levels archive; returns whether it did.</summary>
    public bool SetGameFolder(string folder)
    {
        string full = Path.GetFullPath(folder);
        if (string.Equals(full, GameFolder, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool isGame;
        try
        {
            isGame = Directory.EnumerateFiles(full, "levels.rpf", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true, MaxRecursionDepth = 3 }).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            isGame = false;
        }

        if (!isGame)
        {
            return false;
        }

        Unload();
        GameFolder = full;
        State = MapState.NotLoaded;
        StatusText = "The map is read when you first open it.";
        OnPropertyChanged(nameof(HasGame));
        return true;
    }

    /// <summary>Reads the world (from the cache, or builds it once), the 2D map and the search index. Safe to call again.</summary>
    public Task EnsureLoadedAsync()
    {
        if (GameFolder is not { } folder || State is MapState.Ready)
        {
            return Task.CompletedTask;
        }

        if (_loading is { IsCompleted: false } running)
        {
            return running;
        }

        _cancel = new CancellationTokenSource();
        return _loading = LoadAsync(folder, _cancel.Token);
    }

    private async Task LoadAsync(string folder, CancellationToken cancellationToken)
    {
        State = MapState.Loading;
        StatusText = "Reading the map…";
        Progress = 0;
        SynchronizationContext? ui = SynchronizationContext.Current;
        void Post(Action action)
        {
            if (ui is null)
            {
                action();
            }
            else
            {
                ui.Post(_ => action(), null);
            }
        }

        try
        {
            var progress = new SyncProgress<WorldBuildProgress>(p => Post(() =>
            {
                StatusText = $"Building the map index (once, about a minute): {p.Stage}";
                Progress = p.Total > 0 ? 100.0 * p.Done / p.Total : Progress;
            }));
            NameDictionary listNames = names();
            (WorldIndex world, bool fromCache, double seconds, MapRaster raster, WorldSearch search, IReadOnlyList<WorldViewpoint> starts) = await Task.Run(() =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                IReadOnlyList<string> archivePaths = WorldIndexBuilder.FindArchives(folder);
                WorldIndex built = WorldCache.LoadOrBuild(archivePaths, cache, scanCache, out bool cached, progress: progress, cancellationToken: cancellationToken);
                var mapRaster = new MapRaster(built);
                return (built, cached, clock.Elapsed.TotalSeconds, mapRaster, new WorldSearch(built, listNames), WorldViews.StartViews(built, mapRaster.Extent));
            }, cancellationToken);

            if (!string.Equals(folder, GameFolder, StringComparison.OrdinalIgnoreCase))
            {
                world.Dispose();
                return;
            }

            World = world;
            Search = search;
            Raster = raster;
            StartViews = starts;
            TexturesReady = PrepareTextures?.Invoke() ?? Task.CompletedTask;
            LoadBookmarks();
            State = MapState.Ready;
            _ = LoadWaterAsync(world, cancellationToken);
            _ = LoadReliefAsync(world, cancellationToken);
            _ = LoadTimecycleAsync(world, cancellationToken);
            StatusText = $"{world.Entities.Length:N0} entities and {world.InstanceCount:N0} props in {world.MapFiles.Length:N0} map files, {search.Count:N0} models; {(fromCache ? "loaded" : "built")} in {seconds:0.0} s.";
            RunSearch();
        }
        catch (OperationCanceledException)
        {
            State = GameFolder is null ? MapState.NoGame : MapState.NotLoaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            State = MapState.Failed;
            StatusText = $"The map could not be read: {ex.Message}";
        }
    }

    /// <summary>The open water (sea and lakes), once read: a 2D layer and part of the 3D world.</summary>
    [ObservableProperty]
    public partial WaterMap? Water { get; private set; }

    /// <summary>The world's lights, once read (the first time takes a quarter of a minute, then they are cached).</summary>
    [ObservableProperty]
    public partial WorldLights? Lights { get; private set; }

    /// <summary>The 2D map shows the open water under the placements.</summary>
    [ObservableProperty]
    public partial bool ShowWater { get; set; } = true;

    /// <summary>The 3D view marks every light near the camera, by day too.</summary>
    [ObservableProperty]
    public partial bool MarkLights { get; set; }

    /// <summary>The game's height map, once read: the 2D map's relief.</summary>
    [ObservableProperty]
    public partial HeightMap? Relief { get; private set; }

    /// <summary>The 2D map shades the land by its relief.</summary>
    [ObservableProperty]
    public partial bool ShowRelief { get; set; } = true;

    /// <summary>Reads the height map from common.rpf beside the world's levels.rpf in the background (cached after the first time).</summary>
    private async Task LoadReliefAsync(WorldIndex world, CancellationToken cancellationToken)
    {
        if (world.Archives.FirstOrDefault(a => string.Equals(Path.GetFileName(a.Path), "levels.rpf", StringComparison.OrdinalIgnoreCase)) is not { } levels
            || Path.Combine(Path.GetDirectoryName(levels.Path)!, "common.rpf") is not { } common || !File.Exists(common))
        {
            return;
        }

        try
        {
            HeightMap? relief = await Task.Run(() => HeightMap.LoadOrFind(common, cache?.Directory, scanCache, cancellationToken), cancellationToken);
            if (ReferenceEquals(world, World))
            {
                Relief = relief;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            // The map works without its relief.
        }
    }

    /// <summary>Reads the game's timecycle (its Sunny weather) in the background, for the 3D view's sky colours.</summary>
    private async Task LoadTimecycleAsync(WorldIndex world, CancellationToken cancellationToken)
    {
        if (world.Archives.FirstOrDefault(a => string.Equals(Path.GetFileName(a.Path), "levels.rpf", StringComparison.OrdinalIgnoreCase)) is not { } levels
            || Path.Combine(Path.GetDirectoryName(levels.Path)!, "common.rpf") is not { } common || !File.Exists(common))
        {
            return;
        }

        try
        {
            Timecycle? cycle = await Task.Run(() => Timecycle.Find(common, scanCache, cancellationToken: cancellationToken), cancellationToken);
            if (cycle is not null && ReferenceEquals(world, World))
            {
                GameSky = new GameSky(cycle);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            // The 3D view keeps Angel9's own sky.
        }
    }

    /// <summary>Reads the water in the background; the map shows it once it is there.</summary>
    private async Task LoadWaterAsync(WorldIndex world, CancellationToken cancellationToken)
    {
        if (world.Archives.FirstOrDefault(a => string.Equals(Path.GetFileName(a.Path), "levels.rpf", StringComparison.OrdinalIgnoreCase)) is not { } levels)
        {
            return;
        }

        try
        {
            WaterMap water = await Task.Run(() => WaterMap.LoadOrFind(levels.Path, cache?.Directory, scanCache, cancellationToken), cancellationToken);
            if (!ReferenceEquals(world, World))
            {
                return;
            }

            Water = water;

            if (Streamer is { } streamer)
            {
                streamer.Water = water;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            // The map works without its water.
        }
    }

    /// <summary>Reads the world's lights in the background for the 3D view.</summary>
    private async Task LoadLightsAsync(WorldIndex world, WorldStreamer streamer)
    {
        try
        {
            WorldLights lights = Lights ?? await Task.Run(() => WorldLights.LoadOrBuild(world, cache, scanCache, cancellationToken: _cancel?.Token ?? default));
            if (ReferenceEquals(world, World))
            {
                Lights = lights;
                streamer.Lights = lights;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            // The 3D view works without its lights.
        }
    }

    /// <summary>The streamer for the 3D view, made on first use.</summary>
    public WorldStreamer? EnsureStreamer()
    {
        if (Streamer is not null || World is not { } world)
        {
            return Streamer;
        }

        _openArchives = archives?.Invoke(world) ?? new FileWorldArchives(world, scanCache);
        var loader = new WorldModelLoader(world, _openArchives, textures(), names);
        Streamer = new WorldStreamer(world, loader, names) { DetailBias = (float)DetailBias, Highlight = Selected, ShowGrass = ShowGrass };
        if (Water is { } water)
        {
            Streamer.Water = water;
        }

        _ = LoadLightsAsync(world, Streamer);
        OnStreamerCreated(Streamer);
        return Streamer;
    }

    // ---- Selection ----

    partial void OnSelectedChanged(WorldPlacement? value)
    {
        ChildRows.Clear();
        if (World is not { } world || value is not { } placement)
        {
            Info = null;
            SelectionOutline = null;
            SelectionPoint = null;
            ParentRow = null;
        }
        else
        {
            PlacementInfo info = WorldViews.Describe(world, placement, names(), ReadBatch);
            Info = info;
            SelectionPoint = new Vector2(info.Position.X, info.Position.Y);
            SelectionOutline = !placement.IsProp && Raster is { } raster ? raster.Footprint((int)placement.Index) : null;
            ParentRow = info.Parent is { } parent ? Row(world, parent) : null;
            foreach (WorldPlacement child in info.Children.Take(200))
            {
                ChildRows.Add(Row(world, child));
            }
        }

        if (Streamer is { } streamer)
        {
            streamer.Highlight = value;
        }

        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanOpenModel));
        OnPropertyChanged(nameof(ChildrenTitle));
        OnPropertyChanged(nameof(HasChildren));
    }

    private MapPlacementRow Row(WorldIndex world, WorldPlacement placement)
    {
        Vector3 at = placement.IsProp ? PropPosition(placement) : world.Entities[(int)placement.Index].Position;
        return new MapPlacementRow(placement, WorldViews.Label(world, placement, names()), $"{at.X:0}, {at.Y:0}, {at.Z:0}");
    }

    private Vector3 PropPosition(WorldPlacement placement)
    {
        PropInstance[] props = ReadBatch(placement.Batch);
        long k = placement.Index - World!.Batches[placement.Batch].FirstInstance;
        return (ulong)k < (ulong)props.Length ? props[k].Position : Vector3.Zero;
    }

    /// <summary>Shows the selection in 3D, framed.</summary>
    public void FlyToSelection()
    {
        if (Info is { } info)
        {
            FlyTo(WorldViews.Framing(info.Position, info.Radius, info.Title));
        }
    }

    /// <summary>Shows the selection on the 2D map, zoomed in to it.</summary>
    public void ShowSelectionOnMap()
    {
        if (Info is { } info)
        {
            Is3D = false;
            CenterRequested?.Invoke(this, (new Vector2(info.Position.X, info.Position.Y), Math.Clamp(info.Radius / 40, 0.1, 4)));
        }
    }

    /// <summary>Opens the selection's model in the Model tab.</summary>
    public void OpenSelectedModel()
    {
        if (World is { } world && Info is { Model: { } model } info)
        {
            int drawable = model.DictionaryIndex == DrawableRef.NotInDictionary ? 0 : model.DictionaryIndex;
            OpenModelRequested?.Invoke(this, new TextureUser(world.Archives[model.Archive].Path, model.EntryOffset, drawable, info.Title));
        }
    }

    /// <summary>Opens the map file that places the selection.</summary>
    public void OpenSelectedMapFile()
    {
        if (World is { } world && Info is { MapFile: >= 0 } info && info.MapFile < world.MapFiles.Length)
        {
            MapFile file = world.MapFiles[info.MapFile];
            string name = world.NameOf(file.NameHash) ?? names().Find(file.NameHash) ?? $"0x{file.NameHash:X8}";
            OpenMapFileRequested?.Invoke(this, (world.Archives[file.Archive].Path, file.EntryOffset, name));
        }
    }

    /// <summary>The selection's position as text, for the clipboard.</summary>
    public string? SelectionPositionText => Info is { } info ? $"{info.Position.X:0.###}, {info.Position.Y:0.###}, {info.Position.Z:0.###}" : null;

    /// <summary>Asks the view to show the 3D view from a camera.</summary>
    public void FlyTo(WorldViewpoint view)
    {
        Is3D = true;
        FlySpeed = view.Speed;
        FlyToRequested?.Invoke(this, view);
    }

    /// <summary>Flies to a point picked on the 2D map: a little south of it and above the ground there.</summary>
    public void FlyToPoint(Vector2 point)
    {
        float ground = Raster?.GroundNear(point.X, point.Y) ?? 0;
        FlyTo(WorldViews.Above(new Vector3(point.X, point.Y, ground), $"{point.X:0}, {point.Y:0}"));
    }

    // ---- Search ----

    partial void OnSearchTextChanged(string value) => RunSearch();

    private void RunSearch()
    {
        SearchResults.Clear();
        SelectedModel = null;
        if (Search is not { } search || string.IsNullOrWhiteSpace(SearchText))
        {
            // Nothing searched: say what the world holds.
            SearchSummary = Search is null ? (SearchText.Length == 0 ? string.Empty : "The map is still loading.") : StatusText;
            return;
        }

        IReadOnlyList<WorldModelHit> hits = search.Find(SearchText, 300);
        foreach (WorldModelHit hit in hits)
        {
            SearchResults.Add(new MapModelRow(hit));
        }

        SearchSummary = hits.Count == 0 ? "No placed model has that in its name." : hits.Count >= 300 ? "The first 300 models; type more to narrow them." : $"{hits.Count:N0} models";
        if (hits.Count == 1)
        {
            SelectedModel = SearchResults[0];
        }
    }

    partial void OnSelectedModelChanged(MapModelRow? value)
    {
        ModelPlacements.Clear();
        HitPoints = null;
        OnPropertyChanged(nameof(HasModelPlacements));
        if (World is not { } world || value is null)
        {
            return;
        }

        var points = new List<Vector2>();
        foreach (int i in world.EntitiesOfArchetype(value.Hit.Hash))
        {
            WorldEntity e = world.Entities[i];
            points.Add(new Vector2(e.Position.X, e.Position.Y));
            if (ModelPlacements.Count < 2000)
            {
                ModelPlacements.Add(new MapPlacementRow(WorldPlacement.Entity(i), $"{WorldViews.LodName(e.LodLevel)}, {e.Kind}", $"{e.Position.X:0}, {e.Position.Y:0}, {e.Position.Z:0}"));
            }
        }

        if (value.Hit.Props > 0)
        {
            for (int b = 0; b < world.Batches.Length && points.Count < 200_000; b++)
            {
                PropBatch batch = world.Batches[b];
                if (batch.ArchetypeHash != value.Hit.Hash)
                {
                    continue;
                }

                PropInstance[] props = ReadBatch(b);
                for (int k = 0; k < props.Length; k++)
                {
                    points.Add(new Vector2(props[k].Position.X, props[k].Position.Y));
                    if (ModelPlacements.Count < 2000)
                    {
                        Vector3 p = props[k].Position;
                        ModelPlacements.Add(new MapPlacementRow(WorldPlacement.Prop(b, batch.FirstInstance + k), $"Prop, {WorldViews.LodName(batch.LodLevel)}", $"{p.X:0}, {p.Y:0}, {p.Z:0}"));
                    }
                }
            }
        }

        HitPoints = points;
        OnPropertyChanged(nameof(HasModelPlacements));
        SearchSummary =$"{value.Name}: {value.Hit.Placements:N0} placements" + (ModelPlacements.Count < value.Hit.Placements ? $", the first {ModelPlacements.Count:N0} listed" : string.Empty);
        if (!Is3D && points.Count > 0)
        {
            // Frame them all.
            Vector2 min = points.Aggregate(Vector2.Min), max = points.Aggregate(Vector2.Max);
            CenterRequested?.Invoke(this, ((min + max) / 2, Math.Clamp(Math.Max(max.X - min.X, max.Y - min.Y) / 600, 0.2, 40)));
        }
    }

    partial void OnSelectedPlacementRowChanged(MapPlacementRow? value)
    {
        if (value is not null)
        {
            Selected = value.Placement;
            if (Is3D)
            {
                FlyToSelection();
            }
            else
            {
                ShowSelectionOnMap();
            }
        }
    }

    // ---- 2D settings ----

    partial void OnStyleChanged(MapStyle value) => OnPropertyChanged(nameof(StyleIndex));

    partial void OnShowDetailedChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowLodChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowSlodChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowPropsChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowInteriorsChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowMapFilesChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowWaterChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnShowReliefChanged(bool value) => OnPropertyChanged(nameof(Layers));

    partial void OnStateChanged(MapState value)
    {
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(IsLoading));
    }

    // ---- 3D settings ----

    /// <summary>The sun casts shadows in 3D (three cascades to 600 m).</summary>
    [ObservableProperty]
    public partial bool ShowShadows { get; set; } = true;

    /// <summary>At night, lit lamps light the surfaces around them in 3D.</summary>
    [ObservableProperty]
    public partial bool ShowLampLight { get; set; } = true;

    /// <summary>Bright parts glow into their surroundings in 3D.</summary>
    [ObservableProperty]
    public partial bool ShowBloom { get; set; } = true;

    /// <summary>The 3D sky, sun and ambient take the colours of the game's timecycle (once it is read).</summary>
    [ObservableProperty]
    public partial bool ShowGameColors { get; set; } = true;

    /// <summary>The game's sky colours, once the timecycle is read.</summary>
    [ObservableProperty]
    public partial GameSky? GameSky { get; private set; }

    partial void OnShowGameColorsChanged(bool value) => Update3DSettings();

    partial void OnGameSkyChanged(GameSky? value) => Update3DSettings();

    /// <summary>Grass near the camera (within 90 m) in 3D, read from the map files as the camera comes near.</summary>
    [ObservableProperty]
    public partial bool ShowGrass { get; set; } = true;

    partial void OnShowGrassChanged(bool value)
    {
        if (Streamer is { } streamer)
        {
            streamer.ShowGrass = value;
        }
    }

    partial void OnVSyncChanged(bool value) => Update3DSettings();

    partial void OnMarkLightsChanged(bool value) => Update3DSettings();

    partial void OnShowShadowsChanged(bool value) => Update3DSettings();

    partial void OnShowLampLightChanged(bool value) => Update3DSettings();

    partial void OnShowBloomChanged(bool value) => Update3DSettings();

    private void Update3DSettings() => Settings3D = WorldRenderSettings(VSync, TimeOfDay, MarkLights) with { Shadows = ShowShadows, LampLight = ShowLampLight, Bloom = ShowBloom, GameSky = ShowGameColors ? GameSky : null };

    partial void OnTimeOfDayChanged(double value)
    {
        Update3DSettings();
        OnPropertyChanged(nameof(TimeText));
    }

    partial void OnFlySpeedChanged(double value) => OnPropertyChanged(nameof(FlySpeedLog));

    partial void OnDetailBiasChanged(double value)
    {
        if (Streamer is { } streamer)
        {
            streamer.DetailBias = (float)value;
        }
    }

    /// <summary>How the 3D view draws the world: sun and sky for the hour with shadows, lamps lighting the night, bloom, haze, 1024-pixel textures and a 3 GiB GPU budget.</summary>
    public static RenderSettings WorldRenderSettings(bool vsync, double hours = DefaultHours, bool markLights = false) => RenderSettings.Default with
    {
        Lighting = SceneLighting.Sun,
        FogDensity = 0.00012f,
        MaxTextureSize = 1024,
        MemoryBudget = 3L << 30,
        VSync = vsync,
        UploadMilliseconds = 4,
        MinPixels = 1.5f,
        Hours = (float)hours,
        LightMarkers = markLights,
        Shadows = true,
        LampLight = true,
        Bloom = true,
    };

    // ---- Bookmarks ----

    /// <summary>Saves a camera as a bookmark.</summary>
    public void AddBookmark(WorldViewpoint view)
    {
        Bookmarks.Add(new MapBookmarkRow(view with { Name = $"Bookmark {Bookmarks.Count + 1}" }));
        SaveBookmarks();
    }

    public void RemoveBookmark(MapBookmarkRow row)
    {
        Bookmarks.Remove(row);
        SaveBookmarks();
    }

    /// <summary>Keeps the bookmarks as they are now (after a rename).</summary>
    public void SaveBookmarks()
    {
        OnPropertyChanged(nameof(HasBookmarks));
        bookmarks?.Save(Bookmarks.Select(b => b.View));
    }

    private void LoadBookmarks()
    {
        if (_bookmarksLoaded || bookmarks is null)
        {
            return;
        }

        _bookmarksLoaded = true;
        foreach (WorldViewpoint view in bookmarks.Load())
        {
            Bookmarks.Add(new MapBookmarkRow(view));
        }

        OnPropertyChanged(nameof(HasBookmarks));
    }

    // ---- Life ----

    private void Unload()
    {
        _cancel?.Cancel();
        Selected = null;
        SelectedModel = null;
        SearchResults.Clear();
        Streamer?.Dispose();
        Streamer = null;
        (_openArchives as IDisposable)?.Dispose();
        _openArchives = null;
        Raster = null;
        Water = null;
        Relief = null;
        GameSky = null;
        Lights = null;
        Search = null;
        World?.Dispose();
        World = null;
        _batches.Clear();
        State = MapState.NoGame;
    }

    public void Dispose() => Unload();

    /// <summary>Reports on the calling thread (the task); the handler moves to the UI.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
