using System.CommandLine;
using System.Diagnostics;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Naming;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;
using Angel9.Formats.World;

/// <summary>
/// <c>angel9 search</c>: the app's global search over a game folder, built from the caches the
/// other commands keep (scan, usage, clips, world) plus the search cache, with timings, so the
/// index's build time, memory and query speed can be measured.
/// </summary>
internal static class SearchCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;

    public static Command Build(CancellationToken cancellationToken)
    {
        var folder = new Argument<DirectoryInfo>("folder") { Description = "A game folder (or any folder of archives and pools)." };
        folder.AcceptExistingOnly();
        var query = new Argument<string[]>("query") { Description = "What to search for: words, -excluded words, 0x hashes, or x, y coordinates.", Arity = ArgumentArity.ZeroOrMore };
        var bench = new Option<bool>("--bench") { Description = "Time a set of typical queries (and the one given) and report build time and memory." };
        var limit = new Option<int>("--limit") { Description = "Results to show per group.", DefaultValueFactory = _ => 8 };
        var command = new Command(
            "search",
            "Search everything in a game folder at once: models, textures, clips, placed models and map files, text-table strings, "
            + "archive entries and hashes. The first run reads the texture dictionaries and text tables (cached afterwards); "
            + "everything else comes from the other caches, which are built if missing.")
        {
            folder, query, bench, limit,
        };
        command.SetAction(parseResult =>
        {
            try
            {
                return Run(parseResult.GetValue(folder)!.FullName, string.Join(' ', parseResult.GetValue(query) ?? []), parseResult.GetValue(bench), Math.Max(1, parseResult.GetValue(limit)), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitError;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Stopped.");
                return ExitError;
            }
        });
        return command;
    }

    private static int Run(string folder, string text, bool bench, int limit, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        string[] archives = [.. Directory.EnumerateFiles(folder, "*.rpf", options).Order(StringComparer.OrdinalIgnoreCase).Take(200)];
        string[] pools = [.. Directory.EnumerateFiles(folder, "*.ttpf", options).Order(StringComparer.OrdinalIgnoreCase)];
        long memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
        var total = Stopwatch.StartNew();
        var stages = new List<(string Stage, double Seconds)>();
        var clock = Stopwatch.StartNew();
        void Stage(string name)
        {
            stages.Add((name, clock.Elapsed.TotalSeconds));
            clock.Restart();
        }

        // What the app has once a game folder is open: scans, usage, pools, clips, names.
        var scanCache = new ScanCache(ScanCache.DefaultDirectory);
        var namer = new ContentNamer();
        var sources = new List<(string Path, FileByteSource Source, ArchiveIndex Index)>();
        try
        {
            foreach (string path in archives)
            {
                var source = new FileByteSource(path);
                sources.Add((path, source, ArchiveIndexer.Load(source, scanCache, cancellationToken: cancellationToken, namer: namer).Index));
            }

            Stage("scans (cache)");
            var usageCache = new TextureUsageCache(TextureUsageCache.DefaultDirectory);
            ArchiveTextureUsage[] usage = [.. sources.Select(s => TextureUsageCache.LoadOrHarvest(s.Source, s.Index, usageCache, namer.Version, out _, cancellationToken: cancellationToken))];
            var usageIndex = new TextureUsageIndex(usage);
            Stage("usage (cache)");
            PoolKeyIndex poolIndex = PoolKeyIndex.Build(pools, cancellationToken);
            Stage("pool tables");
            var animCache = new AnimationCatalogueCache(AnimationCatalogueCache.DefaultDirectory);
            AnimationCatalogue[] catalogues = [.. sources.Select(s => AnimationCatalogueCache.LoadOrBuild(s.Source, s.Index, animCache, out _, cancellationToken: cancellationToken)).Where(c => c.Clips.Count > 0)];
            Stage("clips (cache)");
            NameDictionary lists = new NameStore(NameStore.DefaultDirectory).Load();
            var names = new NameDictionary(lists);
            names.AddRange(usageIndex.Names);
            Stage("names");

            // The search index itself.
            long memoryInputs = GC.GetTotalMemory(forceFullCollection: true);
            clock.Restart();
            var searchCache = new SearchCache(SearchCache.DefaultDirectory);
            var segments = new List<SearchSegment>();
            segments.AddRange(sources.Select(s => SearchSources.Entries(s.Path, s.Index)));
            Stage("search: entries");
            segments.AddRange(usage.Select(SearchSources.Models));
            Stage("search: models");
            segments.Add(SearchSources.PoolTextures(poolIndex, key => names.Find(key)));
            Stage("search: pool textures");
            foreach (AnimationCatalogue catalogue in catalogues)
            {
                (SearchSegment clips, SearchSegment dictionaries) = SearchSources.Clips(catalogue);
                segments.Add(clips);
                segments.Add(dictionaries);
            }

            Stage("search: clips");
            int contentFromCache = 0, dictionaryCount = 0, tableCount = 0, unreadable = 0;
            foreach ((string path, FileByteSource source, ArchiveIndex index) in sources)
            {
                ArchiveSearchContent content = SearchCache.LoadOrRead(source, index, searchCache, namer.Version, out bool cached, cancellationToken: cancellationToken);
                contentFromCache += cached ? 1 : 0;
                dictionaryCount += content.Dictionaries;
                tableCount += content.Tables;
                unreadable += content.Failed;
                segments.Add(content.Textures);
                segments.Add(content.Strings);
            }

            Stage($"search: {dictionaryCount:N0} texture dictionaries and {tableCount:N0} text tables, {unreadable:N0} unreadable ({contentFromCache} of {sources.Count} archives cached)");
            WorldSummary? world = LoadWorld(folder, searchCache, scanCache, out string worldNote);
            if (world is not null)
            {
                (SearchSegment placed, SearchSegment files) = SearchSources.World(world, names);
                segments.Add(placed);
                segments.Add(files);
            }

            Stage($"search: world ({worldNote})");
            var search = new SearchIndex(segments);
            Stage("search: join");

            Console.WriteLine($"{search.Count:N0} items in {search.Segments.Count:N0} segments, holding {search.Bytes / 1048576.0:N1} MiB of arrays (the inputs above take {(memoryInputs - memoryBefore) / 1048576.0:N0} MiB of managed heap).");
            foreach (IGrouping<SearchKind, SearchSegment> kind in search.Segments.GroupBy(s => s.Kind).OrderBy(g => g.Key))
            {
                Console.WriteLine($"  {kind.Key,-18} {kind.Sum(s => s.Count),12:N0} items {kind.Sum(s => s.Bytes) / 1048576.0,9:N1} MiB");
            }

            Console.WriteLine();
            foreach ((string stage, double seconds) in stages)
            {
                Console.WriteLine($"  {seconds,8:0.000} s  {stage}");
            }

            Console.WriteLine($"  {total.Elapsed.TotalSeconds,8:0.000} s  in all");
            Console.WriteLine($"  process: private {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0:N0} MiB, working set {Process.GetCurrentProcess().WorkingSet64 / 1048576.0:N0} MiB");
            Console.WriteLine();

            if (text.Length > 0)
            {
                Print(search.Search(SearchQuery.Parse(text), limit, cancellationToken: cancellationToken), limit);
            }

            if (bench)
            {
                Bench(search, text, cancellationToken);
            }

            return ExitOk;
        }
        finally
        {
            foreach ((_, FileByteSource source, _) in sources)
            {
                source.Dispose();
            }
        }
    }

    /// <summary>The world summary: cached, or from the world cache (never built here: that is <c>angel9 world</c>'s job).</summary>
    private static WorldSummary? LoadWorld(string folder, SearchCache searchCache, ScanCache scanCache, out string note)
    {
        IReadOnlyList<string> paths = WorldIndexBuilder.FindArchives(folder);
        if (paths.Count == 0)
        {
            note = "no levels.rpf";
            return null;
        }

        WorldArchive[] stamps = [.. paths.Select(p => new WorldArchive(Path.GetFullPath(p), FileStamp.Of(p)))];
        if (searchCache.TryLoadWorld(stamps) is { } cached)
        {
            note = "summary cached";
            return cached;
        }

        using WorldIndex? world = new WorldCache(WorldCache.DefaultDirectory).TryLoad(paths);
        if (world is null)
        {
            note = "not built yet: run angel9 world stats once";
            return null;
        }

        WorldSummary summary = WorldSummary.From(world);
        searchCache.TrySaveWorld(summary);
        note = "summarised from the world cache";
        return summary;
    }

    private static void Print(SearchResults results, int limit)
    {
        Console.WriteLine($"\"{results.Query.Text}\": {results.Total:N0} matches in {results.Elapsed.TotalMilliseconds:0.0} ms");
        if (results.Query.Coordinates is { } at)
        {
            Console.WriteLine($"  Map coordinates: {at.X}, {at.Y}{(float.IsNaN(at.Z) ? string.Empty : $", {at.Z}")}");
        }

        if (results.Query.Joaat is { } joaat)
        {
            Console.WriteLine($"  joaat 0x{joaat:X8}, asset key 0x{results.Query.AssetKey:X16}");
        }

        foreach (SearchGroupResult group in results.Groups)
        {
            Console.WriteLine($"  {group.Group.Title()} ({group.Count:N0})");
            foreach (SearchHit hit in group.Hits.Take(limit))
            {
                string extra = hit.Segment.ExtraAt(hit.Item);
                Console.WriteLine($"    {hit.Name}{(extra.Length > 0 ? $"  [{extra}]" : string.Empty)}  · {hit.Kind.Noun()} in {Path.GetFileName(hit.Segment.Source)}{(hit.ByHash ? " · by hash" : string.Empty)}");
            }
        }

        Console.WriteLine();
    }

    private static void Bench(SearchIndex search, string text, CancellationToken cancellationToken)
    {
        string[] queries = ["a", "pr", "prop", "prop_bench", "bench 01", "door -lod", "flamingo idle", "police", "michael", "_nm", "0x0000000000000001", "xq_no_such_thing_zz", "1200, -800"];
        if (text.Length > 0)
        {
            queries = [.. queries, text];
        }

        Console.WriteLine($"{"Query",-22} {"Matches",12} {"Median ms",10} {"Max ms",8} {"Show all ms",12}");
        foreach (string q in queries)
        {
            SearchQuery query = SearchQuery.Parse(q);
            search.Search(query, 8, cancellationToken: cancellationToken); // warm
            var times = new List<double>();
            SearchResults last = SearchResults.Empty(query);
            for (int i = 0; i < 9; i++)
            {
                last = search.Search(query, 8, cancellationToken: cancellationToken);
                times.Add(last.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            SearchGroup? biggest = last.Groups.MaxBy(g => g.Count)?.Group;
            double all = biggest is { } g ? search.Search(query, 500, g, cancellationToken).Elapsed.TotalMilliseconds : 0;
            Console.WriteLine($"{q,-22} {last.Total,12:N0} {times[times.Count / 2],10:0.0} {times[^1],8:0.0} {all,12:0.0}");
        }
    }
}
