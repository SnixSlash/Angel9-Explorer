using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Formats.Compare;
using Angel9.App.ViewModels.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Angel9.App.ViewModels;

/// <summary>
/// The Compare window: two versions of the game (game folders or saved snapshots), what was
/// added, removed or changed between them, file by file and entry by entry. The work runs in
/// the background; the window lists the differences once it is done.
/// </summary>
public sealed partial class CompareViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel? _main;
    private CancellationTokenSource? _cancel;
    private GameDiff? _diff;

    public CompareViewModel(MainViewModel? main)
    {
        _main = main;
        NewPath = main?.OpenedFolder ?? string.Empty;
        OldPath = LatestSnapshot() ?? string.Empty;
    }

    /// <summary>The older version: a game folder or a snapshot file.</summary>
    [ObservableProperty]
    public partial string OldPath { get; set; }

    [ObservableProperty]
    public partial string NewPath { get; set; }

    /// <summary>Count files of the same size and date as unchanged without reading them.</summary>
    [ObservableProperty]
    public partial bool TrustDates { get; set; } = true;

    [ObservableProperty]
    public partial bool Deep { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial string Status { get; private set; } = "Pick two versions: game folders, or a snapshot saved before an update and the game folder after it.";

    /// <summary>The comparison's outcome in a sentence or two; empty before one has run.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasResult { get; private set; }

    /// <summary>Which files to list: 0 every difference, 1 changed, 2 added, 3 removed, 4 every file.</summary>
    [ObservableProperty]
    public partial int Show { get; set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    public ObservableCollection<CompareFileRow> Files { get; } = [];

    [ObservableProperty]
    public partial CompareFileRow? SelectedFile { get; set; }

    public ObservableCollection<CompareEntryRow> Entries { get; } = [];

    [ObservableProperty]
    public partial CompareEntryRow? SelectedEntry { get; set; }

    /// <summary>The selected file's entries, in a line: "1,234 changed, 5 added…".</summary>
    [ObservableProperty]
    public partial string EntriesCaption { get; private set; } = string.Empty;

    /// <summary>True if the selected entry is in the game folder Angel9 has open, so it can be shown in Files.</summary>
    public bool CanShowEntry => SelectedEntry is { NewOffset: not null } && SelectedFile is { IsPool: false } && NewArchivePath() is not null;

    public GameDiff? Result => _diff;

    /// <summary>Compares the two versions; returns when done or stopped.</summary>
    public async Task CompareAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (OldPath.Trim().Length == 0 || NewPath.Trim().Length == 0)
        {
            Status = "Pick both versions first.";
            return;
        }

        string oldPath = OldPath.Trim(), newPath = NewPath.Trim();
        var options = new Formats.Compare.CompareOptions(Deep, TrustDates);
        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        IsBusy = true;
        Progress = 0;
        Status = "Comparing…";
        var progress = new Progress<CompareProgress>(p =>
        {
            Progress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            if (p.Status is { } text)
            {
                Status = $"{p.Done + 1} of {p.Total}: {text}";
            }
        });
        try
        {
            GameDiff diff = await Task.Run(() =>
            {
                using IGameVersion before = Open(oldPath);
                using IGameVersion after = Open(newPath);
                return GameComparer.Compare(before, after, options, progress, token);
            });
            Present(diff);
            Status = diff.Cancelled ? "Stopped; what was compared so far is listed." : $"Compared in {Duration(diff.Elapsed)}.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Status = $"Could not compare: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
            _cancel?.Dispose();
            _cancel = null;
        }
    }

    public void Stop() => _cancel?.Cancel();

    /// <summary>Saves a snapshot of a game folder (the new version's, or the open game's) to <paramref name="path"/>.</summary>
    public async Task SaveSnapshotAsync(string folder, string path)
    {
        if (IsBusy)
        {
            return;
        }

        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        IsBusy = true;
        var progress = new Progress<CompareProgress>(p =>
        {
            Progress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            Status = $"Saving a snapshot, {p.Done + (p.Done < p.Total ? 1 : 0)} of {p.Total}: {p.Status}";
        });
        try
        {
            bool deep = Deep;
            await Task.Run(() =>
            {
                using var version = new GameFolderVersion(folder, new ScanCache(ScanCache.DefaultDirectory));
                VersionSnapshot.Save(version, path, new FingerprintOptions(deep), progress, token);
            });
            OldPath = path;
            Status = $"Saved a snapshot of {folder} to {path}. After the game updates, compare it with the game folder.";
        }
        catch (OperationCanceledException)
        {
            Status = "Stopped; no snapshot saved.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Status = $"Could not save the snapshot: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
            _cancel?.Dispose();
            _cancel = null;
        }
    }

    /// <summary>Writes every difference as CSV: file, status, entry, type, offsets and sizes.</summary>
    public async Task SaveReportAsync(string path)
    {
        if (_diff is not { } diff)
        {
            return;
        }

        var csv = new StringBuilder("file,file_status,entry,entry_status,type,old_offset,new_offset,old_size,new_size\n");
        foreach (FileDiff file in diff.Files.Where(f => f.Status != DiffStatus.Same))
        {
            if (file.Entries.Count == 0)
            {
                csv.Append(CultureInfo.InvariantCulture, $"{Csv(file.RelativePath)},{Word(file.Status)},,,,,,{file.OldLength},{file.NewLength}\n");
            }

            foreach (EntryDiff entry in file.Entries)
            {
                csv.Append(CultureInfo.InvariantCulture,
                    $"{Csv(file.RelativePath)},{Word(file.Status)},{Csv(entry.Name)},{Word(entry.Status)},{Csv(entry.Type)},{Hex(entry.OldOffset)},{Hex(entry.NewOffset)},{entry.OldSize},{entry.NewSize}\n");
            }
        }

        await File.WriteAllTextAsync(path, csv.ToString());
        Status = $"Saved the differences to {path}.";
    }

    /// <summary>Shows the selected entry in the Files view of the open game.</summary>
    public async Task<bool> ShowEntryAsync()
    {
        if (_main is not { } main || SelectedEntry is not { NewOffset: { } offset } entry || NewArchivePath() is not { } archive)
        {
            return false;
        }

        return await main.Navigator.GoAsync(new EntryTarget(archive, offset, entry.Name, entry.Diff.Category));
    }

    public void Dispose() => _cancel?.Cancel();

    /// <summary>The newest snapshot in the snapshots folder, if any.</summary>
    public static string? LatestSnapshot()
    {
        try
        {
            return Directory.Exists(VersionSnapshot.DefaultFolder)
                ? Directory.EnumerateFiles(VersionSnapshot.DefaultFolder, "*" + VersionSnapshot.Extension).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    partial void OnShowChanged(int value) => ListFiles();

    partial void OnFilterChanged(string value) => ListFiles();

    partial void OnSelectedFileChanged(CompareFileRow? value)
    {
        Entries.Clear();
        if (value is null)
        {
            EntriesCaption = string.Empty;
            return;
        }

        FileDiff file = value.Diff;
        EntriesCaption = file.Status switch
        {
            DiffStatus.Added => "The whole file is new.",
            DiffStatus.Removed => "The whole file is gone.",
            DiffStatus.Unreadable => $"Could not be read: {file.Problem}",
            DiffStatus.Same when file.SkippedByDate => "Same size and date on both sides, so it was not read.",
            DiffStatus.Same => $"All {file.Same:N0} entries are the same.",
            _ => $"{file.Changed:N0} changed, {file.Added:N0} added, {file.Removed:N0} removed; {file.Same:N0} the same."
                + (file.Entries.Count > MaxEntriesShown ? $" The first {MaxEntriesShown:N0} are listed; Save report has all." : string.Empty),
        };
        foreach (EntryDiff entry in file.Entries.Take(MaxEntriesShown))
        {
            Entries.Add(new CompareEntryRow(entry));
        }
    }

    partial void OnSelectedEntryChanged(CompareEntryRow? value) => OnPropertyChanged(nameof(CanShowEntry));

    private const int MaxEntriesShown = 5000;

    private void Present(GameDiff diff)
    {
        _diff = diff;
        HasResult = true;
        int same = diff.Files.Count(f => f.Status == DiffStatus.Same);
        Summary = diff.Identical
            ? $"The two versions are the same: {diff.Files.Count:N0} archives and pools, {diff.EntriesSame:N0} entries compared" + (diff.Files.Any(f => f.SkippedByDate) ? $" ({diff.Files.Count(f => f.SkippedByDate)} files only by size and date)." : ".")
            : $"{diff.FilesChanged:N0} {(diff.FilesChanged == 1 ? "file" : "files")} changed, {diff.FilesAdded:N0} added, {diff.FilesRemoved:N0} removed, {same:N0} the same"
              + (diff.FilesUnreadable > 0 ? $", {diff.FilesUnreadable:N0} unreadable" : string.Empty)
              + $". Entries: {diff.EntriesChanged:N0} changed, {diff.EntriesAdded:N0} added, {diff.EntriesRemoved:N0} removed.";
        Show = diff.Identical ? 4 : 0;
        ListFiles();
    }

    private void ListFiles()
    {
        Files.Clear();
        if (_diff is not { } diff)
        {
            return;
        }

        string filter = Filter.Trim();
        foreach (FileDiff file in diff.Files)
        {
            bool shown = Show switch
            {
                1 => file.Status == DiffStatus.Changed,
                2 => file.Status == DiffStatus.Added,
                3 => file.Status == DiffStatus.Removed,
                4 => true,
                _ => file.Status != DiffStatus.Same,
            };
            if (shown && (filter.Length == 0 || file.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                Files.Add(new CompareFileRow(file));
            }
        }

        SelectedFile = Files.FirstOrDefault();
    }

    private string? NewArchivePath()
    {
        if (_main?.OpenedFolder is not { } open || SelectedFile is not { } file || NewPath.Trim().Length == 0 || !Directory.Exists(NewPath.Trim()))
        {
            return null;
        }

        return string.Equals(Path.GetFullPath(NewPath.Trim()).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(open).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(open, file.Path.Replace('/', Path.DirectorySeparatorChar))
            : null;
    }

    private static IGameVersion Open(string path) =>
        File.Exists(path) ? VersionSnapshot.Open(path)
        : Directory.Exists(path) ? new GameFolderVersion(path, new ScanCache(ScanCache.DefaultDirectory))
        : throw new IOException($"{path} is neither a game folder nor a snapshot.");

    private static string Duration(TimeSpan time) => time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min {time.Seconds} s" : $"{time.TotalSeconds:0.0} s";

    private static string Word(DiffStatus status) => status.ToString().ToLowerInvariant();

    private static string Hex(long? offset) => offset is { } value ? $"0x{value:X}" : string.Empty;

    private static string Csv(string text) => text.Contains(',') || text.Contains('"') ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
}

/// <summary>A file in the Compare window's list.</summary>
public sealed class CompareFileRow(FileDiff diff)
{
    public FileDiff Diff { get; } = diff;

    public string Path => Diff.RelativePath;

    public bool IsPool => Diff.IsPool;

    public string Mark => CompareEntryRow.MarkOf(Diff.Status);

    public string StatusText => Diff.Status switch
    {
        DiffStatus.Changed => $"{Diff.Changed + Diff.Added + Diff.Removed:N0} entries differ",
        DiffStatus.Added => "added",
        DiffStatus.Removed => "removed",
        DiffStatus.Unreadable => "could not be read",
        _ => Diff.SkippedByDate ? "same size and date" : "the same",
    };

    public string Sizes => Diff.OldLength is null || Diff.NewLength is null || Diff.OldLength == Diff.NewLength
        ? CompareEntryRow.Size(Diff.NewLength ?? Diff.OldLength)
        : $"{CompareEntryRow.Size(Diff.OldLength)} → {CompareEntryRow.Size(Diff.NewLength)}";

    public string AccessibleName => $"{Path}, {StatusText}";
}

/// <summary>An entry that differs, in the Compare window.</summary>
public sealed class CompareEntryRow(EntryDiff diff)
{
    public EntryDiff Diff { get; } = diff;

    public string Mark => MarkOf(Diff.Status);

    public string Name => Diff.Name;

    public string Type => Diff.Type;

    public string StatusText => Diff.Status.ToString().ToLowerInvariant();

    public long? NewOffset => Diff.NewOffset;

    public string Sizes => Diff.Status == DiffStatus.Changed ? $"{Size(Diff.OldSize)} → {Size(Diff.NewSize)}" : Size(Diff.NewSize ?? Diff.OldSize);

    public string Where => Diff.Status switch
    {
        DiffStatus.Removed => $"was at 0x{Diff.OldOffset:X}",
        _ => $"at 0x{Diff.NewOffset:X}",
    };

    public string AccessibleName => $"{Name}, {StatusText}";

    internal static string MarkOf(DiffStatus status) => status switch
    {
        DiffStatus.Added => "+",
        DiffStatus.Removed => "−",
        DiffStatus.Changed => "~",
        DiffStatus.Unreadable => "!",
        _ => "=",
    };

    internal static string Size(long? bytes) => bytes switch
    {
        null => "?",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}
