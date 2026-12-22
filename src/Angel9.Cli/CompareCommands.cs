using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Angel9.Core.Archives;
using Angel9.Formats.Compare;

/// <summary><c>angel9 diff</c> and <c>angel9 snapshot</c>: what changed between two versions of the game.</summary>
internal static class CompareCommands
{
    private const int ExitSame = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;
    private const int ExitDifferent = 3;

    public static IEnumerable<Command> Build(CancellationToken cancellationToken)
    {
        yield return BuildDiff(cancellationToken);
        yield return BuildSnapshot(cancellationToken);
    }

    private static Option<bool> DeepOption() => new("--deep")
    {
        Description = "Hash stored data (audio, video) and pool chunks in full, not just their first and last 4 KB. Compressed data is always checked in full through its zlib checksums.",
    };

    private static Command BuildDiff(CancellationToken cancellationToken)
    {
        var old = new Argument<string>("old") { Description = "The older version: a game folder, or a snapshot (.a9snap) saved by angel9 snapshot or the app." };
        var @new = new Argument<string>("new") { Description = "The newer version: a game folder or a snapshot." };
        Option<bool> deep = DeepOption();
        var trustDates = new Option<bool>("--trust-dates") { Description = "Count a file with the same size and date on both sides as unchanged without reading it (much faster after an update)." };
        var entries = new Option<int>("--entries") { Description = "List at most this many differing entries per file (0: counts only).", DefaultValueFactory = _ => 20 };
        var json = new Option<bool>("--json") { Description = "Print the whole comparison as JSON, every differing entry included." };
        var command = new Command(
            "diff",
            "Compare two versions of the game: archives and pools added, removed or changed, and in each the entries added, removed or changed "
            + "(matched by content, then by the name read from it). Exit code 0: the same; 3: different; 2: something could not be read.")
        {
            old, @new, deep, trustDates, entries, json,
        };
        command.SetAction(parseResult => JobCommands.Guard(() =>
        {
            using IGameVersion before = Open(parseResult.GetValue(old)!);
            using IGameVersion after = Open(parseResult.GetValue(@new)!);
            var progress = new ConsoleProgress<CompareProgress>(p => $"{p.Done} of {p.Total} files: {p.Status}");
            var options = new CompareOptions(parseResult.GetValue(deep), parseResult.GetValue(trustDates));
            GameDiff diff = GameComparer.Compare(before, after, options, progress, cancellationToken);
            progress.Clear();
            if (parseResult.GetValue(json))
            {
                var settings = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
                settings.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                Console.WriteLine(JsonSerializer.Serialize(diff, settings));
            }
            else
            {
                Print(diff, parseResult.GetValue(entries));
            }

            return diff.Cancelled || diff.FilesUnreadable > 0 ? ExitPartial : diff.Identical ? ExitSame : ExitDifferent;
        }));
        return command;
    }

    private static Command BuildSnapshot(CancellationToken cancellationToken)
    {
        var game = new Argument<DirectoryInfo>("game") { Description = "The game folder." };
        game.AcceptExistingOnly();
        var output = new Option<FileInfo>("--output", "-o") { Description = $"Where to save it; by default in {VersionSnapshot.DefaultFolder}." };
        Option<bool> deep = DeepOption();
        var command = new Command(
            "snapshot",
            "Save what a game folder holds (every entry's size and content fingerprint) to one file, to compare the install with after it updates.")
        {
            game, output, deep,
        };
        command.SetAction(parseResult => JobCommands.Guard(() =>
        {
            using var version = new GameFolderVersion(parseResult.GetValue(game)!.FullName, new ScanCache(ScanCache.DefaultDirectory));
            string path = parseResult.GetValue(output)?.FullName
                ?? Path.Combine(VersionSnapshot.DefaultFolder, $"{Path.GetFileName(version.Folder.TrimEnd(Path.DirectorySeparatorChar))}-{DateTime.Now:yyyyMMdd-HHmm}{VersionSnapshot.Extension}");
            var progress = new ConsoleProgress<CompareProgress>(p => $"{p.Done} of {p.Total} files: {p.Status}");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            VersionSnapshot.Save(version, path, new FingerprintOptions(parseResult.GetValue(deep)), progress, cancellationToken);
            progress.Clear();
            Console.WriteLine($"Saved {version.Files.Count} archives and pools of {version.Folder} in {clock.Elapsed.TotalSeconds:F0} s to {path} ({new FileInfo(path).Length / (1024.0 * 1024):0.0} MB).");
            return ExitSame;
        }));
        return command;
    }

    private static IGameVersion Open(string path)
    {
        if (File.Exists(path))
        {
            return VersionSnapshot.Open(path);
        }

        if (Directory.Exists(path))
        {
            return new GameFolderVersion(path, new ScanCache(ScanCache.DefaultDirectory));
        }

        throw new IOException($"{path} is neither a game folder nor a snapshot.");
    }

    private static void Print(GameDiff diff, int maxEntries)
    {
        Console.WriteLine($"Old: {diff.OldName}");
        Console.WriteLine($"New: {diff.NewName}");
        Console.WriteLine();
        foreach (FileDiff file in diff.Files.Where(f => f.Status != DiffStatus.Same))
        {
            string sizes = file.OldLength == file.NewLength ? Size(file.NewLength) : $"{Size(file.OldLength)} → {Size(file.NewLength)}";
            string counts = file.Status == DiffStatus.Changed ? $": {file.Changed:N0} changed, {file.Added:N0} added, {file.Removed:N0} removed, {file.Same:N0} the same" : string.Empty;
            Console.WriteLine($"{Mark(file.Status)} {file.RelativePath} ({sizes}){counts}{(file.Problem is { } problem ? $": {problem}" : string.Empty)}");
            foreach (EntryDiff entry in file.Entries.Take(maxEntries))
            {
                string size = entry.Status == DiffStatus.Changed ? $"{Size(entry.OldSize)} → {Size(entry.NewSize)}" : Size(entry.NewSize ?? entry.OldSize);
                Console.WriteLine($"    {Mark(entry.Status)} {entry.Name}  {entry.Type}, {size}");
            }

            if (file.Entries.Count > maxEntries && maxEntries > 0)
            {
                Console.WriteLine($"    … and {file.Entries.Count - maxEntries:N0} more (--entries or --json for all)");
            }
        }

        int same = diff.Files.Count(f => f.Status == DiffStatus.Same);
        int skipped = diff.Files.Count(f => f.SkippedByDate);
        Console.WriteLine();
        Console.WriteLine(
            $"{diff.Files.Count} files compared in {diff.Elapsed.TotalSeconds:F0} s{(diff.Deep ? " (deep)" : string.Empty)}: {same} the same"
            + (skipped > 0 ? $" ({skipped} by size and date, not read)" : string.Empty)
            + $", {diff.FilesChanged} changed, {diff.FilesAdded} added, {diff.FilesRemoved} removed"
            + (diff.FilesUnreadable > 0 ? $", {diff.FilesUnreadable} unreadable" : string.Empty) + ".");
        Console.WriteLine($"Entries: {diff.EntriesSame:N0} the same, {diff.EntriesChanged:N0} changed, {diff.EntriesAdded:N0} added, {diff.EntriesRemoved:N0} removed.");
        if (diff.Cancelled)
        {
            Console.Error.WriteLine("Stopped before finishing.");
        }
    }

    private static string Mark(DiffStatus status) => status switch
    {
        DiffStatus.Added => "+",
        DiffStatus.Removed => "-",
        DiffStatus.Changed => "~",
        DiffStatus.Unreadable => "!",
        _ => "=",
    };

    private static string Size(long? bytes) => bytes switch
    {
        null => "?",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}
