using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;
using Angel9.Formats.World;

namespace Angel9.App.ViewModels.Search;

/// <summary>
/// Keeps the global search index in step with what is open, in the background: an archive's
/// entries as soon as it is scanned, its dictionary textures and text tables after (read once,
/// then cached), and the models, pool textures, clips and placements as the usage index, the
/// pools, the clip catalogue and the world become ready. Each change publishes a new
/// <see cref="Index"/>; searching never waits for building.
/// </summary>
public sealed partial class SearchIndexViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PublishEvery = TimeSpan.FromMilliseconds(600);

    private readonly MainViewModel _main;
    private readonly SearchCache? _cache;
    private readonly WorldCache? _worldCache;
    private readonly int _namerVersion;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SearchSegment[]> _parts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Job> _jobs = [];
    private readonly CancellationTokenSource _disposed = new();
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private Task _worker = Task.CompletedTask;
    private bool _dirty;
    private WorldSummary? _world;
    private string? _worldFolder;

    private sealed record Job(string Key, bool Slow, string What, Func<CancellationToken, SearchSegment[]?> Run)
    {
        /// <summary>Not before this time (UTC): see <see cref="Settle"/>.</summary>
        public DateTime Due { get; init; } = DateTime.MinValue;
    }

    /// <param name="cache">Where dictionary textures, strings and the world summary are kept; null to keep nothing.</param>
    /// <param name="worldCache">Where the map keeps its world, to summarise when the map is not open; null to wait for the map.</param>
    public SearchIndexViewModel(MainViewModel main, SearchCache? cache, WorldCache? worldCache, int namerVersion)
    {
        _main = main;
        _cache = cache;
        _worldCache = worldCache;
        _namerVersion = namerVersion;
        main.PropertyChanged += OnMainChanged;
        main.Usage.PropertyChanged += OnUsageChanged;
        main.Animations.PropertyChanged += OnAnimationsChanged;
        main.Physics.PropertyChanged += OnPhysicsChanged;
        main.Audio.NamesReady += OnSoundsNamed;
        main.Map.PropertyChanged += OnMapChanged;
        QueueModels();
        QueuePools();
        QueueClips();
        QueuePhysics();
        QueueWorld();
    }

    /// <summary>The index as built so far.</summary>
    [ObservableProperty]
    public partial SearchIndex Index { get; private set; } = SearchIndex.Empty;

    [ObservableProperty]
    public partial bool IsBuilding { get; private set; }

    /// <summary>0–100 for the slow step under way.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Nothing to search yet: open a game folder or some archives.";

    /// <summary>Finishes when the work queued so far is done; for tests.</summary>
    public Task Building
    {
        get
        {
            lock (_gate)
            {
                return _worker;
            }
        }
    }

    /// <summary>Indexes a scanned archive: its entries at once, its dictionary textures and strings after.</summary>
    /// <param name="source">The open archive; it must stay open until the archive is removed.</param>
    public void AddArchive(FileByteSource source, ArchiveIndex index)
    {
        string path = Path.GetFullPath(source.Path);
        string name = Path.GetFileName(path);
        Queue(new Job("6 entries|" + path, false, $"the entries of {name}", _ => [SearchSources.Entries(path, index)]));
        if (Angel9.Formats.Scripts.ScriptCatalogue.IsScriptArchive(path))
        {
            NameDictionary names = _main.Names;
            Queue(new Job("6 scripts|" + path, false, $"the scripts of {name}", _ => Angel9.Formats.Scripts.ScriptCatalogue.SearchSegments(source, index, names, path)));
        }

        // Characters, from the catalogue the archive's Characters list shares (read once per index, from its cache when it has one).
        Queue(new Job("8 characters|" + path, true, $"the characters of {name}", _ =>
        {
            if (!Angel9.Formats.Characters.WardrobeCatalogue.HasCharacterParts(index))
            {
                return [];
            }

            try
            {
                var wardrobes = _cache is null ? null : new Angel9.Formats.Characters.WardrobeCatalogueCache(Angel9.Formats.Characters.WardrobeCatalogueCache.DefaultDirectory);
                Angel9.Formats.Characters.WardrobeCatalogue catalogue = Angel9.Formats.Characters.WardrobeCatalogue.For(source, index, wardrobes).GetAwaiter().GetResult();
                return catalogue.Characters.Count == 0 ? [] : [SearchSources.Characters(path, catalogue)];
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or UnauthorizedAccessException)
            {
                return [];
            }
        }));
        Queue(new Job("5 content|" + path, true, $"the texture dictionaries and text tables of {name}", stop =>
        {
            var progress = new Reporter<ContentProgress>(p => Post(() => Progress = p.Total == 0 ? 100 : 100.0 * p.Done / p.Total));
            try
            {
                ArchiveSearchContent content = SearchCache.LoadOrRead(source, index, _cache, _namerVersion, out _, progress, stop, Math.Max(1, Environment.ProcessorCount / 2));
                return [content.Textures, content.Strings];
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException or InvalidDataException)
            {
                return []; // closed or unreadable meanwhile: it adds nothing
            }
        }));
    }

    /// <summary>Forgets a closed archive's entries, textures and strings.</summary>
    public void RemoveArchive(string path)
    {
        string full = Path.GetFullPath(path);
        lock (_gate)
        {
            _jobs.RemoveAll(j => j.Key.EndsWith("|" + full, StringComparison.OrdinalIgnoreCase));
            foreach (string key in _parts.Keys.Where(k => k.EndsWith("|" + full, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _parts.Remove(key);
                _dirty = true;
            }

            StartLocked();
        }
    }

    // ---- What changes the index ----

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Names))
        {
            QueuePools();
            QueueWorldNames();
        }
    }

    private void OnUsageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TextureUsageViewModel.Index))
        {
            QueueModels();
        }
        else if (e.PropertyName == nameof(TextureUsageViewModel.Pools))
        {
            QueuePools();
        }
    }

    private void OnAnimationsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AnimationCatalogueViewModel.Catalogues))
        {
            QueueClips();
        }
    }

    /// <summary>The radio tracks of an audio archive, once its sounds are named: each a stream in a known container.</summary>
    private void OnSoundsNamed(string archivePath, Angel9.Formats.Media.AudioNames names)
    {
        string path = Path.GetFullPath(archivePath);
        if (names.Stations.Count > 0)
        {
            Queue(new Job("9 sounds|" + path, false, $"the sounds of {Path.GetFileName(path)}", _ => [SearchSources.Sounds(path, names)]));
        }
    }

    private void OnPhysicsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PhysicsCatalogueViewModel.Catalogues))
        {
            QueuePhysics();
        }
    }

    /// <summary>
    /// Collision bounds and navmesh tiles by their labels (<c>collision_m1477_408</c>): the
    /// physics catalogue types them after the scan, so the entries' own names are offsets.
    /// </summary>
    private void QueuePhysics()
    {
        IReadOnlyList<Angel9.Formats.Physics.PhysicsCatalogue> catalogues = _main.Physics.Catalogues;
        if (catalogues.Count > 0)
        {
            Queue(new Job("7 physics", false, "collision and navmeshes", _ => [.. catalogues.Select(SearchSources.Physics)]) { Due = DateTime.UtcNow + Settle });
        }
    }

    private void OnMapChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MapViewModel.GameFolder) || (e.PropertyName == nameof(MapViewModel.State) && _main.Map.IsReady && _world is null))
        {
            QueueWorld();
        }
    }

    private void QueueModels()
    {
        TextureUsageIndex usage = _main.Usage.Index;
        if (usage.Archives.Count > 0)
        {
            Queue(new Job("1 models", false, "the models", _ => [.. usage.Archives.Select(SearchSources.Models)]) { Due = DateTime.UtcNow + Settle });
        }
    }

    private void QueuePools()
    {
        PoolKeyIndex pools = _main.Usage.Pools;
        NameDictionary names = _main.Names;
        if (pools.Count > 0)
        {
            Queue(new Job("2 pools", false, "the pool textures", _ => [SearchSources.PoolTextures(pools, key => names.Find(key))]) { Due = DateTime.UtcNow + Settle });
        }
    }

    private void QueueClips()
    {
        IReadOnlyList<AnimationCatalogue> catalogues = _main.Animations.Catalogues;
        if (catalogues.Count > 0)
        {
            Queue(new Job("4 clips", false, "the clips", _ => [.. catalogues.Where(c => c.Clips.Count > 0).SelectMany(c =>
            {
                (SearchSegment clips, SearchSegment dictionaries) = SearchSources.Clips(c);
                return new[] { clips, dictionaries };
            })]) { Due = DateTime.UtcNow + Settle });
        }
    }

    /// <summary>The world's placed models and map files: from the search cache, the open map, or the map's cache.</summary>
    private void QueueWorld()
    {
        MapViewModel map = _main.Map;
        if (map.GameFolder is not { } folder)
        {
            return;
        }

        WorldIndex? loaded = map.World;
        NameDictionary names = _main.Names;
        Queue(new Job("3 world", true, "the map's placements", stop =>
        {
            WorldSummary? summary = SummariseWorld(folder, loaded, stop);
            lock (_gate)
            {
                _world = summary;
                _worldFolder = folder;
            }

            if (summary is null)
            {
                return [];
            }

            (SearchSegment placed, SearchSegment files) = SearchSources.World(summary, names);
            return [placed, files];
        }));
    }

    private void QueueWorldNames()
    {
        WorldSummary? summary;
        lock (_gate)
        {
            summary = _world;
        }

        if (summary is not null)
        {
            NameDictionary names = _main.Names;
            Queue(new Job("3 world", false, "the map's names", _ =>
            {
                (SearchSegment placed, SearchSegment files) = SearchSources.World(summary, names);
                return [placed, files];
            }) { Due = DateTime.UtcNow + Settle });
        }
    }

    private WorldSummary? SummariseWorld(string folder, WorldIndex? loaded, CancellationToken stop)
    {
        IReadOnlyList<string> paths = WorldIndexBuilder.FindArchives(folder);
        if (paths.Count == 0)
        {
            return null;
        }

        WorldArchive[] stamps;
        try
        {
            stamps = [.. paths.Select(p => new WorldArchive(Path.GetFullPath(p), FileStamp.Of(p)))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (_cache?.TryLoadWorld(stamps) is { } cached)
        {
            return cached;
        }

        stop.ThrowIfCancellationRequested();
        WorldSummary? summary = null;
        if (loaded is not null)
        {
            summary = WorldSummary.From(loaded);
        }
        else
        {
            // The map's cache, read and let go; a world never built waits for the map.
            using WorldIndex? world = _worldCache?.TryLoad(paths);
            summary = world is null ? null : WorldSummary.From(world);
        }

        if (summary is not null)
        {
            _cache?.TrySaveWorld(summary);
        }

        return summary;
    }

    /// <summary>The summary of the world being searched (its placed models and map files), once read.</summary>
    public WorldSummary? World
    {
        get
        {
            lock (_gate)
            {
                return _world is not null && string.Equals(_worldFolder, _main.Map.GameFolder, StringComparison.OrdinalIgnoreCase) ? _world : null;
            }
        }
    }

    // ---- Work ----

    private void Queue(Job job)
    {
        lock (_gate)
        {
            _jobs.RemoveAll(j => string.Equals(j.Key, job.Key, StringComparison.OrdinalIgnoreCase));
            _jobs.Add(job);
            StartLocked();
        }
    }

    private void StartLocked()
    {
        if (_worker.IsCompleted && !_disposed.IsCancellationRequested)
        {
            _worker = Task.Run(Work);
        }
    }

    /// <summary>
    /// A rebuild of something made from another index waits this long, so the usage index, the
    /// pools and the names arriving one after another make one rebuild rather than several.
    /// </summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// After building this much, a background collection gives the garbage back: the builders'
    /// growing buffers and the parts replaced while the other indexes arrived.
    /// </summary>
    private const long CollectAfterBytes = 256L << 20;

    private long _builtBytes;

    private void Work()
    {
        CancellationToken stop = _disposed.Token;
        DateTime lastPublish = DateTime.MinValue;
        Post(() => IsBuilding = true);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                Job? job;
                bool more;
                TimeSpan wait = TimeSpan.Zero;
                lock (_gate)
                {
                    // Quick jobs first, so names are searchable before contents are read; settling ones when due.
                    DateTime now = DateTime.UtcNow;
                    job = _jobs.FirstOrDefault(j => !j.Slow && j.Due <= now) ?? _jobs.FirstOrDefault(j => j.Due <= now);
                    if (job is null && _jobs.Count > 0)
                    {
                        wait = _jobs.Min(j => j.Due) - now;
                    }
                    else if (job is null)
                    {
                        _worker = Task.CompletedTask;
                        bool publish = _dirty;
                        _dirty = false;
                        SearchIndex? index = publish ? Join() : null;
                        Post(() =>
                        {
                            if (index is not null)
                            {
                                Index = index;
                            }

                            IsBuilding = false;
                            Progress = 0;
                            StatusText = Describe(Index);
                        });

                        // Once a lot was built and the other indexes are in, collect in the background (no pause).
                        if (_builtBytes > CollectAfterBytes && !_main.Usage.IsBuilding && !_main.Animations.IsBuilding)
                        {
                            _builtBytes = 0;
                            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                        }

                        return;
                    }

                    if (job is not null)
                    {
                        _jobs.Remove(job);
                    }
                }

                if (job is null)
                {
                    stop.WaitHandle.WaitOne(wait);
                    continue;
                }

                Post(() =>
                {
                    StatusText = $"Indexing {job.What}…";
                    Progress = 0;
                });
                long before = GC.GetAllocatedBytesForCurrentThread();
                SearchSegment[]? segments = job.Run(stop);
                lock (_gate)
                {
                    _builtBytes += GC.GetAllocatedBytesForCurrentThread() - before;
                    if (segments is not null)
                    {
                        _parts[job.Key] = segments;
                        _dirty = true;
                    }

                    more = _jobs.Count > 0;
                }

                if (more && DateTime.UtcNow - lastPublish > PublishEvery)
                {
                    SearchIndex index;
                    lock (_gate)
                    {
                        _dirty = false;
                        index = Join();
                    }

                    Post(() => Index = index);
                    lastPublish = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closing down.
        }
    }

    /// <summary>All parts in one index, in key order (models, pools, world, clips, contents, entries). Under the lock.</summary>
    private SearchIndex Join() =>
        new(_parts.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).SelectMany(p => p.Value));

    public static string Describe(SearchIndex index)
    {
        if (index.Count == 0)
        {
            return "Nothing to search yet: open a game folder or some archives.";
        }

        IReadOnlyDictionary<SearchKind, int> counts = index.CountByKind();
        int Of(params SearchKind[] kinds) => kinds.Sum(k => counts.GetValueOrDefault(k));
        return $"{index.Count:N0} items: {Of(SearchKind.Model):N0} models, {Of(SearchKind.PoolTexture, SearchKind.DictionaryTexture):N0} textures, "
            + $"{Of(SearchKind.PlacedModel, SearchKind.MapFile):N0} placed models and map files, {Of(SearchKind.Clip, SearchKind.ClipDictionary):N0} clips, "
            + (Of(SearchKind.Character) > 0 ? $"{Of(SearchKind.Character):N0} characters, " : string.Empty)
            + (Of(SearchKind.AudioStream) > 0 ? $"{Of(SearchKind.AudioStream):N0} sounds, " : string.Empty)
            + $"{Of(SearchKind.Text):N0} strings, {Of(SearchKind.Entry):N0} files.";
    }

    private void Post(Action action)
    {
        if (_ui is null)
        {
            action();
        }
        else
        {
            _ui.Post(_ => action(), null);
        }
    }

    public void Dispose()
    {
        _disposed.Cancel();
        _main.PropertyChanged -= OnMainChanged;
        _main.Usage.PropertyChanged -= OnUsageChanged;
        _main.Animations.PropertyChanged -= OnAnimationsChanged;
        _main.Physics.PropertyChanged -= OnPhysicsChanged;
        _main.Audio.NamesReady -= OnSoundsNamed;
        _main.Map.PropertyChanged -= OnMapChanged;
        Task worker;
        lock (_gate)
        {
            worker = _worker;
        }

        try
        {
            worker.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // It stopped with an error; nothing is left open.
        }
    }

    /// <summary>Reports on the calling thread; the handler moves to the UI.</summary>
    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
