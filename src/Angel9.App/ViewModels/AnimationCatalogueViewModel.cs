using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Animation;
using Angel9.Formats.Models;

namespace Angel9.App.ViewModels;

/// <summary>
/// The clips of every open archive: each archive's clip dictionaries are catalogued in the
/// background once it is scanned (from the animation cache when it has the archive), one
/// archive at a time; browsing goes on meanwhile. Also keeps the model clips play on when a
/// clip dictionary is selected: the last model with a skeleton shown in any Model tab.
/// </summary>
/// <param name="cache">Where catalogues are kept between runs; null to keep nothing.</param>
public sealed partial class AnimationCatalogueViewModel(AnimationCatalogueCache? cache) : ObservableObject, IDisposable
{
    private const int KeptDictionaries = 8;

    private readonly Lock _gate = new();
    private SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly List<(string Path, FileByteSource Source, ArchiveIndex Index)> _queue = [];
    private readonly Dictionary<string, (AnimationCatalogue Catalogue, FileByteSource Source, ArchiveIndex Index)> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<((string, long) Key, ClipDictionary Dictionary)> _dictionaries = [];
    private readonly CancellationTokenSource _disposed = new();
    private Task _worker = Task.CompletedTask;

    /// <summary>Uses the animation cache in its default folder.</summary>
    public AnimationCatalogueViewModel()
        : this(new AnimationCatalogueCache(AnimationCatalogueCache.DefaultDirectory))
    {
    }

    /// <summary>One catalogue per archive read so far.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AnimationCatalogue> Catalogues { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsBuilding { get; private set; }

    /// <summary>0–100 for the archive being read.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>What is being done, for the status bar; empty when idle.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The model clips from a selected clip dictionary play on: the last one with a skeleton shown.</summary>
    [ObservableProperty]
    public partial Model? Target { get; set; }

    /// <summary>Where <see cref="Target"/> came from ("packs.rpf"), for the caption.</summary>
    public string? TargetSource { get; set; }

    public int ClipCount => Catalogues.Sum(c => c.Clips.Count);

    /// <summary>Raised on the UI thread when an archive's catalogue is ready.</summary>
    public event Action<AnimationCatalogue>? CatalogueReady;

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

    /// <summary>Catalogues an archive's clips in the background (or takes them from the cache).</summary>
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

    /// <summary>Forgets a closed archive's clips.</summary>
    public void RemoveArchive(string path)
    {
        path = Path.GetFullPath(path);
        bool removed;
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            removed = _done.Remove(path);
            _dictionaries.Clear();
        }

        if (removed)
        {
            Publish();
        }
    }

    /// <summary>The catalogue of an archive, once ready.</summary>
    public AnimationCatalogue? CatalogueOf(string archivePath)
    {
        lock (_gate)
        {
            return _done.TryGetValue(Path.GetFullPath(archivePath), out var done) ? done.Catalogue : null;
        }
    }

    /// <summary>Every clip of every catalogue that fits the skeleton, best first.</summary>
    public IReadOnlyList<CatalogueMatch> Match(Skeleton skeleton, string? modelName) => AnimationCatalogue.Match(Catalogues, skeleton, modelName);

    /// <summary>Reads a clip dictionary of a catalogued archive (the last few are kept).</summary>
    /// <exception cref="InvalidDataException">It cannot be read.</exception>
    public ClipDictionary ReadDictionary(AnimationCatalogue catalogue, long entryOffset)
    {
        (FileByteSource source, ArchiveIndex index) = SourceOf(catalogue.ArchivePath)
            ?? throw new InvalidDataException($"{Path.GetFileName(catalogue.ArchivePath)} is no longer open.");
        lock (_gate)
        {
            for (LinkedListNode<((string, long) Key, ClipDictionary Dictionary)>? node = _dictionaries.First; node is not null; node = node.Next)
            {
                if (node.Value.Key == (catalogue.ArchivePath, entryOffset))
                {
                    _dictionaries.Remove(node);
                    _dictionaries.AddFirst(node);
                    return node.Value.Dictionary;
                }
            }
        }

        ArchiveEntry entry = index.Entries.FirstOrDefault(e => e.Offset == entryOffset)
            ?? throw new InvalidDataException($"There is no entry at 0x{entryOffset:X}.");
        ClipDictionary dictionary;
        try
        {
            dictionary = ClipDictionary.Read(ClipDictionary.Assemble(source, index, entry));
        }
        catch (ObjectDisposedException)
        {
            throw new InvalidDataException($"{Path.GetFileName(catalogue.ArchivePath)} was closed.");
        }

        lock (_gate)
        {
            _dictionaries.AddFirst(((catalogue.ArchivePath, entryOffset), dictionary));
            while (_dictionaries.Count > KeptDictionaries)
            {
                _dictionaries.RemoveLast();
            }
        }

        return dictionary;
    }

    public void Dispose() => _disposed.Cancel();

    private (FileByteSource Source, ArchiveIndex Index)? SourceOf(string archivePath)
    {
        lock (_gate)
        {
            return _done.TryGetValue(Path.GetFullPath(archivePath), out var done) ? (done.Source, done.Index) : null;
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
            Post(() =>
            {
                IsBuilding = true;
                Progress = 0;
                StatusText = $"Finding clips in {name}…";
            });
            var progress = new Progress<CatalogueProgress>(p => Post(() =>
            {
                Progress = p.Total == 0 ? 100 : 100.0 * p.Done / p.Total;
                StatusText = $"Finding clips in {name}: {p.Done:N0} of {p.Total:N0} resources";
            }));
            try
            {
                AnimationCatalogue catalogue = AnimationCatalogueCache.LoadOrBuild(next.Source, next.Index, cache, out _, progress, _disposed.Token);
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

    private void Publish(AnimationCatalogue? ready = null)
    {
        AnimationCatalogue[] all;
        lock (_gate)
        {
            all = [.. _done.Values.Select(d => d.Catalogue).OrderBy(c => c.ArchivePath, StringComparer.OrdinalIgnoreCase)];
        }

        Post(() =>
        {
            Catalogues = all;
            OnPropertyChanged(nameof(ClipCount));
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
