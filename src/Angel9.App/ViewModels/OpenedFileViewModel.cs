using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.Controls;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Inspection;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Characters;
using Angel9.Formats.Export;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>One labelled value in the details pane.</summary>
public sealed record PropertyRow(string Label, string Value);

/// <summary>The tabs under the entry list, in order.</summary>
public enum PreviewTab
{
    Hex,
    Text,
    Textures,
    Model,
    Media,
    Script,
    Details,
}

/// <summary>An open file: its entries, the current filter, sort and selection, and what the previews show.</summary>
public sealed partial class OpenedFileViewModel : ObservableObject, IDisposable
{
    private const int MaxChunkRows = 64;

    /// <summary>Labels entries from their content while scanning.</summary>
    private static readonly ContentNamer Namer = new();

    /// <summary>One scan at a time: several large archives scanned at once compete for the disk.</summary>
    private static readonly SemaphoreSlim ScanGate = new(1, 1);

    private readonly ProbeResult _probe;
    private readonly IByteSource _source;

    // The file itself; null for a set of pools, which has no single file.
    private readonly FileByteSource? _file;

    // Opens the textures of a pool, or of a set of pools.
    private readonly Func<CancellationToken, ITextureSource> _openTextures;
    private readonly CancellationTokenSource _closing = new();
    private readonly bool _offerTextures = true;
    private readonly int _poolCount;
    private readonly ScanCache? _cache;
    private EntryRowViewModel[] _sortedEntries = [];
    private DateTime? _scannedAtUtc;
    private bool _fromCache;
    private CancellationTokenSource? _busyCancellation;
    private bool _disposed;
    private int _sortVersion;

    // What the hex view and the text preview were last set up for.
    private (ArchiveEntry? Entry, bool Stored)? _shown;
    private bool _textStale = true;
    private bool _forceText;
    private int _textVersion;
    private bool _texturesStale = true;
    private bool _modelStale = true;
    private bool _mediaStale = true;

    // The preview tab follows the selection (a model opens the Model tab) until the user picks
    // Hex or Details, and again once they pick a content tab.
    private bool _followContent = true;
    private bool _settingTab;
    private int _modelVersion;
    private int _texturesVersion;
    private ITextureSource? _poolSource;
    private Task<ITextureSource>? _poolOpening;
    private NameDictionary _names = NameDictionary.Empty;
    private TextureLibrary _textures = new();

    /// <summary>Metadata larger than this is not decoded for the Text tab.</summary>
    private const long MaxMetadataBytes = 16 << 20;

    /// <param name="cache">Where scan results are kept between runs; null to always scan.</param>
    /// <param name="offerTextures">Offer the file's textures to models; false for a pool models already look in.</param>
    public OpenedFileViewModel(ProbeResult probe, FileByteSource source, ScanCache? cache = null, bool offerTextures = true)
        : this(probe, source, source, cache, _ => TexturePool.Open(source), offerTextures, poolCount: 1, name: null)
    {
    }

    private OpenedFileViewModel(ProbeResult probe, IByteSource source, FileByteSource? file, ScanCache? cache, Func<CancellationToken, ITextureSource> openTextures, bool offerTextures, int poolCount, string? name)
    {
        _probe = probe;
        _source = source;
        _file = file;
        _cache = cache;
        _openTextures = openTextures;
        _offerTextures = offerTextures;
        _poolCount = poolCount;
        Path = probe.Path;
        Name = name ?? System.IO.Path.GetFileName(probe.Path);
        Summary = BuildSummary();
        StatusText = $"{Name}: {Summary}";
        Refresh();

        // A texture pool has no entries; its textures are what there is to see.
        if (probe.Kind == FileKind.TexturePool)
        {
            PreviewTabIndex = (int)PreviewTab.Textures;
        }

        ModelPreview.Textures = _textures;
        ModelPreview.FindSkeleton = (model, cancellation) =>
        {
            ArchiveIndex? index = Index;
            string? label = _modelLabel;
            return index is null ? Task.FromResult<FoundSkeleton?>(null) : Task.Run(() => SkeletonFinder.Find(_source, index, label, model, cancellation), cancellation);
        };
        ModelPreview.Archive = () => Index is { } shown ? (_source, shown) : null;
        AddToTextures();
    }

    // The label of the entry the Model tab shows, to find a skeleton named like it.
    private string? _modelLabel;

    /// <summary>The clips of every open archive; the Model tab lists those that fit its skeleton.</summary>
    public AnimationCatalogueViewModel? Animations
    {
        get => ModelPreview.Animations;
        set => ModelPreview.Animations = value;
    }

    /// <summary>
    /// Names and types this archive's clip dictionaries from its catalogue (in memory only: the
    /// scan cannot tell them apart, and the scan cache stays as it is).
    /// </summary>
    public void ApplyCatalogue(AnimationCatalogue catalogue)
    {
        if (Index is null || catalogue.Dictionaries.Count == 0 || !string.Equals(System.IO.Path.GetFullPath(Path), catalogue.ArchivePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        EntryRowViewModel? selected = SelectedEntry;
        EntryRowViewModel? reselect = null;
        EntryRowViewModel[] rows = [.. _sortedEntries];
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].Entry.Content != ContentKind.ClipDictionary && catalogue.DictionaryAt(rows[i].Entry.Offset) is { } dictionary)
            {
                var row = new EntryRowViewModel(rows[i].Entry.Relabel(dictionary.Name, ContentKind.ClipDictionary));
                reselect = ReferenceEquals(rows[i], selected) ? row : reselect;
                rows[i] = row;
            }
        }

        _sortVersion++;
        _sortedEntries = rows;
        BuildCategories(rows.Select(r => r.Entry));
        Refresh();
        if (reselect is not null && VisibleEntries.Contains(reselect))
        {
            SelectedEntry = reselect;
        }
    }

    /// <summary>
    /// Several pools shown as one texture set (a category of a game's pools, or all of them).
    /// Its textures are read when first shown; it has no bytes of its own to show.
    /// </summary>
    /// <param name="path">What the set stands for, such as the folder its pools are in.</param>
    public static OpenedFileViewModel ForPoolSet(string name, string path, IReadOnlyList<(string Path, string Name)> pools)
    {
        long bytes = pools.Sum(pool => new FileInfo(pool.Path).Length);
        var probe = new ProbeResult(path, bytes, FileKind.TexturePool, null);
        return new OpenedFileViewModel(probe, new MemoryByteSource(ReadOnlyMemory<byte>.Empty), null, null, cancellation => TextureSetSource.Open(pools, cancellation), offerTextures: false, pools.Count, name);
    }

    public bool IsPoolSet => _file is null;

    /// <summary>Offers this file's textures to models: a pool's at once, an archive's once it has been scanned.</summary>
    private void AddToTextures()
    {
        if (_disposed || !_offerTextures)
        {
            return;
        }

        if (_probe.Kind == FileKind.TexturePool)
        {
            IByteSource source = _source;
            string name = Name;
            _textures.AddLater(this, name, (_, _) => new SourceTextureLookup(TexturePool.Open(source), name));
        }
        else if (Index is { } index)
        {
            IByteSource source = _source;
            string name = Name;
            _textures.AddLater(this, name, (progress, cancellation) => ArchiveTextureIndex.Build(source, index, name, progress, cancellation));
        }
    }

    public TexturePreviewViewModel TexturePreview { get; } = new();

    /// <summary>Known names, used to name hashes in metadata and textures. Changing it redraws what uses it.</summary>
    public NameDictionary Names
    {
        get => _names;
        set
        {
            if (ReferenceEquals(_names, value))
            {
                return;
            }

            _names = value;
            ModelPreview.Names = value;
            _textStale = true;
            _modelStale = true;

            // Listed textures are renamed where they are, keeping the selection and the previews.
            if (TexturePreview.HasTextures)
            {
                TexturePreview.Rename(value);
            }
            else
            {
                TexturePreview.Names = value;
                _texturesStale = true;
            }

            if (PreviewTabIndex == (int)PreviewTab.Text)
            {
                _ = LoadTextAsync();
            }
            else if (PreviewTabIndex == (int)PreviewTab.Textures && _texturesStale)
            {
                TexturesLoading = LoadTexturesAsync();
            }
            else if (PreviewTabIndex == (int)PreviewTab.Model)
            {
                ModelLoading = LoadModelAsync();
            }
        }
    }

    public ModelPreviewViewModel ModelPreview { get; } = new();

    /// <summary>Which models use which textures, shared by every open file; null for none.</summary>
    public TextureUsageViewModel? Usage
    {
        get => TexturePreview.Usage;
        set
        {
            TexturePreview.Usage = value;
            ModelPreview.Usage = value;
        }
    }

    /// <summary>Raised on the UI thread each time a scan (or the cache) gives the archive its entries.</summary>
    public event EventHandler? Scanned;

    /// <summary>The archive's file, open while this is; null for a set of pools.</summary>
    internal FileByteSource? FileSource => _disposed ? null : _file;

    /// <summary>Finishes once the first scan has given the archive its entries (or failed).</summary>
    public Task WhenScanned => _scanned.Task;

    private readonly TaskCompletionSource _scanned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Selects the entry that starts at <paramref name="offset"/>, widening the category and
    /// clearing the filter if they hide it. Returns its row, or null if there is no such entry.
    /// </summary>
    public EntryRowViewModel? SelectEntryAt(long offset)
    {
        EntryRowViewModel? row = _sortedEntries.FirstOrDefault(r => r.Entry.Offset == offset);
        if (row is null)
        {
            return null;
        }

        if (Category is { } category && category != row.Entry.Category)
        {
            Category = row.Entry.Category;
        }

        if (!VisibleEntries.Contains(row))
        {
            FilterText = string.Empty;
        }

        SelectedEntry = row;
        return row;
    }

    /// <summary>Shows a tab and waits until it has loaded what the selection holds.</summary>
    public async Task ShowTabAsync(PreviewTab tab)
    {
        if (PreviewTabIndex != (int)tab)
        {
            PreviewTabIndex = (int)tab;
        }
        else if (tab == PreviewTab.Textures && _texturesStale)
        {
            TexturesLoading = LoadTexturesAsync();
        }
        else if (tab == PreviewTab.Model && _modelStale)
        {
            ModelLoading = LoadModelAsync();
        }

        await (tab switch
        {
            PreviewTab.Textures => TexturesLoading,
            PreviewTab.Model => ModelLoading,
            PreviewTab.Script => ScriptLoading,
            _ => Task.CompletedTask,
        });
    }

    /// <summary>
    /// Where models look for textures they do not embed. Shared by every open file: an archive
    /// adds its texture dictionaries once scanned, a pool its textures; both are indexed only
    /// once a model needs them.
    /// </summary>
    public TextureLibrary Textures
    {
        get => _textures;
        set
        {
            if (ReferenceEquals(_textures, value))
            {
                return;
            }

            _textures.Remove(this);
            _textures = value;
            ModelPreview.Textures = value;
            AddToTextures();
        }
    }

    /// <summary>Finishes when the Model tab has loaded what the selection holds.</summary>
    public Task ModelLoading { get; private set; } = Task.CompletedTask;

    /// <summary>Finishes when the Media tab has loaded what the selection holds.</summary>
    public Task MediaLoading { get; private set; } = Task.CompletedTask;

    public MediaPreviewViewModel MediaPreview { get; } = new();

    /// <summary>Finishes when the Textures tab has loaded what the selection holds.</summary>
    public Task TexturesLoading { get; private set; } = Task.CompletedTask;

    public string Path { get; }

    public string Name { get; }

    public bool IsArchive => _probe.Kind == FileKind.Archive;

    public ArchiveIndex? Index { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial double BusyProgress { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>The sidebar's groups for this file, with how many entries each holds; empty ones are left out.</summary>
    public ObservableCollection<CategoryNodeViewModel> Categories { get; } = [];

    /// <summary>Only entries of this category are listed; null for all.</summary>
    [ObservableProperty]
    public partial EntryCategory? Category { get; set; }

    /// <summary>What the list shows: "All entries" or the category's name.</summary>
    public string ScopeTitle => Category?.DisplayName() ?? (IsArchive ? "All entries" : IsPoolSet ? $"{_poolCount:N0} texture pools" : _probe.Kind.DisplayName());

    /// <summary>A short tag for the file's kind in the sidebar.</summary>
    public string Badge => _probe.Kind switch
    {
        FileKind.Archive => "RPF",
        FileKind.TexturePool => IsPoolSet ? "POOLS" : "POOL",
        _ => "FILE",
    };

    /// <summary>The folder the last export or extraction wrote to, so it can be opened; null when there is none.</summary>
    [ObservableProperty]
    public partial string? ResultFolder { get; set; }

    /// <summary>The file's categories show in the sidebar.</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial IReadOnlyList<EntryRowViewModel> VisibleEntries { get; set; } = [];

    [ObservableProperty]
    public partial EntryRowViewModel? SelectedEntry { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = string.Empty;

    /// <summary>Shown in place of the list when it has nothing to show.</summary>
    [ObservableProperty]
    public partial string EmptyText { get; set; } = string.Empty;

    public EntrySortColumn SortColumn { get; private set; } = EntrySortColumn.Offset;

    public bool SortDescending { get; private set; }

    public string NameHeader => Header("Name", EntrySortColumn.Name);

    public string KindHeader => Header("Type", EntrySortColumn.Kind);

    public string SizeHeader => Header("Size", EntrySortColumn.Size);

    public string StoredHeader => Header("Stored", EntrySortColumn.Stored);

    public string OffsetHeader => Header("Offset", EntrySortColumn.Offset);

    public string ChunksHeader => Header("Chunks", EntrySortColumn.Chunks);

    [ObservableProperty]
    public partial int PreviewTabIndex { get; set; }

    [ObservableProperty]
    public partial IByteSource? HexSource { get; set; }

    [ObservableProperty]
    public partial double HexTopLine { get; set; }

    [ObservableProperty]
    public partial string HexCaption { get; set; } = string.Empty;

    /// <summary>Show the selected entry's bytes as they sit in the archive instead of decoded.</summary>
    [ObservableProperty]
    public partial bool ShowStored { get; set; }

    [ObservableProperty]
    public partial long HexCaret { get; set; }

    [ObservableProperty]
    public partial long HexAnchor { get; set; }

    /// <summary>The selected entry's bytes when it is shown inside the whole file.</summary>
    [ObservableProperty]
    public partial long HexHighlightStart { get; set; }

    [ObservableProperty]
    public partial long HexHighlightLength { get; set; }

    [ObservableProperty]
    public partial bool InspectBigEndian { get; set; }

    /// <summary>The bytes at the start of the hex selection, read as numbers.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> Inspector { get; set; } = [];

    [ObservableProperty]
    public partial string SelectionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PreviewText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PreviewCaption { get; set; } = string.Empty;

    /// <summary>The previewed data does not look like text, but can be shown as text on request.</summary>
    [ObservableProperty]
    public partial bool CanShowTextAnyway { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> Details { get; set; } = [];

    /// <summary>
    /// Gets the entries, from the scan cache when it has them for this version of the file.
    /// If a scan is already under way, returns that scan (so awaiting it waits until the list
    /// is filled); does nothing if another operation is running.
    /// </summary>
    /// <param name="rescan">Scan even if the cache has the entries.</param>
    public Task ScanAsync(bool rescan = false)
    {
        if (!_scanning.IsCompleted)
        {
            return _scanning;
        }

        return _scanning = ScanOnceAsync(rescan);
    }

    private Task _scanning = Task.CompletedTask;

    private async Task ScanOnceAsync(bool rescan)
    {
        if (!IsArchive || !TryBegin(out CancellationToken cancellation))
        {
            return;
        }

        StatusText = $"Waiting for another scan to finish before {Name}…";
        Refresh();
        try
        {
            await ScanGate.WaitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            End($"{Name}: not scanned (stopped before it started).");
            _scanned.TrySetResult();
            return;
        }

        StatusText = rescan || _cache is null ? $"Scanning {Name}…" : $"Opening {Name}…";
        var progress = new Progress<CarveProgress>(p =>
        {
            if (IsBusy)
            {
                // The bar and the text show the same stage: walking the file, then naming what it holds.
                BusyProgress = 100.0 * p.Fraction;
                StatusText = p.Stage == CarveStage.Naming
                    ? $"Naming the entries of {Name}: {p.Done:N0} of {p.Total:N0}"
                    : $"Scanning {Name}: {BusyProgress:0}% of {Format.Size(p.Length)}, {p.EntryCount:N0} streams found";
            }
        });

        EntrySortColumn column = SortColumn;
        bool descending = SortDescending;
        try
        {
            (IndexResult result, EntryRowViewModel[] rows) = await Task.Run(() =>
            {
                IndexResult loaded = ArchiveIndexer.Load(_file!, _cache, rescan, progress: progress, cancellationToken: cancellation, namer: Namer);
                EntryRowViewModel[] rows = [.. loaded.Index.Entries.Select(entry => new EntryRowViewModel(entry))];
                EntrySorter.Sort(rows, row => row.Entry, column, descending);
                return (loaded, rows);
            });

            ArchiveIndex index = result.Index;
            Index = index;
            AddToTextures();
            FindCharacters(index);
            FindScripts(index);
            _fromCache = result.FromCache;
            _scannedAtUtc = result.CachedAtUtc ?? DateTime.UtcNow;
            _sortVersion++; // a sort started meanwhile worked on the old entries
            _sortedEntries = rows;
            SelectedEntry = null;
            BuildCategories(index.Entries);
            Scanned?.Invoke(this, EventArgs.Empty);
            _scanned.TrySetResult();

            string found = $"{index.Entries.Count:N0} entries";
            End(result.FromCache
                ? $"{Name}: {found}, from the scan cache (scanned {_scannedAtUtc.Value.ToLocalTime():g})."
                : index.IsComplete
                    ? $"{Name}: {found} found by scanning."
                    : $"{Name}: scan stopped early, {found} found so far.");

            if (column != SortColumn || descending != SortDescending)
            {
                await SortAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            End($"Could not scan {Name}: {ex.Message}");
        }
        finally
        {
            ScanGate.Release();
            _scanned.TrySetResult();
        }
    }

    private void BuildCategories(IEnumerable<ArchiveEntry> entries)
    {
        int[] counts = new int[Enum.GetValues<EntryCategory>().Length];
        foreach (ArchiveEntry entry in entries)
        {
            counts[(int)entry.Category]++;
        }

        Categories.Clear();
        foreach (EntryCategory category in Enum.GetValues<EntryCategory>())
        {
            if (counts[(int)category] > 0)
            {
                Categories.Add(new CategoryNodeViewModel(this, category, counts[(int)category]));
            }
        }

        // A category that is now empty would hide everything.
        if (Category is { } shown && counts[(int)shown] == 0)
        {
            Category = null;
        }
    }

    /// <summary>Writes every texture the Textures tab shows (after its filter), one file each. Does nothing if another operation is running.</summary>
    public async Task ExportTexturesAsync(string directory, ExportOptions options)
    {
        if (TexturePreview.Source is not { } source || TexturePreview.Visible.Count == 0 || !TryBegin(out CancellationToken cancellation))
        {
            return;
        }

        TextureInfo[] textures = [.. TexturePreview.Visible.Select(row => row.Info)];

        // Files are named as the tab names the textures (in a set of pools, by pool and index).
        var shownNames = new Dictionary<TextureInfo, string>(ReferenceEqualityComparer.Instance);
        foreach (TextureRowViewModel row in TexturePreview.Visible)
        {
            shownNames[row.Info] = row.Name;
        }

        NameDictionary names = Names;
        StatusText = $"Exporting {textures.Length:N0} textures…";
        var progress = new Progress<ExtractProgress>(p =>
        {
            if (IsBusy)
            {
                BusyProgress = 100.0 * p.Completed / Math.Max(1, p.Total);
                StatusText = $"Exporting textures: {p.Completed:N0} of {p.Total:N0}…";
            }
        });

        try
        {
            ExportResult result = await Task.Run(() => EntryExporter.ExportTextures(
                source, textures, directory, options, texture => shownNames.TryGetValue(texture, out string? shown) ? shown : TextureNames.Display(texture, names), progress, cancellation));
            string text = $"{result.Files:N0} textures written to {directory}";
            if (result.Skipped > 0)
            {
                text += $", {result.Skipped:N0} skipped (already there)";
            }

            if (result.Failed > 0)
            {
                text += $", {result.Failed:N0} could not be read ({result.Errors[0]})";
            }

            End(result.Cancelled ? $"Stopped. {text}." : $"{text}.");
            ResultFolder = directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            End($"Could not export: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes entries out as models, images, XML or raw data (see <see cref="EntryExporter"/>).
    /// Does nothing if another operation is running.
    /// </summary>
    public async Task ExportAsync(IReadOnlyList<ArchiveEntry> entries, string directory, ExportOptions options)
    {
        if (entries.Count == 0 || Index is not { } index || !TryBegin(out CancellationToken cancellation))
        {
            return;
        }

        StatusText = $"Exporting {entries.Count:N0} entries…";
        var progress = new Progress<ExtractProgress>(p =>
        {
            if (IsBusy)
            {
                BusyProgress = 100.0 * p.Completed / Math.Max(1, p.Total);
                StatusText = $"Exporting {p.Completed:N0} of {p.Total:N0}…";
            }
        });

        options = options with { Names = Names, TextureLookup = _textures };
        try
        {
            ExportResult result = await Task.Run(() => EntryExporter.Export(_source, index, entries, directory, options, progress, cancellation));
            string text = $"{result.Files:N0} files written for {result.Entries:N0} entries to {directory}";
            if (result.Skipped > 0)
            {
                text += $", {result.Skipped:N0} skipped (already there)";
            }

            if (result.Failed > 0)
            {
                text += $", {result.Failed:N0} failed ({result.Errors[0]})";
            }

            End(result.Cancelled ? $"Stopped. {text}." : $"{text}.");
            ResultFolder = directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            End($"Could not export: {ex.Message}");
        }
    }

    /// <summary>
    /// Sorts the list by <paramref name="column"/>, or reverses it if it is already sorted
    /// by that column. Sorting runs in the background; the list changes when it is done.
    /// </summary>
    public Task SortByAsync(EntrySortColumn column)
    {
        SortDescending = column == SortColumn && !SortDescending;
        SortColumn = column;
        foreach (string header in (string[])[nameof(NameHeader), nameof(KindHeader), nameof(SizeHeader), nameof(StoredHeader), nameof(OffsetHeader), nameof(ChunksHeader)])
        {
            OnPropertyChanged(header);
        }

        return SortAsync();
    }

    /// <summary>
    /// Collects candidate names from every entry, in the background. Returns null if
    /// another operation is running or the file has no entries.
    /// </summary>
    public async Task<SortedSet<string>?> HarvestNamesAsync()
    {
        if (Index is not { } index || !TryBegin(out CancellationToken cancellation))
        {
            return null;
        }

        StatusText = $"Harvesting names from {Name}…";
        var progress = new Progress<ExtractProgress>(p =>
        {
            if (IsBusy)
            {
                BusyProgress = 100.0 * p.Completed / Math.Max(1, p.Total);
                StatusText = $"Harvesting names: {p.Completed:N0} of {p.Total:N0} entries…";
            }
        });

        try
        {
            SortedSet<string> names = await Task.Run(() => NameStore.Harvest(_source, index.Entries, progress: progress, cancellationToken: cancellation));
            End($"{names.Count:N0} candidate names found in {Name}.");
            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            End($"Could not harvest names: {ex.Message}");
            return null;
        }
    }

    /// <summary>Extracts entries to a folder. Does nothing if another operation is running.</summary>
    public async Task ExtractAsync(IReadOnlyList<ArchiveEntry> entries, string directory)
    {
        if (entries.Count == 0 || !TryBegin(out CancellationToken cancellation))
        {
            return;
        }

        StatusText = $"Extracting {entries.Count:N0} entries…";
        var progress = new Progress<ExtractProgress>(p =>
        {
            if (IsBusy)
            {
                BusyProgress = 100.0 * p.Completed / Math.Max(1, p.Total);
                StatusText = $"Extracting {p.Completed:N0} of {p.Total:N0}…";
            }
        });

        try
        {
            ExtractSummary summary = await Task.Run(
                () => EntryExtractor.Extract(_source, entries, directory, overwrite: false, progress, cancellation));
            string result = $"{summary.Extracted:N0} extracted to {directory}";
            if (summary.Skipped > 0)
            {
                result += $", {summary.Skipped:N0} skipped (already there)";
            }

            if (summary.Failed > 0)
            {
                result += $", {summary.Failed:N0} failed ({summary.Errors[0]})";
            }

            End(summary.Cancelled ? $"Stopped. {result}." : $"{result}.");
            ResultFolder = directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            End($"Could not extract: {ex.Message}");
        }
    }

    /// <summary>Decodes the previewed data as text even though it does not look like text.</summary>
    public Task ShowTextAnywayAsync()
    {
        _forceText = true;
        _textStale = true;
        return LoadTextAsync();
    }

    public void CancelBusy() => _busyCancellation?.Cancel();

    public void Dispose()
    {
        _disposed = true;
        MediaPreview.Close(); // stops playing before the file closes
        _textures.Remove(this); // before the file closes: models stop looking here
        Usage = null;
        _scanned.TrySetResult();

        // A pool (or a set of pools) still being opened on another thread opens files of its own:
        // stop it and wait, so that every file is closed when this returns.
        _closing.Cancel();
        if (_poolOpening is { IsCompleted: false } opening)
        {
            try
            {
                opening.Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException)
            {
                // Stopped part way; it closed what it had opened.
            }
        }

        if (_poolOpening is { IsCompletedSuccessfully: true } opened)
        {
            _poolSource ??= opened.Result;
        }

        if (IsBusy)
        {
            // The running operation still reads the file; it closes it when it stops.
            CancelBusy();
        }
        else
        {
            CloseSource();
        }
    }

    private void CloseSource()
    {
        (_source as IDisposable)?.Dispose();
        (_poolSource as IDisposable)?.Dispose();
    }

    partial void OnFilterTextChanged(string value) => Refresh();

    partial void OnSummaryChanged(string value) => OnPropertyChanged(nameof(AccessibleName));

    partial void OnCategoryChanged(EntryCategory? value)
    {
        OnPropertyChanged(nameof(ScopeTitle));
        Refresh();
    }

    partial void OnSelectedEntryChanged(EntryRowViewModel? value)
    {
        if (value is not null && _followContent)
        {
            ShowTabFor(value.Entry);
        }

        RefreshSelection();
    }

    /// <summary>Shows the selected entry in the tab that suits it, and follows the selection again from then on.</summary>
    public void ShowBestTab()
    {
        if (SelectedEntry is { } row)
        {
            int before = PreviewTabIndex;
            ShowTabFor(row.Entry);
            if (before != PreviewTabIndex)
            {
                // The selection did not change, so nothing else loads the new tab.
                OnPreviewTabIndexChanged(PreviewTabIndex);
            }
        }

        _followContent = true;
    }

    /// <summary>Switches to the tab that shows what <paramref name="entry"/> is, without loading the old selection there.</summary>
    private void ShowTabFor(ArchiveEntry entry)
    {
        var current = (PreviewTab)PreviewTabIndex;
        PreviewTab best = entry.Category switch
        {
            // A model's own textures can stay in view while moving between models.
            EntryCategory.Models => current == PreviewTab.Textures ? PreviewTab.Textures : PreviewTab.Model,
            EntryCategory.Animations or EntryCategory.Characters => PreviewTab.Model,
            EntryCategory.Collisions or EntryCategory.Navigation => PreviewTab.Model,
            EntryCategory.Textures => PreviewTab.Textures,
            EntryCategory.Metadata or EntryCategory.Text => PreviewTab.Text,
            EntryCategory.AudioVideo => PreviewTab.Media,
            EntryCategory.Scripts => PreviewTab.Script,
            _ => PreviewTab.Hex,
        };

        _settingTab = true;
        try
        {
            PreviewTabIndex = (int)best;
        }
        finally
        {
            _settingTab = false;
        }
    }

    partial void OnShowStoredChanged(bool value) => RefreshSelection();

    partial void OnHexSourceChanged(IByteSource? value) => UpdateInspector();

    partial void OnHexCaretChanged(long value) => UpdateInspector();

    partial void OnHexAnchorChanged(long value) => UpdateInspector();

    partial void OnInspectBigEndianChanged(bool value) => UpdateInspector();

    partial void OnPreviewTabIndexChanged(int value)
    {
        if (_settingTab)
        {
            return; // following the selection; RefreshSelection loads the new entry
        }

        // Picking Hex or Details by hand keeps it while moving through entries.
        _followContent = (PreviewTab)value is PreviewTab.Text or PreviewTab.Textures or PreviewTab.Model or PreviewTab.Media or PreviewTab.Script;
        if (value == (int)PreviewTab.Text)
        {
            _ = LoadTextAsync();
        }
        else if (value == (int)PreviewTab.Textures)
        {
            TexturesLoading = LoadTexturesAsync();
        }
        else if (value == (int)PreviewTab.Model)
        {
            ModelLoading = LoadModelAsync();
        }
        else if (value == (int)PreviewTab.Media)
        {
            MediaLoading = LoadMediaAsync();
        }
        else if (value == (int)PreviewTab.Script)
        {
            ScriptLoading = LoadScriptAsync();
        }
    }

    private string Header(string title, EntrySortColumn column) =>
        column != SortColumn ? title : $"{title} {(SortDescending ? "↓" : "↑")}";

    private async Task SortAsync()
    {
        int version = ++_sortVersion;
        EntrySortColumn column = SortColumn;
        bool descending = SortDescending;
        EntryRowViewModel[] rows = [.. _sortedEntries];
        await Task.Run(() => EntrySorter.Sort(rows, row => row.Entry, column, descending));
        if (version != _sortVersion || _disposed)
        {
            return; // superseded by a newer sort or scan
        }

        _sortedEntries = rows;
        Refresh();
    }

    private bool TryBegin(out CancellationToken cancellation)
    {
        cancellation = default;
        if (IsBusy || _disposed)
        {
            return false;
        }

        _busyCancellation = new CancellationTokenSource();
        cancellation = _busyCancellation.Token;
        BusyProgress = 0;
        IsBusy = true;
        return true;
    }

    private void End(string status)
    {
        IsBusy = false;
        _busyCancellation?.Dispose();
        _busyCancellation = null;
        if (_disposed)
        {
            CloseSource();
            return;
        }

        StatusText = status;
        Summary = BuildSummary();
        Refresh();
    }

    /// <summary>Re-applies the filter and rebuilds everything derived from it.</summary>
    private void Refresh()
    {
        EntryRowViewModel? selected = SelectedEntry;
        EntryQuery query = EntryQuery.Parse(FilterText);
        EntryCategory? category = Category;
        bool Shown(ArchiveEntry entry) => (category is null || entry.Category == category) && query.Matches(entry);
        VisibleEntries = query.IsEmpty && category is null ? _sortedEntries : [.. _sortedEntries.Where(row => Shown(row.Entry))];

        // Replacing the list clears the selection; put it back if the entry is still shown.
        SelectedEntry = selected is not null && Shown(selected.Entry) && Index is not null ? selected : null;

        if (Index is null)
        {
            CountText = string.Empty;
            EmptyText = IsBusy
                ? "Scanning…"
                : IsArchive ? string.Empty
                : _probe.Kind == FileKind.TexturePool ? "A texture pool. Its textures are in the Textures tab below."
                : "Not an RPF9 archive. Its bytes are shown below.";
        }
        else
        {
            string total = $"{_sortedEntries.Length:N0} entries";
            CountText = (query.IsEmpty && category is null ? total : $"{VisibleEntries.Count:N0} of {total}")
                + (Index.IsComplete ? string.Empty : " (scan stopped early)");
            EmptyText = VisibleEntries.Count > 0
                ? string.Empty
                : _sortedEntries.Length == 0
                    ? "Nothing found. Without the archive's own index, only zlib-compressed data can be found."
                    : query.IsEmpty ? $"No {category?.DisplayName().ToLowerInvariant()} in this file." : "No entries match the filter.";
        }

        RefreshSelection();
    }

    private void RefreshSelection()
    {
        ArchiveEntry? entry = SelectedEntry?.Entry;
        bool stored = entry is not null && (ShowStored || !EntryByteSource.Supports(entry));
        if (_shown is not { } shown || shown.Entry != entry || shown.Stored != stored)
        {
            if (_shown?.Entry != entry)
            {
                // Whatever the text preview was loading is for the previous selection.
                _textVersion++;
                _textStale = true;
                _forceText = false;
                _texturesVersion++;
                _texturesStale = true;
                _modelVersion++;
                _modelStale = true;
                _mediaStale = true;
                _scriptStale = true;
            }

            _shown = (entry, stored);
            ShowInHexView(entry, stored);
            if (_textStale && PreviewTabIndex == (int)PreviewTab.Text)
            {
                _ = LoadTextAsync();
            }

            if (_texturesStale && PreviewTabIndex == (int)PreviewTab.Textures)
            {
                TexturesLoading = LoadTexturesAsync();
            }

            if (_modelStale && PreviewTabIndex == (int)PreviewTab.Model)
            {
                ModelLoading = LoadModelAsync();
            }

            if (_mediaStale && PreviewTabIndex == (int)PreviewTab.Media)
            {
                MediaLoading = LoadMediaAsync();
            }

            if (_scriptStale && PreviewTabIndex == (int)PreviewTab.Script)
            {
                ScriptLoading = LoadScriptAsync();
            }
        }

        Details = entry is null ? FileDetails() : EntryDetails(entry);
    }

    private void ShowInHexView(ArchiveEntry? entry, bool stored)
    {
        // Set the source before the positions: the view clamps positions to its source.
        if (entry is null)
        {
            HexSource = _source;
            HexCaption = IsPoolSet
                ? $"{_poolCount:N0} pools seen as one; select a single pool in the sidebar to see its bytes."
                : $"Whole file, {Format.Size(_source.Length)}";
            MoveHex(0, 0, 0);
        }
        else if (!stored)
        {
            HexSource = new EntryByteSource(_source, entry);
            HexCaption = $"{entry.DisplayName}, decoded, {Format.Size(entry.DecodedSize)}";
            MoveHex(0, 0, 0);
        }
        else
        {
            HexSource = _source;
            HexCaption = ShowStored
                ? $"{entry.DisplayName}, as stored at {Format.Offset(entry.Offset)} (highlighted)"
                : $"{entry.DisplayName} is too large to decode for viewing; shown as stored at {Format.Offset(entry.Offset)}";
            MoveHex(entry.Offset, entry.Offset, entry.StoredSize);
        }

        void MoveHex(long caret, long highlightStart, long highlightLength)
        {
            HexAnchor = caret;
            HexCaret = caret;

            // A couple of lines of context above, so the start of a highlighted range shows.
            HexTopLine = Math.Max(0, (caret / HexLayout.BytesPerLine) - (highlightLength > 0 ? 2 : 0));
            HexHighlightStart = highlightStart;
            HexHighlightLength = highlightLength;
        }
    }

    private void UpdateInspector()
    {
        if (HexSource is not { Length: > 0 } source)
        {
            Inspector = [];
            SelectionText = string.Empty;
            return;
        }

        long last = source.Length - 1;
        long caret = Math.Clamp(HexCaret, 0, last);
        long anchor = Math.Clamp(HexAnchor, 0, last);
        long start = Math.Min(caret, anchor);
        long length = Math.Abs(caret - anchor) + 1;
        SelectionText = length == 1
            ? $"Offset {Format.Offset(start)}"
            : $"{Format.Offset(start)} to {Format.Offset(start + length - 1)}, {length:N0} bytes";

        byte[] bytes = new byte[DataInspector.MaxBytes];
        try
        {
            int read = source.Read(start, bytes);
            Inspector = [.. DataInspector.Inspect(bytes.AsSpan(0, read), InspectBigEndian).Select(value => new PropertyRow(value.Type, value.Value ?? "–"))];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            Inspector = [new PropertyRow("Error", ex.Message)];
        }
    }

    /// <summary>Loads the text preview for the current selection if it is out of date.</summary>
    private async Task LoadTextAsync()
    {
        if (!_textStale || _disposed)
        {
            return;
        }

        _textStale = false;
        int version = ++_textVersion;
        bool force = _forceText;
        ArchiveEntry? entry = SelectedEntry?.Entry;
        IByteSource source;
        string label;
        if (entry is not null)
        {
            if (!EntryByteSource.Supports(entry))
            {
                ShowText(string.Empty, $"{entry.DisplayName} has a chunk too large to decode for viewing.", canForce: false);
                return;
            }

            source = new EntryByteSource(_source, entry);
            label = entry.DisplayName;
        }
        else if (!IsArchive)
        {
            source = _source;
            label = Name;
        }
        else
        {
            ShowText(string.Empty, "Select an entry to see it as text.", canForce: false);
            return;
        }

        PreviewCaption = $"Reading {label}…";
        NameDictionary names = Names;
        ArchiveIndex? index = Index;
        TextPreview? preview;
        DecodedMetadata? metadata;
        try
        {
            // Metadata formats are shown decoded; "show as text anyway" shows their raw bytes instead.
            (metadata, preview) = await Task.Run(() =>
            {
                DecodedMetadata? decoded = force ? null : DecodeMetadata(entry, source, index, names);
                return decoded is not null ? (decoded, null) : ((DecodedMetadata?)null, TextPreview.Load(source, force: force));
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            if (version == _textVersion)
            {
                ShowText(string.Empty, $"Could not read {label}: {ex.Message}", canForce: false);
            }

            return;
        }

        if (version != _textVersion)
        {
            return; // the selection changed meanwhile
        }

        if (metadata is not null)
        {
            string notes = metadata.Notes.Count == 0 ? string.Empty : $" Notes: {string.Join(" ", metadata.Notes)}";
            ShowText(metadata.Text, $"{label}: {metadata.Description}.{notes}", canForce: false);
            return;
        }

        if (preview is null)
        {
            return;
        }

        if (!preview.LooksLikeText && !force)
        {
            ShowText(string.Empty, $"{label} does not look like text.", canForce: true);
            return;
        }

        string caption = $"{label}, {preview.EncodingName}, "
            + (preview.IsTruncated
                ? $"first {Format.Size(preview.ShownBytes)} of {Format.Size(preview.TotalBytes)} shown"
                : Format.Size(preview.TotalBytes))
            + (preview.LooksLikeText ? string.Empty : ", does not look like text");
        ShowText(preview.Text, caption, canForce: false);
    }

    /// <summary>
    /// Decodes PSIN and RBF0 data, or a metadata resource (put back together from its
    /// blocks), into text. Null when the data is none of these.
    /// </summary>
    private DecodedMetadata? DecodeMetadata(ArchiveEntry? entry, IByteSource source, ArchiveIndex? index, NameDictionary names)
    {
        Span<byte> head = stackalloc byte[0x50];
        head = head[..source.Read(0, head)];
        if (PsinFile.HasMagic(head) || RbfFile.HasMagic(head))
        {
            if (source.Length > MaxMetadataBytes)
            {
                return new DecodedMetadata(string.Empty, $"metadata of {Format.Size(source.Length)}, too large to decode here (the limit is {Format.Size(MaxMetadataBytes)})", []);
            }

            byte[] data = new byte[source.Length];
            source.Read(0, data);
            return MetadataDecoder.TryDecode(data, names);
        }

        if (entry is { Kind: FileKind.Resource } && index is not null && MetaResource.LooksLikeMeta(head))
        {
            ResourceData resource = MetaResource.Assemble(_source, index, entry);
            return MetadataDecoder.TryDecode(resource, names);
        }

        return null;
    }

    private void ShowText(string text, string caption, bool canForce)
    {
        PreviewText = text;
        PreviewCaption = caption;
        CanShowTextAnyway = canForce;
    }

    /// <summary>Fills the Model tab with the drawables of the selected resource entry, put back together from its blocks.</summary>
    /// <summary>Fills the Media tab: a video's header, or an audio container's streams.</summary>
    private async Task LoadMediaAsync()
    {
        if (!_mediaStale || _disposed)
        {
            return;
        }

        _mediaStale = false;
        if (SelectedEntry?.Entry is not { Kind: FileKind.Audio or FileKind.Video } entry)
        {
            MediaPreview.ShowMessage(IsArchive
                ? "Select an audio or video entry (sidebar: Audio and video) to see what it holds."
                : "Audio and video are shown for entries in archives.");
            return;
        }

        await MediaPreview.ShowAsync(_source, entry);
    }

    private async Task LoadModelAsync()
    {
        if (!_modelStale || _disposed)
        {
            return;
        }

        _modelStale = false;
        int version = ++_modelVersion;
        ModelPreview.Names = Names;
        if (SelectedEntry?.Entry is not { } entry || Index is not { } index)
        {
            ModelPreview.ShowMessage(IsArchive ? "Select a resource entry (filter: kind:resource) to see its model." : "Models are shown for resource entries in archives.");
            return;
        }

        if (!ResourceAssembler.LooksLikeRoot(entry))
        {
            ModelPreview.ShowMessage($"{entry.DisplayName} is not the start of a resource, so it has no model.");
            return;
        }

        ModelPreview.ShowMessage($"Reading {entry.DisplayName}…");
        NameDictionary names = Names;
        if (entry.Content == ContentKind.ClipDictionary)
        {
            await LoadClipDictionaryAsync(entry, index, version);
            return;
        }

        if (entry.Content is ContentKind.Bounds or ContentKind.NavMesh or ContentKind.RayTracingBvh)
        {
            await LoadPhysicsAsync(entry, index, version);
            return;
        }

        if (entry.Content == ContentKind.Wardrobe)
        {
            await ModelPreview.OpenWardrobeAsync(entry.Offset, $"{entry.DisplayName}: a character's wardrobe, put together in the Parts tab.");
            return;
        }

        _modelLabel = entry.Label;
        try
        {
            (ResourceData resource, ModelResource? models) = await Task.Run(() =>
            {
                ResourceData data = ResourceAssembler.Assemble(_source, index, entry);
                return (data, ModelResource.TryRead(data, names));
            });
            if (version != _modelVersion)
            {
                return;
            }

            string assembly = resource.Notes.Count == 0 ? string.Empty : " " + string.Join(" ", resource.Notes);
            if (models is null)
            {
                if (Groom.IsGroom(resource.System.Span))
                {
                    await ModelPreview.ShowGroomAsync(resource, $"{entry.DisplayName}: a groom (strand hair or fur).{assembly}");
                    return;
                }

                // Not typed yet (the physics catalogue has not reached it): collision and navmeshes show too.
                if (PhysicsCatalogue.Classify(resource.System.Span, entry.Offset) is not null)
                {
                    await LoadPhysicsAsync(entry, index, version);
                    return;
                }

                ModelPreview.ShowMessage($"{entry.DisplayName} is a resource but not a model.{assembly}");
                return;
            }

            string notes = models.Notes.Count == 0 ? string.Empty : " " + string.Join(" ", models.Notes);
            ModelPreview.Show(models, $"{entry.DisplayName}: {models.Kind}, {models.Drawables.Count:N0} drawables.{assembly}{notes}", Path, entry.Offset);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (version == _modelVersion)
            {
                ModelPreview.ShowMessage($"Could not read the model: {ex.Message}");
            }
        }
    }

    /// <summary>Lists a clip dictionary's clips in the Model tab, to play on the last model shown with a skeleton.</summary>
    private async Task LoadClipDictionaryAsync(ArchiveEntry entry, ArchiveIndex index, int version)
    {
        try
        {
            ClipDictionary dictionary = await Task.Run(() => ClipDictionary.Read(ClipDictionary.Assemble(_source, index, entry)));
            if (version != _modelVersion)
            {
                return;
            }

            int animations = dictionary.Animations.Count;
            ModelPreview.ShowClipDictionary(dictionary, $"{entry.DisplayName}: clip dictionary, {dictionary.Clips.Count:N0} clips playing {animations:N0} animations.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (version == _modelVersion)
            {
                ModelPreview.ShowMessage($"Could not read the clip dictionary: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Fills the Textures tab: the pool's textures for a .ttpf file, or the texture
    /// dictionary of the selected resource entry, put back together from its blocks.
    /// </summary>
    private async Task LoadTexturesAsync()
    {
        if (!_texturesStale || _disposed)
        {
            return;
        }

        _texturesStale = false;
        int version = ++_texturesVersion;
        try
        {
            if (_probe.Kind == FileKind.TexturePool)
            {
                TexturePreview.ShowMessage(IsPoolSet ? $"Opening {_poolCount:N0} pools…" : $"Reading {Name}…");

                // Loads started close together (on creation, then when names arrive) share one open.
                _poolOpening ??= Task.Run(() => _openTextures(_closing.Token));
                _poolSource ??= await _poolOpening;
                if (_disposed)
                {
                    (_poolSource as IDisposable)?.Dispose();
                    return;
                }

                if (version != _texturesVersion)
                {
                    return; // a newer load shows the textures
                }

                int shown = _poolSource.Textures.Count(t => t.CanDecode);
                IReadOnlyList<string> poolNotes = _poolSource switch
                {
                    TexturePool pool => pool.Notes,
                    TextureSetSource set => set.Notes,
                    _ => [],
                };
                string notes = poolNotes.Count == 0 ? string.Empty : " " + string.Join(" ", poolNotes);
                string what = _poolSource is TextureSetSource opened ? $"{opened.PoolCount:N0} texture pools" : "Texture pool";
                TexturePreview.Show(_poolSource, $"{what}, {_poolSource.Textures.Count:N0} textures ({shown:N0} viewable).{notes}");
                return;
            }

            if (SelectedEntry?.Entry is not { } entry || Index is not { } index)
            {
                TexturePreview.ShowMessage(IsArchive
                    ? "Select a resource entry (filter: kind:resource) to see its textures."
                    : "Textures are shown for resource entries in archives and for .ttpf texture pools.");
                return;
            }

            if (!ResourceAssembler.LooksLikeRoot(entry))
            {
                TexturePreview.ShowMessage($"{entry.DisplayName} is not the start of a resource, so it has no texture dictionary.");
                return;
            }

            TexturePreview.ShowMessage($"Reading {entry.DisplayName}…");
            (ResourceData resource, ResourceTextures found) = await Task.Run(() =>
            {
                ResourceData data = ResourceAssembler.Assemble(_source, index, entry);
                return (data, ResourceTextures.Find(data));
            });
            if (version != _texturesVersion)
            {
                return; // the selection changed meanwhile
            }

            string parts = $"system {Format.Size(resource.System.Length)}, graphics {Format.Size(resource.Graphics.Length)}";
            string assembly = resource.Notes.Count == 0 ? string.Empty : " " + string.Join(" ", resource.Notes);
            if (found.Textures is not { } textures)
            {
                TexturePreview.ShowMessage(found.Kind is null
                    ? $"{entry.DisplayName} is a resource ({parts}) but not a texture dictionary or a model.{assembly}"
                    : $"{entry.DisplayName} is a {found.Kind} ({parts}) with no textures inside; its textures are kept elsewhere.{assembly}");
                return;
            }

            TexturePreview.Show(textures, $"{entry.DisplayName}: {found.Describe()}, {parts}.{assembly}");
        }
        catch (OperationCanceledException) when (_disposed)
        {
            // Closed while the pools were being opened.
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (version == _texturesVersion)
            {
                TexturePreview.ShowMessage($"Could not read the textures: {ex.Message}");
            }
        }
    }

    private string BuildSummary()
    {
        // Short, for the sidebar: the badge beside it already says archive or pool.
        string summary = IsPoolSet ? $"{_poolCount:N0} pools · {Format.Size(_probe.Length)}"
            : _probe.Kind is FileKind.Archive or FileKind.TexturePool ? Format.Size(_probe.Length)
            : $"{_probe.Kind.DisplayName()} · {Format.Size(_probe.Length)}";
        if (Index is not null)
        {
            summary += $" · {Index.Entries.Count:N0} entries";
        }

        return _probe.HeaderMissing ? summary + " · no header yet" : summary;
    }

    private List<PropertyRow> FileDetails()
    {
        var rows = new List<PropertyRow>
        {
            new("Path", _probe.Path),
            new("Size", Format.SizeWithBytes(_probe.Length)),
            new("Kind", IsPoolSet ? $"{_poolCount:N0} texture pools seen as one" : _probe.Kind.DisplayName()),
        };
        if (_probe.Header is { } header)
        {
            rows.Add(new("Data offset", $"{Format.Offset(header.DataOffset)} (reported meaning, unverified)"));
        }

        if (_probe.HeaderMissing)
        {
            rows.Add(new("Header", "Missing: the file starts with zeros, as an unfinished download does. Its kind comes from the file name."));
        }

        if (Index is not null)
        {
            rows.Add(new("Entries", $"{Index.Entries.Count:N0}"));
            rows.Add(new("Index", "Found by scanning for zlib streams. Names are offsets; uncompressed or encrypted files are not listed."));
            if (_scannedAtUtc is { } scannedAt)
            {
                rows.Add(new("Scanned", _fromCache
                    ? $"{scannedAt.ToLocalTime():g}, loaded from the scan cache. File, then Rescan scans again."
                    : $"{scannedAt.ToLocalTime():g}"));
            }
        }

        return rows;
    }

    private static List<PropertyRow> EntryDetails(ArchiveEntry entry)
    {
        var rows = new List<PropertyRow>
        {
            new("Name", entry.DisplayName),
            new("Extracted as", entry.Label is null ? entry.FileName : $"{entry.FileName} (the name is guessed from the content)"),
            new("Type", entry.TypeName),
            new("Kind", entry.Kind.DisplayName()),
            new("Category", entry.Category.DisplayName()),
            new("Offset", Format.Offset(entry.Offset)),
            new("Size", Format.SizeWithBytes(entry.DecodedSize)),
            new("Stored", Format.SizeWithBytes(entry.StoredSize)),
            new("Ratio", entry.DecodedSize == 0 ? "n/a" : $"{100.0 * entry.StoredSize / entry.DecodedSize:0.#}%"),
            new("Chunks", $"{entry.Chunks.Length:N0}"),
        };

        for (int i = 0; i < Math.Min(entry.Chunks.Length, MaxChunkRows); i++)
        {
            EntryChunk chunk = entry.Chunks[i];
            rows.Add(new($"Chunk {i}", $"{Format.Offset(chunk.Offset)}, {chunk.StoredSize:N0} → {chunk.DecodedSize:N0} bytes"));
        }

        if (entry.Chunks.Length > MaxChunkRows)
        {
            rows.Add(new("…", $"{entry.Chunks.Length - MaxChunkRows:N0} more chunks"));
        }

        return rows;
    }

    /// <summary>What screen readers announce for the file in the sidebar.</summary>
    public string AccessibleName => $"{Name}, {Summary}";

    // Screen readers announce list items by this.
    public override string ToString() => Name;
}
