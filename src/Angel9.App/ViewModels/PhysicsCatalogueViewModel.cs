using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;

namespace Angel9.App.ViewModels;

/// <summary>
/// The collision bounds, navmesh tiles and road graph of every open archive: each archive is
/// catalogued in the background once it is scanned (from the physics cache when it has it), one
/// at a time; browsing goes on meanwhile. Also keeps the surface names (read from common.rpf
/// when it is open) and the road graph once something asks for it.
/// </summary>
/// <param name="cache">Where catalogues are kept between runs; null to keep nothing.</param>
public sealed partial class PhysicsCatalogueViewModel(PhysicsCatalogueCache? cache) : ObservableObject, IDisposable
{
    private readonly Lock _gate = new();
    private SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly List<(string Path, FileByteSource Source, ArchiveIndex Index)> _queue = [];
    private readonly Dictionary<string, (PhysicsCatalogue Catalogue, FileByteSource Source, ArchiveIndex Index)> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposed = new();
    private Task _worker = Task.CompletedTask;
    private Task<RoadGraph?>? _roads;
    private volatile bool _namesRead;

    /// <summary>Uses the physics cache in its default folder.</summary>
    public PhysicsCatalogueViewModel()
        : this(new PhysicsCatalogueCache(PhysicsCatalogueCache.DefaultDirectory))
    {
    }

    /// <summary>One catalogue per archive read so far.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PhysicsCatalogue> Catalogues { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsBuilding { get; private set; }

    /// <summary>0–100 for the archive being read.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>What is being done, for the status bar; empty when idle.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Surface names: the game's own (from common.rpf, once open), then the reported ones.</summary>
    [ObservableProperty]
    public partial SurfaceNames Names { get; private set; } = SurfaceNames.Default;

    /// <summary>Raised on the UI thread when an archive's catalogue is ready.</summary>
    public event Action<PhysicsCatalogue>? CatalogueReady;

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

    /// <summary>Catalogues an archive in the background (or takes it from the cache).</summary>
    /// <param name="source">The open archive; it must stay open until the archive is removed.</param>
    public void AddArchive(FileByteSource source, ArchiveIndex index)
    {
        _ui ??= SynchronizationContext.Current;
        string path = Path.GetFullPath(source.Path);
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            _queue.Add((path, source, index));
            if (_worker.IsCompleted && !_disposed.IsCancellationRequested)
            {
                _worker = Task.Run(Work);
            }
        }
    }

    /// <summary>Forgets a closed archive.</summary>
    public void RemoveArchive(string path)
    {
        path = Path.GetFullPath(path);
        bool removed;
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            removed = _done.Remove(path);
            if (removed && _done.Count == 0)
            {
                _roads = null;
            }
        }

        if (removed)
        {
            Publish();
        }
    }

    /// <summary>The catalogue of an archive, once ready.</summary>
    public PhysicsCatalogue? CatalogueOf(string archivePath)
    {
        lock (_gate)
        {
            return _done.TryGetValue(Path.GetFullPath(archivePath), out var done) ? done.Catalogue : null;
        }
    }

    /// <summary>The open archive and its index behind a catalogue, while it is open.</summary>
    public (FileByteSource Source, ArchiveIndex Index)? SourceOf(string archivePath)
    {
        lock (_gate)
        {
            return _done.TryGetValue(Path.GetFullPath(archivePath), out var done) ? (done.Source, done.Index) : null;
        }
    }

    /// <summary>The road graph of whichever catalogued archive holds it (levels.rpf), read once; null if none does.</summary>
    public Task<RoadGraph?> RoadsAsync()
    {
        lock (_gate)
        {
            if (_roads is { IsCompleted: true, Result: null } && _done.Values.Any(d => d.Catalogue.HasRoads))
            {
                _roads = null; // the archive that has it arrived after the last try
            }

            return _roads ??= Task.Run(ReadRoads);
        }
    }

    public void Dispose() => _disposed.Cancel();

    private RoadGraph? ReadRoads()
    {
        (PhysicsCatalogue Catalogue, FileByteSource Source, ArchiveIndex Index)? holder;
        lock (_gate)
        {
            holder = _done.Values.FirstOrDefault(d => d.Catalogue.HasRoads) is { Catalogue: not null } found ? found : null;
        }

        if (holder is not { } h)
        {
            return null;
        }

        try
        {
            ArchiveEntry nodes = h.Index.Entries.First(e => e.Offset == h.Catalogue.RoadNodes);
            ArchiveEntry links = h.Index.Entries.First(e => e.Offset == h.Catalogue.RoadLinks);
            return RoadGraph.Read(MetaResource.Assemble(h.Source, h.Index, nodes), MetaResource.Assemble(h.Source, h.Index, links));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    private void Work()
    {
        while (!_disposed.IsCancellationRequested)
        {
            (string Path, FileByteSource Source, ArchiveIndex Index) next;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    Post(() =>
                    {
                        IsBuilding = false;
                        StatusText = string.Empty;
                    });
                    return;
                }

                next = _queue[0];
                _queue.RemoveAt(0);
            }

            string name = System.IO.Path.GetFileName(next.Path);
            if (string.Equals(name, SurfaceNameSource.ArchiveName, StringComparison.OrdinalIgnoreCase))
            {
                ReadSurfaceNames(next.Source, next.Index);
            }
            else if (!_namesRead && cache is not null && SurfaceNameSource.FindArchive(next.Path) is { } common)
            {
                // The game's material list is in common.rpf beside the archives: read it even when it is not open.
                ReadSurfaceNames(common);
            }

            Post(() =>
            {
                IsBuilding = true;
                Progress = 0;
                StatusText = $"Finding collisions and navmeshes in {name}…";
            });
            var progress = new Progress<PhysicsProgress>(p => Post(() =>
            {
                Progress = p.Total == 0 ? 100 : 100.0 * p.Done / p.Total;
                StatusText = $"Finding collisions and navmeshes in {name}: {p.Done:N0} of {p.Total:N0} resources";
            }));
            try
            {
                PhysicsCatalogue catalogue = PhysicsCatalogueCache.LoadOrBuild(next.Source, next.Index, cache, out _, progress, _disposed.Token);
                lock (_gate)
                {
                    _done[next.Path] = (catalogue, next.Source, next.Index);
                }

                Publish(catalogue);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
            {
                // The archive was closed or changed; it is read again if added again.
            }
        }
    }

    private void ReadSurfaceNames(string commonPath)
    {
        _namesRead = true;
        try
        {
            using var source = new FileByteSource(commonPath);
            ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), cancellationToken: _disposed.Token, namer: new Angel9.Formats.Naming.ContentNamer()).Index;
            ReadSurfaceNames(source, index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Surfaces stay named by the reported names alone.
        }
    }

    private void ReadSurfaceNames(FileByteSource source, ArchiveIndex index)
    {
        _namesRead = true;
        try
        {
            IReadOnlyList<string> names = SurfaceNameSource.Harvest(source, index, _disposed.Token);
            SurfaceNames surfaces = SurfaceNames.FromGame(names);
            Post(() => Names = surfaces);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
        {
            // Surfaces stay named by the reported names alone.
        }
    }

    private void Publish(PhysicsCatalogue? ready = null)
    {
        PhysicsCatalogue[] all;
        lock (_gate)
        {
            all = [.. _done.Values.Select(d => d.Catalogue).OrderBy(c => c.ArchivePath, StringComparer.OrdinalIgnoreCase)];
        }

        Post(() =>
        {
            Catalogues = all;
            if (ready is not null)
            {
                CatalogueReady?.Invoke(ready);
            }
        });
    }

    private void Post(Action action)
    {
        if (_ui is { } context)
        {
            context.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }
}
