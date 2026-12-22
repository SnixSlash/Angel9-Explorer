using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Media;
using Angel9.Formats.Naming;

namespace Angel9.App.ViewModels;

/// <summary>
/// Names for the game's sounds: once an archive with AWC containers and an audio config
/// (audio.rpf) is scanned, its names are built in the background from it and data.rpf (found
/// beside it or in a folder above), or read from the cache, which takes a few milliseconds.
/// </summary>
/// <param name="cacheDirectory">Where built names are kept between runs; null to keep nothing.</param>
public sealed partial class AudioLibraryViewModel(string? cacheDirectory) : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _disposed = new();
    private readonly Lock _gate = new();
    private SynchronizationContext? _ui = SynchronizationContext.Current;
    private Task _worker = Task.CompletedTask;

    /// <summary>Uses the cache in its default folder.</summary>
    public AudioLibraryViewModel()
        : this(Path.Combine(AppDataFolder.Root, "audio-cache"))
    {
    }

    /// <summary>The names of the audio archive read last; null until one is ready.</summary>
    [ObservableProperty]
    public partial AudioNames? Names { get; private set; }

    [ObservableProperty]
    public partial bool IsBuilding { get; private set; }

    /// <summary>What is being done, for the status bar; empty when idle.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Raised on the UI thread with the archive's path when its names are ready.</summary>
    public event Action<string, AudioNames>? NamesReady;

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

    /// <summary>True for an archive whose names can be built: AWC containers, with metadata before the first.</summary>
    public static bool IsAudioArchive(ArchiveIndex index)
    {
        long first = index.Entries.Where(e => e.Kind == FileKind.Audio).Select(e => e.Offset).DefaultIfEmpty(-1).Min();
        return first > 0 && index.Entries.Any(e => e.Offset < first && e.Kind is not (FileKind.Audio or FileKind.Video));
    }

    /// <summary>Builds (or reads from the cache) the names of an audio archive in the background.</summary>
    /// <param name="source">The open archive; it must stay open until it is removed.</param>
    public void AddArchive(FileByteSource source, ArchiveIndex index)
    {
        if (!IsAudioArchive(index))
        {
            return;
        }

        _ui ??= SynchronizationContext.Current;
        string path = Path.GetFullPath(source.Path);
        lock (_gate)
        {
            Task previous = _worker;
            _worker = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await BuildAsync(path, source, index).ConfigureAwait(false);
            });
        }
    }

    public void Dispose()
    {
        _disposed.Cancel();
        _disposed.Dispose();
    }

    /// <summary>The folder holding data.rpf: the archive's own, or one of the three above it.</summary>
    public static string? FindDataArchive(string archivePath)
    {
        string? folder = Path.GetDirectoryName(archivePath);
        for (int up = 0; up < 4 && folder is not null; up++, folder = Path.GetDirectoryName(folder))
        {
            string candidate = Path.Combine(folder, "data.rpf");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task BuildAsync(string path, FileByteSource source, ArchiveIndex index)
    {
        CancellationToken cancel;
        try
        {
            cancel = _disposed.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Post(() =>
        {
            IsBuilding = true;
            StatusText = "Naming sounds…";
        });
        AudioNames? names = null;
        try
        {
            string? dataPath = FindDataArchive(path);
            string? cacheFile = cacheDirectory is null ? null : Path.Combine(cacheDirectory, CacheKey(path, dataPath) + ".json");
            names = cacheFile is null ? null : AudioNames.Load(cacheFile);
            if (names is null)
            {
                using FileByteSource? data = dataPath is null ? null : new FileByteSource(dataPath);
                ArchiveIndex? dataIndex = data is null ? null : ArchiveIndexer.Load(data, new ScanCache(ScanCache.DefaultDirectory), cancellationToken: cancel, namer: new ContentNamer()).Index;
                var progress = new Progress<string>(text => Post(() => StatusText = text));
                names = await Task.Run(() => AudioNames.Build(source, index, data, dataIndex, progress, cancel), cancel).ConfigureAwait(false);
                if (cacheFile is not null)
                {
                    names.Save(cacheFile);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
            names = null;
        }

        AudioNames? done = names;
        Post(() =>
        {
            IsBuilding = false;
            StatusText = string.Empty;
            if (done is not null)
            {
                Names = done;
                NamesReady?.Invoke(path, done);
            }
        });
    }

    /// <summary>A file name for the names of this audio archive and data.rpf as they are now.</summary>
    private static string CacheKey(string audioPath, string? dataPath)
    {
        string key = $"{AudioNames.Version}|{audioPath.ToUpperInvariant()}|{FileStamp.Of(audioPath)}|{dataPath?.ToUpperInvariant()}|{(dataPath is null ? default : FileStamp.Of(dataPath))}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
    }

    private void Post(Action action)
    {
        if (_ui is { } ui)
        {
            ui.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }
}
