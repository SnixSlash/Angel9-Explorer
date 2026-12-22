using System.Collections.Concurrent;
using System.Diagnostics;
using Angel9.Core;

namespace Angel9.Formats.Compare;

/// <summary>How a file or entry differs between two versions.</summary>
public enum DiffStatus
{
    Same,
    Changed,
    Added,
    Removed,

    /// <summary>One side could not be read; see the problem.</summary>
    Unreadable,
}

/// <summary>An entry that differs.</summary>
/// <param name="Category">What it is, for going to it in the app.</param>
public sealed record EntryDiff(DiffStatus Status, string Name, string Type, long? OldOffset, long? NewOffset, long? OldSize, long? NewSize, EntryCategory Category = EntryCategory.Other);

/// <summary>How one archive or pool differs, with each entry that does.</summary>
/// <param name="SkippedByDate">Not read: both sides have the same size and date, and the comparison trusts that.</param>
public sealed record FileDiff(
    string RelativePath,
    bool IsPool,
    DiffStatus Status,
    long? OldLength,
    long? NewLength,
    int Same,
    int Changed,
    int Added,
    int Removed,
    IReadOnlyList<EntryDiff> Entries,
    string? Problem = null,
    bool SkippedByDate = false);

/// <summary>What changed between two versions of the game.</summary>
public sealed record GameDiff(string OldName, string NewName, IReadOnlyList<FileDiff> Files, TimeSpan Elapsed, bool Deep, bool Cancelled)
{
    public int FilesChanged => Files.Count(f => f.Status == DiffStatus.Changed);

    public int FilesAdded => Files.Count(f => f.Status == DiffStatus.Added);

    public int FilesRemoved => Files.Count(f => f.Status == DiffStatus.Removed);

    public int FilesUnreadable => Files.Count(f => f.Status == DiffStatus.Unreadable);

    public int EntriesChanged => Files.Sum(f => f.Changed);

    public int EntriesAdded => Files.Sum(f => f.Added);

    public int EntriesRemoved => Files.Sum(f => f.Removed);

    public int EntriesSame => Files.Sum(f => f.Same);

    /// <summary>True if nothing differs and everything was read.</summary>
    public bool Identical => !Cancelled && Files.All(f => f.Status == DiffStatus.Same);
}

/// <summary>Files done of all, and what is under way.</summary>
public readonly record struct CompareProgress(int Done, int Total, string? Status);

/// <summary>How to compare.</summary>
/// <param name="TrustDates">A file with the same size and date on both sides counts as unchanged without being read.</param>
/// <param name="Threads">Reads at once within one file.</param>
/// <param name="Files">Files read at once.</param>
public sealed record CompareOptions(bool Deep = false, bool TrustDates = false, int Threads = 4, int Files = 3);

/// <summary>
/// Compares two versions of the game file by file (matched by path) and, within a file, entry
/// by entry. Archive entries have no stored names, so they are matched by content first (equal
/// fingerprint, size and kind: unchanged, wherever it moved), then by the name read from their
/// content (same name, other content: changed); what is left was added or removed. One file is
/// read at a time, so memory stays that of the largest archive.
/// </summary>
public static class GameComparer
{
    public static GameDiff Compare(IGameVersion old, IGameVersion @new, CompareOptions options, IProgress<CompareProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();

        // A snapshot keeps the fingerprints it was taken with; the other side follows it.
        bool deep = (old as VersionSnapshot)?.Deep ?? (@new as VersionSnapshot)?.Deep ?? options.Deep;
        var fingerprints = new FingerprintOptions(deep, options.Threads);
        var oldFiles = old.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var newFiles = @new.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        string[] paths = [.. oldFiles.Keys.Union(newFiles.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        var results = new FileDiff?[paths.Length];
        int done = 0;

        // A few files at once, the largest first so they do not finish last on their own.
        int[] order = [.. Enumerable.Range(0, paths.Length).OrderByDescending(i => Math.Max(oldFiles.GetValueOrDefault(paths[i])?.Length ?? 0, newFiles.GetValueOrDefault(paths[i])?.Length ?? 0))];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Files) };
        Parallel.ForEach(Partitioner.Create(order, EnumerablePartitionerOptions.NoBuffering), parallel, (i, loop) =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                loop.Stop();
                return;
            }

            string path = paths[i];
            oldFiles.TryGetValue(path, out VersionFile? a);
            newFiles.TryGetValue(path, out VersionFile? b);
            try
            {
                if (a is null || b is null)
                {
                    VersionFile only = (a ?? b)!;
                    results[i] = new FileDiff(only.RelativePath, only.IsPool, a is null ? DiffStatus.Added : DiffStatus.Removed, a?.Length, b?.Length, 0, 0, 0, 0, []);
                }
                else if (options.TrustDates && a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc)
                {
                    results[i] = new FileDiff(b.RelativePath, b.IsPool, DiffStatus.Same, a.Length, b.Length, 0, 0, 0, 0, [], SkippedByDate: true);
                }
                else
                {
                    var status = new Reporter(progress, () => Volatile.Read(ref done), paths.Length);
                    status.Report($"Comparing {path}…");
                    VersionFileContents before = old.Read(a, fingerprints, status, cancellationToken);
                    VersionFileContents after = @new.Read(b, fingerprints, status, cancellationToken);
                    results[i] = Compare(a, b, before, after);
                }

                progress?.Report(new CompareProgress(Interlocked.Increment(ref done), paths.Length, null));
            }
            catch (OperationCanceledException)
            {
                loop.Stop();
            }
        });

        bool cancelled = cancellationToken.IsCancellationRequested || results.Any(r => r is null);
        return new GameDiff(old.Name, @new.Name, [.. results.OfType<FileDiff>()], clock.Elapsed, deep, cancelled);
    }

    /// <summary>Passes a file's status on with how many files are done.</summary>
    private sealed class Reporter(IProgress<CompareProgress>? progress, Func<int> done, int total) : IProgress<string>
    {
        public void Report(string value) => progress?.Report(new CompareProgress(done(), total, value));
    }

    /// <summary>Compares one file's entries on both sides.</summary>
    public static FileDiff Compare(VersionFile a, VersionFile b, VersionFileContents before, VersionFileContents after)
    {
        if (before.Problem is not null || after.Problem is not null)
        {
            return new FileDiff(b.RelativePath, b.IsPool, DiffStatus.Unreadable, a.Length, b.Length, 0, 0, 0, 0, [], before.Problem ?? after.Problem);
        }

        IReadOnlyList<VersionEntry> olds = before.Entries, news = after.Entries;
        var oldTaken = new bool[olds.Count];
        var newTaken = new bool[news.Count];
        int same = 0;

        // Equal content, wherever it now is; one with the same name first.
        var byContent = new Dictionary<(ulong, long, FileKind), List<int>>();
        for (int i = 0; i < olds.Count; i++)
        {
            (byContent.TryGetValue(Key(olds[i]), out List<int>? list) ? list : byContent[Key(olds[i])] = []).Add(i);
        }

        for (int j = 0; j < news.Count; j++)
        {
            if (!byContent.TryGetValue(Key(news[j]), out List<int>? candidates) || candidates.Count == 0)
            {
                continue;
            }

            int pick = candidates.FindIndex(i => olds[i].Label == news[j].Label);
            pick = pick < 0 ? 0 : pick;
            oldTaken[candidates[pick]] = true;
            candidates.RemoveAt(pick);
            newTaken[j] = true;
            same++;
        }

        // The same name with other content: changed, paired in file order.
        var entries = new List<EntryDiff>();
        var byName = new Dictionary<(string, FileKind), Queue<int>>();
        for (int i = 0; i < olds.Count; i++)
        {
            if (!oldTaken[i] && olds[i].Label is { } label)
            {
                (byName.TryGetValue((label, olds[i].Kind), out Queue<int>? queue) ? queue : byName[(label, olds[i].Kind)] = new Queue<int>()).Enqueue(i);
            }
        }

        for (int j = 0; j < news.Count; j++)
        {
            if (!newTaken[j] && news[j].Label is { } label && byName.TryGetValue((label, news[j].Kind), out Queue<int>? queue) && queue.TryDequeue(out int i))
            {
                oldTaken[i] = newTaken[j] = true;
                entries.Add(new EntryDiff(DiffStatus.Changed, news[j].DisplayName, news[j].TypeName, olds[i].Offset, news[j].Offset, olds[i].DecodedSize, news[j].DecodedSize, news[j].Category));
            }
        }

        int changed = entries.Count;
        for (int j = 0; j < news.Count; j++)
        {
            if (!newTaken[j])
            {
                entries.Add(new EntryDiff(DiffStatus.Added, news[j].DisplayName, news[j].TypeName, null, news[j].Offset, null, news[j].DecodedSize, news[j].Category));
            }
        }

        int added = entries.Count - changed;
        for (int i = 0; i < olds.Count; i++)
        {
            if (!oldTaken[i])
            {
                entries.Add(new EntryDiff(DiffStatus.Removed, olds[i].DisplayName, olds[i].TypeName, olds[i].Offset, null, olds[i].DecodedSize, null, olds[i].Category));
            }
        }

        int removed = entries.Count - changed - added;
        DiffStatus status = entries.Count > 0 || a.Length != b.Length ? DiffStatus.Changed : DiffStatus.Same;
        return new FileDiff(b.RelativePath, b.IsPool, status, a.Length, b.Length, same, changed, added, removed, entries);
    }

    private static (ulong, long, FileKind) Key(VersionEntry entry) => (entry.Fingerprint, entry.DecodedSize, entry.Kind);
}
