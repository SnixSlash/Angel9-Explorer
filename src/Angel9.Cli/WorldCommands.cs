using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.World;

/// <summary>
/// <c>angel9 world</c>: the map placements of a whole game folder, built once into the world cache.
/// </summary>
internal static class WorldCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    public static Command Build(CancellationToken cancellationToken)
    {
        var command = new Command(
            "world",
            "Map placements of a game folder: entities, prop batches, archetypes, interiors and the LOD tree, "
            + "with each archetype's model. Built once (a few minutes for the full game) and then loaded from the world cache.");
        command.Subcommands.Add(BuildStats(cancellationToken));
        command.Subcommands.Add(BuildQuery(cancellationToken));
        command.Subcommands.Add(BuildExport(cancellationToken));
        command.Subcommands.Add(BuildCache());
        return command;
    }

    private static Option<DirectoryInfo> GameOption()
    {
        var option = new Option<DirectoryInfo>("--game", "-g")
        {
            Description = "The game folder (holding levels.rpf). Defaults to the ANGEL9_GAME environment variable.",
            DefaultValueFactory = _ => new DirectoryInfo(Environment.GetEnvironmentVariable("ANGEL9_GAME") ?? "."),
        };
        option.AcceptExistingOnly();
        return option;
    }

    private static Option<bool> RebuildOption() => new("--rebuild")
    {
        Description = "Build the world again even if it is cached (archives are not rescanned).",
    };

    private static Option<string[]> NamesOption() => new("--names")
    {
        Description = "Extra name lists to load, besides those in the names folder and the model names.",
        AllowMultipleArgumentsPerToken = true,
    };

    private static Command BuildStats(CancellationToken cancellationToken)
    {
        Option<DirectoryInfo> game = GameOption();
        Option<bool> rebuild = RebuildOption();
        var json = new Option<bool>("--json") { Description = "Print the figures as JSON." };
        var command = new Command("stats", "Count what the map holds and check it: entities, batches, archetypes, LOD links, model resolution.")
        {
            game, rebuild, json,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            using WorldIndex world = Load(parseResult.GetValue(game)!, parseResult.GetValue(rebuild), out string origin, cancellationToken);
            if (parseResult.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(
                    world.Stats.ToDictionary(s => s.Key, s => s.Value),
                    new JsonSerializerOptions { WriteIndented = true }));
                return ExitOk;
            }

            Console.WriteLine(origin);
            Console.WriteLine();
            foreach (WorldStat stat in world.Stats)
            {
                string value = stat.Value == Math.Floor(stat.Value) && Math.Abs(stat.Value) < 1e15
                    ? ((long)stat.Value).ToString("N0", CultureInfo.InvariantCulture)
                    : stat.Value.ToString("0.##", CultureInfo.InvariantCulture);
                Console.WriteLine($"{value,16}  {stat.Label}");
            }

            return ExitOk;
        }));
        return command;
    }

    private static Command BuildQuery(CancellationToken cancellationToken)
    {
        Option<DirectoryInfo> game = GameOption();
        var box = new Option<string>("--box") { Description = "An area: x0,y0,x1,y1 in metres (world coordinates, Z up)." };
        var archetype = new Option<string>("--archetype") { Description = "A model name, or its hash in hex (0x…)." };
        var lod = new Option<string>("--lod") { Description = "Only these LOD levels, e.g. hd,lod,slod1,slod2,slod3,slod4,orphan." };
        var limit = new Option<int>("--limit") { Description = "Print at most this many of each kind.", DefaultValueFactory = _ => 50 };
        Option<string[]> lists = NamesOption();
        Option<bool> rebuild = RebuildOption();
        var command = new Command("query", "Find what is placed in an area (--box), or where a model is used (--archetype).")
        {
            game, box, archetype, lod, limit, lists, rebuild,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            string? boxText = parseResult.GetValue(box);
            string? archetypeText = parseResult.GetValue(archetype);
            if ((boxText is null) == (archetypeText is null))
            {
                Console.Error.WriteLine("Give either --box x0,y0,x1,y1 or --archetype <name|hash>.");
                return ExitError;
            }

            HashSet<LodLevel>? levels = ParseLevels(parseResult.GetValue(lod));
            using WorldIndex world = Load(parseResult.GetValue(game)!, parseResult.GetValue(rebuild), out string origin, cancellationToken);
            Console.Error.WriteLine(origin);
            var names = new Names(world, parseResult.GetValue(lists));
            int max = Math.Max(0, parseResult.GetValue(limit));
            return boxText is not null
                ? QueryBox(world, names, ParseBox(boxText), levels, max)
                : QueryArchetype(world, names, ParseHash(archetypeText!), levels, max);
        }));
        return command;
    }

    private static int QueryBox(WorldIndex world, Names names, WorldBox box, HashSet<LodLevel>? levels, int max)
    {
        var clock = Stopwatch.StartNew();
        var entities = new List<int>();
        world.QueryEntities(box, entities, e => levels is null || levels.Contains(e.LodLevel));
        var batches = new List<int>();
        world.QueryBatches(box, batches);
        if (levels is not null)
        {
            batches.RemoveAll(b => !levels.Contains(world.Batches[b].LodLevel));
        }

        double ms = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"{"Entity",9}  {"Kind",-9} {"LOD",-6} {"X",10} {"Y",10} {"Z",8} {"LOD dist",8}  {"Model",-40} Where");
        foreach (int i in entities.Take(max))
        {
            PrintEntity(world, names, i);
        }

        Console.WriteLine($"{entities.Count:N0} entities reach into the area{(entities.Count > max ? $" ({max} shown)" : string.Empty)}.");
        Console.WriteLine();
        Console.WriteLine($"{"Batch",9}  {"LOD",-6} {"Instances",9} {"Centre X",10} {"Centre Y",10}  {"Model",-40} Where");
        long instances = 0;
        foreach (int b in batches)
        {
            instances += world.Batches[b].InstanceCount;
        }

        foreach (int b in batches.Take(max))
        {
            PropBatch batch = world.Batches[b];
            Vector3 centre = (batch.Min + batch.Max) / 2;
            Console.WriteLine($"{b,9}  {Level(batch.LodLevel),-6} {batch.InstanceCount,9:N0} {centre.X,10:F1} {centre.Y,10:F1}  {Cut(names.Of(batch.ArchetypeHash), 40),-40} {Where(world, world.FindDrawable(batch.ArchetypeHash))}");
        }

        Console.WriteLine($"{batches.Count:N0} prop batches ({instances:N0} instances) overlap the area{(batches.Count > max ? $" ({max} shown)" : string.Empty)}.");
        Console.Error.WriteLine($"Query took {ms:F1} ms.");
        return ExitOk;
    }

    private static int QueryArchetype(WorldIndex world, Names names, uint hash, HashSet<LodLevel>? levels, int max)
    {
        Console.WriteLine($"Model {names.Of(hash)} (0x{hash:X8})");
        int definition = world.FindArchetype(hash);
        if (definition >= 0)
        {
            ArchetypeDef a = world.Archetypes[definition];
            Console.WriteLine($"  Archetype: {a.Kind}, LOD distance {a.LodDistance:0.#} m, bounds {Format(a.BoundsMin)} to {Format(a.BoundsMax)}, "
                + $"sphere radius {a.SphereRadius:0.##} m, defined in map file {a.MapFile}");
        }
        else
        {
            Console.WriteLine("  Archetype: no definition found.");
        }

        Console.WriteLine($"  Model:     {Where(world, world.FindDrawable(hash))}");
        ReadOnlySpan<int> users = world.EntitiesOfArchetype(hash);
        var shown = new List<int>();
        foreach (int i in users)
        {
            if (levels is null || levels.Contains(world.Entities[i].LodLevel))
            {
                shown.Add(i);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{"Entity",9}  {"Kind",-9} {"LOD",-6} {"X",10} {"Y",10} {"Z",8} {"LOD dist",8}  {"Model",-40} Where");
        foreach (int i in shown.Take(max))
        {
            PrintEntity(world, names, i);
        }

        Console.WriteLine($"{shown.Count:N0} entities place it{(shown.Count > max ? $" ({max} shown)" : string.Empty)}.");
        int batchCount = 0;
        long instanceCount = 0;
        foreach (PropBatch batch in world.Batches)
        {
            if (batch.ArchetypeHash == hash)
            {
                batchCount++;
                instanceCount += batch.InstanceCount;
            }
        }

        Console.WriteLine($"{batchCount:N0} prop batches place it {instanceCount:N0} times.");
        return shown.Count + batchCount > 0 || definition >= 0 ? ExitOk : ExitPartial;
    }

    private static void PrintEntity(WorldIndex world, Names names, int i)
    {
        WorldEntity e = world.Entities[i];
        string kind = e.Kind switch
        {
            EntityKind.InteriorPlacement => "interior",
            EntityKind.InteriorContent => "inside",
            _ => "map",
        };
        Console.WriteLine($"{i,9}  {kind,-9} {Level(e.LodLevel),-6} {e.Position.X,10:F2} {e.Position.Y,10:F2} {e.Position.Z,8:F2} {world.LodDistance(i),8:0.#}  "
            + $"{Cut(names.Of(e.ArchetypeHash), 40),-40} {Where(world, world.DrawableOf(i))}");
    }

    private static Command BuildExport(CancellationToken cancellationToken)
    {
        Option<DirectoryInfo> game = GameOption();
        var format = new Option<string>("--format") { Description = "csv or json.", DefaultValueFactory = _ => "csv" };
        format.AcceptOnlyFromAmong("csv", "json");
        var what = new Option<string>("--what")
        {
            Description = "entities, batches, instances (of prop batches), archetypes or maps (map files).",
            DefaultValueFactory = _ => "entities",
        };
        what.AcceptOnlyFromAmong("entities", "batches", "instances", "archetypes", "maps");
        var box = new Option<string>("--box") { Description = "Only what lies in this area: x0,y0,x1,y1." };
        var output = new Option<FileInfo>("--output", "-o") { Description = "The file to write; standard output if not given." };
        Option<string[]> lists = NamesOption();
        Option<bool> rebuild = RebuildOption();
        var command = new Command("export", "Write the placements out as CSV, or as a JSON array with one record per line.")
        {
            game, format, what, box, output, lists, rebuild,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            using WorldIndex world = Load(parseResult.GetValue(game)!, parseResult.GetValue(rebuild), out string origin, cancellationToken);
            Console.Error.WriteLine(origin);
            var names = new Names(world, parseResult.GetValue(lists));
            WorldBox? area = parseResult.GetValue(box) is { } text ? ParseBox(text) : null;
            FileInfo? file = parseResult.GetValue(output);
            using TextWriter writer = file is null
                ? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16)
                : new StreamWriter(file.FullName, false, new UTF8Encoding(false), 1 << 16);
            var exporter = new WorldExporter(world, names, writer, parseResult.GetValue(format) == "json");
            long count = parseResult.GetValue(what) switch
            {
                "batches" => exporter.Batches(area),
                "instances" => exporter.Instances(area, cancellationToken),
                "archetypes" => exporter.Archetypes(),
                "maps" => exporter.Maps(),
                _ => exporter.Entities(area),
            };
            writer.Flush();
            Console.Error.WriteLine($"{count:N0} records written{(file is null ? "." : $" to {file.FullName}.")}");
            return cancellationToken.IsCancellationRequested ? ExitPartial : ExitOk;
        }));
        return command;
    }

    private static Command BuildCache()
    {
        var clear = new Option<bool>("--clear") { Description = "Delete every cached world (the scan cache is left alone)." };
        var command = new Command("cache", "Show where built worlds are cached, or clear them.") { clear };
        command.SetAction(parseResult => Guard(() =>
        {
            var cache = new WorldCache(WorldCache.DefaultDirectory);
            if (parseResult.GetValue(clear))
            {
                Console.WriteLine($"Deleted {cache.Clear()} cached worlds.");
                return ExitOk;
            }

            (int count, long bytes) = cache.Measure();
            Console.WriteLine($"Folder: {cache.Directory}");
            Console.WriteLine($"Worlds: {count} ({bytes / 1e6:N0} MB)");
            return ExitOk;
        }));
        return command;
    }

    internal static WorldIndex Load(DirectoryInfo game, bool rebuild, out string origin, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> archives = WorldIndexBuilder.FindArchives(game.FullName);
        if (archives.Count == 0)
        {
            throw new IOException($"No .rpf archives under {game.FullName}. Give the game folder with --game.");
        }

        var clock = Stopwatch.StartNew();
        var progress = new ConsoleProgress<WorldBuildProgress>(p => p.Total > 0 ? $"{p.Stage}: {p.Done * 100 / p.Total}%" : p.Stage);
        WorldIndex world = WorldCache.LoadOrBuild(
            archives,
            new WorldCache(WorldCache.DefaultDirectory),
            new ScanCache(ScanCache.DefaultDirectory),
            out bool fromCache,
            rebuild,
            progress: progress,
            cancellationToken: cancellationToken);
        progress.Clear();
        origin = fromCache
            ? $"World of {archives.Count} archives loaded from the world cache in {clock.Elapsed.TotalSeconds:F1} s."
            : $"World of {archives.Count} archives built in {clock.Elapsed.TotalSeconds:F0} s and cached.";
        return world;
    }

    internal static WorldBox ParseBox(string text)
    {
        float[] values = [.. text.Split(',', StringSplitOptions.TrimEntries).Select(v => float.Parse(v, CultureInfo.InvariantCulture))];
        if (values.Length != 4)
        {
            throw new FormatException("An area is four numbers: x0,y0,x1,y1.");
        }

        return WorldBox.Area(values[0], values[1], values[2], values[3]);
    }

    private static uint ParseHash(string text)
    {
        string digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, null, out uint hash)
            ? hash
            : Joaat.HashName(text);
    }

    private static HashSet<LodLevel>? ParseLevels(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var levels = new HashSet<LodLevel>();
        foreach (string part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            levels.Add(part.ToLowerInvariant() switch
            {
                "hd" => LodLevel.Hd,
                "lod" => LodLevel.Lod,
                "slod1" => LodLevel.Slod1,
                "slod2" => LodLevel.Slod2,
                "slod3" => LodLevel.Slod3,
                "slod4" => LodLevel.Slod4,
                "orphan" or "orphanhd" => LodLevel.OrphanHd,
                _ => throw new FormatException($"Unknown LOD level \"{part}\"; use hd, lod, slod1–slod4 or orphan."),
            });
        }

        return levels;
    }

    internal static string Level(LodLevel level) => level switch
    {
        LodLevel.Hd => "HD",
        LodLevel.Lod => "LOD",
        LodLevel.Slod1 => "SLOD1",
        LodLevel.Slod2 => "SLOD2",
        LodLevel.Slod3 => "SLOD3",
        LodLevel.Slod4 => "SLOD4",
        LodLevel.OrphanHd => "HD*",
        _ => ((int)level).ToString(CultureInfo.InvariantCulture),
    };

    internal static string Where(WorldIndex world, DrawableRef? drawable)
    {
        if (drawable is not { } d)
        {
            return "(no model found)";
        }

        string archive = Path.GetFileName(world.Archives[d.Archive].Path);
        return d.DictionaryIndex == DrawableRef.NotInDictionary
            ? $"{archive} @ 0x{d.EntryOffset:X}"
            : $"{archive} @ 0x{d.EntryOffset:X} [{d.DictionaryIndex}]";
    }

    private static string Format(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:0.##}, {v.Y:0.##}, {v.Z:0.##})");

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Stopped.");
            return ExitPartial;
        }
    }

    /// <summary>Hashes shown as names: model names read from the models, then the name lists.</summary>
    internal sealed class Names(WorldIndex world, string[]? extraLists)
    {
        private readonly NameDictionary _lists = new NameStore(NameStore.DefaultDirectory).Load(extraLists);

        public string Of(uint hash) => world.NameOf(hash) ?? _lists.Find(hash) ?? $"0x{hash:X8}";

        /// <summary>The name, or empty when it is not known.</summary>
        public string Known(uint hash) => world.NameOf(hash) ?? _lists.Find(hash) ?? string.Empty;
    }
}
