using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>
/// Which models use which textures, over every open archive, and which pool holds each texture.
/// Built in the background, one archive at a time, from the usage cache when it has an archive
/// and by reading the archive's models otherwise; browsing goes on meanwhile. Archives are
/// added once scanned, and the index is published again when the work runs out (and every few
/// seconds during a long build).
/// </summary>
/// <param name="cache">Where harvested usage is kept between runs; null to keep nothing.</param>
/// <param name="namerVersion">The version of the namer the archives' indexes were labelled with.</param>
public sealed partial class TextureUsageViewModel(TextureUsageCache? cache, int namerVersion) : ObservableObject, IDisposable
{
    /// <summary>Publish a growing index at most this often while archives are still being read.</summary>
    private static readonly TimeSpan PublishEvery = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly Dictionary<string, ArchiveTextureUsage> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Path, FileByteSource Source, ArchiveIndex Index)> _queue = [];
    private readonly HashSet<string> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposed = new();
    private bool _poolsChanged;
    private bool _archivesChanged;
    private Task _worker = Task.CompletedTask;

    /// <summary>Uses the usage cache in its default folder.</summary>
    public TextureUsageViewModel()
        : this(new TextureUsageCache(TextureUsageCache.DefaultDirectory), new Angel9.Formats.Naming.ContentNamer().Version)
    {
    }

    /// <summary>The newest index; empty until the first archive is read.</summary>
    [ObservableProperty]
    public partial TextureUsageIndex Index { get; private set; } = TextureUsageIndex.Empty;

    /// <summary>Where each pool texture is, by asset key.</summary>
    [ObservableProperty]
    public partial PoolKeyIndex Pools { get; private set; } = PoolKeyIndex.Empty;

    /// <summary>True while archives or pools are being read.</summary>
    [ObservableProperty]
    public partial bool IsBuilding { get; private set; }

    /// <summary>0–100 for the archive being read.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>What is being done, for the status bar; empty when idle.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>True once every archive and pool added so far has been read.</summary>
    public bool IsComplete
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count == 0 && !_poolsChanged && !IsBuilding;
            }
        }
    }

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

    /// <summary>
    /// Reads an archive's models in the background (or takes them from the cache). Adding an
    /// archive again, after a rescan, replaces what it gave before.
    /// </summary>
    /// <param name="source">The open archive; it must stay open until the work is done or the archive is removed.</param>
    public void AddArchive(FileByteSource source, ArchiveIndex index)
    {
        _ui ??= SynchronizationContext.Current;
        string path = Path.GetFullPath(source.Path);
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            _queue.Add((path, source, index));
            StartLocked();
        }
    }

    /// <summary>Forgets a closed archive's models.</summary>
    public void RemoveArchive(string path)
    {
        path = Path.GetFullPath(path);
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            if (_done.Remove(path))
            {
                _archivesChanged = true;
                StartLocked();
            }
        }
    }

    /// <summary>Indexes where the textures of these pools are.</summary>
    public void AddPools(IEnumerable<string> paths)
    {
        _ui ??= SynchronizationContext.Current;
        lock (_gate)
        {
            foreach (string path in paths)
            {
                _poolsChanged |= _pools.Add(Path.GetFullPath(path));
            }

            if (_poolsChanged)
            {
                StartLocked();
            }
        }
    }

    /// <summary>Stops the work and waits for it, so the pools it was reading are closed when this returns.</summary>
    public void Dispose()
    {
        _disposed.Cancel();
        Task worker;
        lock (_gate)
        {
            worker = _worker;
        }

        try
        {
            worker.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // It stopped with an error; nothing is left open.
        }
    }

    private void StartLocked()
    {
        if (_worker.IsCompleted && !_disposed.IsCancellationRequested)
        {
            _worker = Task.Run(Work);
        }
    }

    private void Work()
    {
        CancellationToken stop = _disposed.Token;
        DateTime lastPublish = DateTime.UtcNow;
        Post(() => IsBuilding = true);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                // Pools first: they are quick, and let models jump to their textures early.
                string[]? pools = null;
                (string Path, FileByteSource Source, ArchiveIndex Index)? next = null;
                lock (_gate)
                {
                    if (_poolsChanged)
                    {
                        pools = [.. _pools];
                        _poolsChanged = false;
                    }
                    else if (_queue.Count > 0)
                    {
                        next = _queue[0];
                        _queue.RemoveAt(0);
                    }
                    else if (!_archivesChanged)
                    {
                        // Nothing left; ending here under the lock means an add now starts a new worker.
                        _worker = Task.CompletedTask;
                        Post(() =>
                        {
                            IsBuilding = false;
                            StatusText = string.Empty;
                            Progress = 0;
                        });
                        return;
                    }
                }

                if (pools is not null)
                {
                    Post(() => StatusText = $"Finding the textures in {pools.Length:N0} pools…");
                    PoolKeyIndex built = PoolKeyIndex.Build(pools, stop);
                    Post(() => Pools = built);
                    continue;
                }

                if (next is { } item)
                {
                    Read(item.Path, item.Source, item.Index, stop);
                }

                bool more;
                lock (_gate)
                {
                    more = _queue.Count > 0;
                }

                if (!more || DateTime.UtcNow - lastPublish > PublishEvery)
                {
                    Publish();
                    lastPublish = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closing down.
        }
    }

    private void Read(string path, FileByteSource source, ArchiveIndex index, CancellationToken stop)
    {
        string name = Path.GetFileName(path);
        Post(() =>
        {
            Progress = 0;
            StatusText = $"Finding which models use which textures: {name}…";
        });
        var progress = new SimpleProgress<UsageProgress>(p => Post(() =>
        {
            Progress = p.Total == 0 ? 100 : 100.0 * p.Done / p.Total;
            StatusText = $"Finding which models use which textures: {name}, {p.Done:N0} of {p.Total:N0} resources";
        }));
        try
        {
            // Half the cores, so browsing stays quick while a large archive is read.
            ArchiveTextureUsage usage = TextureUsageCache.LoadOrHarvest(source, index, cache, namerVersion, out _, progress, stop, Math.Max(1, Environment.ProcessorCount / 2));
            lock (_gate)
            {
                _done[path] = usage;
                _archivesChanged = true;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException or InvalidDataException)
        {
            // The archive was closed or became unreadable meanwhile; it simply adds nothing.
        }
    }

    private void Publish()
    {
        ArchiveTextureUsage[] archives;
        lock (_gate)
        {
            if (!_archivesChanged)
            {
                return;
            }

            _archivesChanged = false;
            archives = [.. _done.Values.OrderBy(u => u.ArchivePath, StringComparer.OrdinalIgnoreCase)];
        }

        Post(() => StatusText = "Joining what the archives' models use…");
        var built = new TextureUsageIndex(archives);
        Post(() => Index = built);
    }

    /// <summary>Runs on the UI thread when there is one (always in the app), otherwise at once.</summary>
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

    /// <summary>Reports on the calling thread; <see cref="Post"/> moves to the UI.</summary>
    private sealed class SimpleProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
