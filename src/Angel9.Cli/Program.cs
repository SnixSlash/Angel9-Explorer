using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

const int ExitOk = 0;
const int ExitError = 1;
const int ExitPartial = 2;

// Carries the caches and name lists over from the Edge9 (or Rpf9) folder once.
AppDataFolder.Prepare();

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
jsonOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // let the command finish cleanly and report what it has
    cancellation.Cancel();
};

var rootCommand = new RootCommand("Research tool for Rockstar RPF9 archives.")
{
    BuildProbeCommand(),
    BuildListCommand(),
    BuildExtractCommand(),
    BuildExportCommand(),
    BuildTexturesCommand(),
    BuildMetadataCommand(),
    BuildModelsCommand(),
    BuildUsageCommand(),
    BuildNamesCommand(),
    BuildCacheCommand(),
    WorldCommands.Build(cancellation.Token),
    AnimCommands.Build(cancellation.Token),
    SearchCommands.Build(cancellation.Token),
    JobCommands.Build(cancellation.Token),
    VideoCommands.Build(cancellation.Token),
    ScriptCommands.Build(cancellation.Token),
};
foreach (Command media in MediaCommands.Build(cancellation.Token))
{
    rootCommand.Subcommands.Add(media);
}

foreach (Command compare in CompareCommands.Build(cancellation.Token))
{
    rootCommand.Subcommands.Add(compare);
}

foreach (Command physics in PhysicsCommands.Build(cancellation.Token))
{
    rootCommand.Subcommands.Add(physics);
}

return rootCommand.Parse(args).Invoke();

Command BuildProbeCommand()
{
    Argument<FileInfo> file = FileArgument("The file to inspect.");
    var json = new Option<bool>("--json") { Description = "Print the result as JSON." };
    var command = new Command("probe", "Identify a file and print its RPF9 header fields.") { file, json };
    command.SetAction(parseResult => Guard(() =>
    {
        ProbeResult result = FileProbe.Probe(parseResult.GetValue(file)!.FullName);
        if (parseResult.GetValue(json))
        {
            Console.WriteLine(JsonSerializer.Serialize(result, jsonOptions));
            return ExitOk;
        }

        Console.WriteLine($"Path:        {result.Path}");
        Console.WriteLine($"Size:        {result.Length} bytes");
        Console.WriteLine($"Kind:        {result.Kind.DisplayName()}");
        if (result.Header is { } header)
        {
            Console.WriteLine($"Data offset: 0x{header.DataOffset:X} (reported meaning, unverified)");
        }

        if (result.HeaderMissing)
        {
            Console.WriteLine("Header:      missing: the file starts with zeros, as an unfinished download does. The kind comes from the file name.");
        }

        return ExitOk;
    }));
    return command;
}

Command BuildListCommand()
{
    Argument<FileInfo> file = FileArgument("The archive to scan.");
    Option<string> query = QueryOption();
    var json = new Option<bool>("--json") { Description = "Print the entries as JSON." };
    var limit = new Option<int?>("--limit") { Description = "Print at most this many entries." };
    Option<bool> rescan = RescanOption();
    var command = new Command("list", "Scan an archive and list the files found in it.") { file, query, json, limit, rescan };
    command.SetAction(parseResult => Guard(() =>
    {
        using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
        IndexResult result = LoadIndex(source, parseResult.GetValue(rescan));
        ArchiveIndex index = result.Index;
        List<ArchiveEntry> matches = Filter(index, parseResult.GetValue(query));
        IEnumerable<ArchiveEntry> shown = parseResult.GetValue(limit) is { } max ? matches.Take(Math.Max(0, max)) : matches;

        if (parseResult.GetValue(json))
        {
            Console.WriteLine(JsonSerializer.Serialize(
                new
                {
                    file = source.Path,
                    source = index.Source,
                    fromCache = result.FromCache,
                    complete = index.IsComplete,
                    total = index.Entries.Count,
                    matching = matches.Count,
                    entries = shown.Select(entry => new
                    {
                        entry.Name,
                        entry.Label,
                        entry.FileName,
                        entry.Kind,
                        type = entry.TypeName,
                        category = entry.Category,
                        entry.Offset,
                        entry.StoredSize,
                        entry.DecodedSize,
                        chunks = entry.Chunks.Length,
                    }),
                },
                jsonOptions));
        }
        else
        {
            Console.WriteLine($"{"Offset",-12}{"Type",-22}{"Size",12}{"Stored",12}{"Chunks",8}  Name");
            foreach (ArchiveEntry entry in shown)
            {
                Console.WriteLine(
                    $"{entry.Offset,-12:X10}{entry.TypeName,-22}{entry.DecodedSize,12}{entry.StoredSize,12}{entry.Chunks.Length,8}  {entry.DisplayName}");
            }

            Console.WriteLine();
            Console.WriteLine(
                $"{matches.Count} of {index.Entries.Count} entries match. Index: {index.Source.ToString().ToLowerInvariant()}"
                + (result.CachedAtUtc is { } cachedAt ? $", from the scan cache (scanned {cachedAt.ToLocalTime():yyyy-MM-dd HH:mm})" : string.Empty)
                + (index.IsComplete ? "." : ", incomplete (scan was stopped)."));
        }

        return index.IsComplete ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildExtractCommand()
{
    Argument<FileInfo> file = FileArgument("The archive to extract from.");
    Option<string> query = QueryOption();
    var output = new Option<DirectoryInfo>("--output", "-o") { Description = "Folder to write into.", Required = true };
    var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that already exist. They are skipped otherwise." };
    Option<bool> rescan = RescanOption();
    var command = new Command("extract", "Scan an archive and write the files found in it to a folder.") { file, query, output, overwrite, rescan };
    command.SetAction(parseResult => Guard(() =>
    {
        using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
        ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
        List<ArchiveEntry> matches = Filter(index, parseResult.GetValue(query));
        string directory = parseResult.GetValue(output)!.FullName;

        var progress = new ConsoleProgress<ExtractProgress>(p => $"Extracting {p.Completed} of {p.Total}");
        ExtractSummary summary = EntryExtractor.Extract(
            source, matches, directory, parseResult.GetValue(overwrite), progress, cancellation.Token);
        progress.Clear();

        Console.WriteLine($"{summary.Extracted} extracted, {summary.Skipped} skipped (already there), {summary.Failed} failed.");
        Console.WriteLine($"Folder: {directory}");
        foreach (string error in summary.Errors)
        {
            Console.Error.WriteLine(error);
        }

        if (summary.Cancelled)
        {
            Console.Error.WriteLine("Stopped before finishing.");
        }

        return summary.Failed == 0 && !summary.Cancelled && index.IsComplete ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildExportCommand()
{
    var file = new Argument<FileInfo>("file") { Description = "The archive (or, with --queue, a .ttpf pool) to export from; not needed with --area.", Arity = ArgumentArity.ZeroOrOne };
    file.AcceptExistingOnly();
    Option<string> query = QueryOption();
    var output = new Option<DirectoryInfo>("--output", "-o") { Description = "Folder to write into.", Required = true };
    var models = new Option<string>("--models") { Description = "glb (textures inside), fbx (binary FBX 7.4, textures inside) or obj (with MTL and PNG).", DefaultValueFactory = _ => "glb" };
    models.AcceptOnlyFromAmong("glb", "obj", "fbx");
    var textures = new Option<string>("--textures") { Description = "png (the top level) or dds (every level, as stored).", DefaultValueFactory = _ => "png" };
    textures.AcceptOnlyFromAmong("png", "dds");
    var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that already exist. They are skipped otherwise." };
    var lists = NamesOption();
    Option<bool> rescan = RescanOption();
    var queue = new Option<bool>("--queue")
    {
        Description = "Run as a job kept in the jobs folder: Ctrl+C pauses it, 'angel9 jobs resume' carries on where it stopped, and the app's Jobs panel shows it. "
            + "A whole archive goes into a folder per kind (models, textures, metadata, audio, other).",
    };
    var parts = new Option<bool>("--parts") { Description = "With --queue: the one entry the filter keeps is a dictionary; export each of its models or textures as an item of its own." };
    var area = new Option<string>("--area") { Description = "With --game: export the models placed in an area of the map, x0,y0,x1,y1 in metres, and a placements.csv. Always a job." };
    var game = new Option<DirectoryInfo>("--game", "-g") { Description = "The game folder, for --area. Defaults to the ANGEL9_GAME environment variable." };
    var allLods = new Option<bool>("--all-lods") { Description = "With --area: also the far stand-ins (LOD and SLOD), not only the most detailed placements." };
    var command = new Command(
        "export",
        "Write entries out in the form that suits each: models as GLB, FBX or OBJ, texture dictionaries as images, "
        + "metadata as XML, text tables as text, audio as one Ogg Opus file per stream, anything else as it is.")
    {
        file, query, output, models, textures, overwrite, lists, rescan, queue, parts, area, game, allLods,
    };
    command.SetAction(parseResult => Guard(() =>
    {
        var settings = new Angel9.Formats.Export.Jobs.ExportJobSettings(
            parseResult.GetValue(output)!.FullName,
            parseResult.GetValue(models) switch { "obj" => Angel9.Formats.Export.ModelFileFormat.Obj, "fbx" => Angel9.Formats.Export.ModelFileFormat.Fbx, _ => Angel9.Formats.Export.ModelFileFormat.Glb },
            parseResult.GetValue(textures) == "dds" ? Angel9.Formats.Export.TextureFileFormat.Dds : Angel9.Formats.Export.TextureFileFormat.Png,
            parseResult.GetValue(overwrite));
        NameDictionary jobNames = new NameStore(NameStore.DefaultDirectory).Load(parseResult.GetValue(lists));
        if (parseResult.GetValue(area) is { } areaText)
        {
            string folder = (parseResult.GetValue(game)?.FullName ?? Environment.GetEnvironmentVariable("ANGEL9_GAME")) ?? throw new IOException("--area needs the game folder: --game <folder>.");
            Angel9.Formats.World.WorldBox box = WorldCommands.ParseBox(areaText);
            using Angel9.Formats.World.WorldIndex world = WorldCommands.Load(new DirectoryInfo(folder), rebuild: false, out string origin, cancellation.Token);
            Console.WriteLine(origin);
            Angel9.Formats.Export.Jobs.ExportJob areaJob = Angel9.Formats.Export.Jobs.ExportJobPlanner.MapArea(
                Angel9.Formats.Export.Jobs.ExportJob.DefaultRoot, world, box, !parseResult.GetValue(allLods), settings, jobNames, cancellation.Token);
            return JobCommands.Run(areaJob, jobNames, cancellation.Token);
        }

        string archivePath = parseResult.GetValue(file)?.FullName ?? throw new IOException("Give the archive to export from (or --area and --game for an area of the map).");
        if (parseResult.GetValue(queue) && FileProbe.Probe(archivePath).Kind == FileKind.TexturePool)
        {
            using var poolFile = new FileByteSource(archivePath);
            TexturePool pool = TexturePool.Open(poolFile);
            TextureInfo[] chosen = [.. pool.Textures.Where(t => string.IsNullOrEmpty(parseResult.GetValue(query)) || t.Name.Contains(parseResult.GetValue(query)!, StringComparison.OrdinalIgnoreCase))];
            Angel9.Formats.Export.Jobs.ExportJob poolJob = Angel9.Formats.Export.Jobs.ExportJobPlanner.Pool(
                Angel9.Formats.Export.Jobs.ExportJob.DefaultRoot, archivePath, chosen, settings, poolName: TextureLibrary.PoolName(archivePath));
            return JobCommands.Run(poolJob, jobNames, cancellation.Token);
        }

        using var source = new FileByteSource(archivePath);
        ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
        List<ArchiveEntry> matches = Filter(index, parseResult.GetValue(query));
        string directory = parseResult.GetValue(output)!.FullName;
        if (parseResult.GetValue(queue))
        {
            Angel9.Formats.Export.Jobs.ExportJob job;
            if (parseResult.GetValue(parts))
            {
                if (matches.Count != 1)
                {
                    throw new IOException($"--parts needs a filter that keeps exactly one entry; {matches.Count:N0} match.");
                }

                job = Angel9.Formats.Export.Jobs.ExportJobPlanner.Dictionary(
                    Angel9.Formats.Export.Jobs.ExportJob.DefaultRoot, source, archivePath, index, matches[0], settings, jobNames, cancellation.Token);
            }
            else
            {
                string? filter = parseResult.GetValue(query);
                job = Angel9.Formats.Export.Jobs.ExportJobPlanner.Archive(
                    Angel9.Formats.Export.Jobs.ExportJob.DefaultRoot, archivePath, matches, settings, string.IsNullOrEmpty(filter) ? null : $"{Path.GetFileName(archivePath)}, {filter}");
            }

            return JobCommands.Run(job, jobNames, cancellation.Token);
        }

        // Models look for textures in the archive itself and in the pools near it.
        using var library = new TextureLibrary();
        if (matches.Any(e => e.Category == EntryCategory.Models))
        {
            string archiveName = Path.GetFileName(archivePath);
            library.AddLater(archivePath, archiveName, (p, ct) => ArchiveTextureIndex.Build(source, index, archiveName, p, ct));
            foreach (string pool in TextureLibrary.NearbyPools(archivePath))
            {
                string poolName = TextureLibrary.PoolName(pool);
                library.AddLater(pool, poolName, (_, _) => SourceTextureLookup.OpenPool(pool, poolName));
            }
        }

        var options = new Angel9.Formats.Export.ExportOptions
        {
            Models = settings.Models,
            Textures = settings.Textures,
            Overwrite = settings.Overwrite,
            Names = jobNames,
            TextureLookup = library,
        };
        foreach (var group in matches.GroupBy(e => Angel9.Formats.Export.EntryExporter.Describe(e, options)).OrderByDescending(g => g.Count()))
        {
            Console.WriteLine($"{group.Count(),8:N0} as {group.Key}");
        }

        var progress = new ConsoleProgress<ExtractProgress>(p => $"Exporting {p.Completed} of {p.Total}");
        Angel9.Formats.Export.ExportResult result = Angel9.Formats.Export.EntryExporter.Export(source, index, matches, directory, options, progress, cancellation.Token);
        progress.Clear();

        Console.WriteLine($"{result.Files:N0} files written for {result.Entries:N0} entries, {result.Skipped:N0} skipped (already there), {result.Failed:N0} failed.");
        Console.WriteLine($"Folder: {directory}");
        foreach (string error in result.Errors)
        {
            Console.Error.WriteLine(error);
        }

        if (result.Cancelled)
        {
            Console.Error.WriteLine("Stopped before finishing.");
        }

        return result.Failed == 0 && !result.Cancelled && index.IsComplete ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildTexturesCommand()
{
    Argument<FileInfo> file = FileArgument("An archive, or a .ttpf texture pool.");
    var name = new Option<string>("--name", "-n") { Description = "Only textures whose name contains this text." };
    var output = new Option<DirectoryInfo>("--export", "-o") { Description = "Folder to export the textures into." };
    var format = new Option<string>("--format") { Description = "png (the top level; a cube as a cross of its six faces) or dds (every level, as stored).", DefaultValueFactory = _ => "png" };
    format.AcceptOnlyFromAmong("png", "dds");
    var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that already exist." };
    var json = new Option<bool>("--json") { Description = "Print the textures as JSON." };
    Option<bool> rescan = RescanOption();
    var command = new Command("textures", "List the textures in texture dictionaries, models or a texture pool, and optionally export them.")
    {
        file, name, output, format, overwrite, json, rescan,
    };
    command.SetAction(parseResult => Guard(() =>
    {
        using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
        TilingRules rules = TilingRules.Default;
        string? filter = parseResult.GetValue(name);
        var problems = 0;
        var sets = new List<(string Source, ITextureSource Textures)>();

        if (FileProbe.Probe(source.Path, source).Kind == FileKind.TexturePool)
        {
            sets.Add((Path.GetFileNameWithoutExtension(source.Path), TexturePool.Open(source)));
        }
        else
        {
            ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
            // Texture dictionaries and models (which may embed textures); the scan says which resources are which.
            ArchiveEntry[] resources = [.. index.Entries.Where(e => ResourceAssembler.LooksLikeRoot(e)
                && (e.Category is EntryCategory.Textures or EntryCategory.Models || e.Content == ContentKind.NotChecked))];
            var progress = new ConsoleProgress<int>(done => $"Reading resources: {done} of {resources.Length}");
            for (int i = 0; i < resources.Length && !cancellation.IsCancellationRequested; i++)
            {
                progress.Report(i);
                try
                {
                    ResourceData data = ResourceAssembler.Assemble(source, index, resources[i], cancellation.Token);
                    if (ResourceTextures.Find(data).Textures is { } textures)
                    {
                        sets.Add((Path.GetFileNameWithoutExtension(resources[i].Name), textures));
                    }
                }
                catch (InvalidDataException ex)
                {
                    problems++;
                    Console.Error.WriteLine($"{resources[i].Name}: {ex.Message}");
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            progress.Clear();
        }

        var shown = sets
            .SelectMany(set => set.Textures.Textures.Select(texture => (set.Source, set.Textures, Texture: texture)))
            .Where(item => filter is null || item.Texture.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (parseResult.GetValue(json))
        {
            Console.WriteLine(JsonSerializer.Serialize(
                shown.Select(item => new
                {
                    source = item.Source,
                    item.Texture.Index,
                    item.Texture.Name,
                    item.Texture.NameHash,
                    item.Texture.AssetKey,
                    item.Texture.Width,
                    item.Texture.Height,
                    item.Texture.Depth,
                    shape = item.Texture.ShapeText,
                    format = item.Texture.Format.Name,
                    mips = item.Texture.MipCount,
                    tileBytes = item.Texture.TileBytes,
                    item.Texture.DataOffset,
                    item.Texture.DataLength,
                    item.Texture.Problem,
                    item.Texture.Note,
                }),
                jsonOptions));
        }
        else
        {
            Console.WriteLine($"{"Source",-24}{"Size",-12}{"Format",-22}{"Mips",5}  Name");
            foreach ((string set, _, TextureInfo texture) in shown)
            {
                string status = texture.Problem is { } problem ? $"  [cannot show: {problem}]" : texture.Note is { } note ? $"  [note: {note}]" : string.Empty;
                Console.WriteLine($"{set,-24}{$"{texture.Width}x{texture.Height}",-12}{texture.Format.Name,-22}{texture.MipCount,5}  {texture.Name}{status}");
            }

            Console.WriteLine();
            Console.WriteLine($"{shown.Count} textures in {sets.Count} {(sets.Count == 1 ? "source" : "sources")}.");
        }

        if (parseResult.GetValue(output) is { } directory)
        {
            bool dds = parseResult.GetValue(format) == "dds";
            int written = 0, skipped = 0;
            var progress = new ConsoleProgress<int>(done => $"Exporting {done} of {shown.Count}");
            for (int i = 0; i < shown.Count && !cancellation.IsCancellationRequested; i++)
            {
                progress.Report(i);
                (string set, ITextureSource textures, TextureInfo texture) = shown[i];
                string target = SafePath.Combine(directory.FullName, $"{set}/{texture.Name}.{(dds ? "dds" : "png")}");
                if (!parseResult.GetValue(overwrite) && File.Exists(target))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var stream = new MemoryStream();
                    if (dds)
                    {
                        TextureExport.WriteDds(stream, textures, texture, rules);
                    }
                    else
                    {
                        TextureExport.WritePng(stream, textures, texture, 0, rules);
                    }

                    File.WriteAllBytes(target, stream.ToArray());
                    written++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
                {
                    problems++;
                    Console.Error.WriteLine($"{set}/{texture.Name}: {ex.Message}");
                }
            }

            progress.Clear();
            Console.WriteLine($"{written} exported, {skipped} skipped (already there) to {directory.FullName}.");
        }

        return problems == 0 ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildMetadataCommand()
{
    Argument<FileInfo> file = FileArgument("An archive, or a PSIN or RBF0 file.");
    Option<string> query = QueryOption();
    var output = new Option<DirectoryInfo>("--export", "-o") { Description = "Folder to write each decoded entry into (.xml, or .txt for text tables)." };
    var lists = NamesOption();
    var overwrite = new Option<bool>("--overwrite") { Description = "Replace files that already exist." };
    Option<bool> rescan = RescanOption();
    var command = new Command("metadata", "Decode PSIN, RBF0 and metadata resources to XML (text tables to text). A single file is printed.")
    {
        file, query, output, lists, overwrite, rescan,
    };
    command.SetAction(parseResult => Guard(() =>
    {
        using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
        NameDictionary names = new NameStore(NameStore.DefaultDirectory).Load(parseResult.GetValue(lists));

        // An archive whose header has not been downloaded yet is still scanned.
        if (FileProbe.Probe(source.Path, source).Kind != FileKind.Archive)
        {
            if (source.Length > 256 << 20)
            {
                Console.Error.WriteLine("The file is too large to decode as metadata.");
                return ExitError;
            }

            byte[] data = new byte[source.Length];
            source.Read(0, data);
            try
            {
                if (MetadataDecoder.TryDecode(data, names) is not { } decoded)
                {
                    Console.Error.WriteLine("Not a PSIN or RBF0 file.");
                    return ExitError;
                }

                Console.Error.WriteLine(decoded.Description + ".");
                foreach (string note in decoded.Notes)
                {
                    Console.Error.WriteLine("Note: " + note);
                }

                Console.WriteLine(decoded.Text);
                return ExitOk;
            }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitError;
            }
        }

        ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
        List<ArchiveEntry> candidates = [.. Filter(index, parseResult.GetValue(query)).Where(e => e.Kind is FileKind.Psin or FileKind.Rbf or FileKind.Resource)];
        DirectoryInfo? directory = parseResult.GetValue(output);
        var decoder = new EntryDecoder(source);
        int found = 0, written = 0, failed = 0;
        var progress = new ConsoleProgress<int>(done => $"Decoding {done} of {candidates.Count}");
        for (int i = 0; i < candidates.Count && !cancellation.IsCancellationRequested; i++)
        {
            progress.Report(i);
            ArchiveEntry entry = candidates[i];
            DecodedMetadata? decoded;
            try
            {
                if (entry.Kind == FileKind.Resource)
                {
                    using var start = new MemoryStream();
                    start.Write(decoder.DecodeChunk(entry.Chunks[0]));
                    if (!MetaResource.LooksLikeMeta(start.GetBuffer().AsSpan(0, (int)start.Length)))
                    {
                        continue;
                    }

                    decoded = MetadataDecoder.TryDecode(MetaResource.Assemble(source, index, entry, cancellation.Token), names);
                }
                else
                {
                    using var data = new MemoryStream();
                    decoder.CopyTo(entry, data, cancellation.Token);
                    decoded = MetadataDecoder.TryDecode(data.ToArray(), names);
                }
            }
            catch (InvalidDataException ex)
            {
                progress.Clear();
                Console.Error.WriteLine($"{entry.DisplayName}: {ex.Message}");
                failed++;
                continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (decoded is null)
            {
                continue;
            }

            found++;
            progress.Clear();
            Console.WriteLine($"{entry.Offset,-12:X10}{entry.DisplayName,-40}  {decoded.Description}");
            if (directory is not null)
            {
                string extension = decoded.Description.StartsWith("Text table", StringComparison.Ordinal) ? ".txt" : ".xml";
                string target = SafePath.Combine(directory.FullName, Path.ChangeExtension(entry.FileName, extension));
                if (parseResult.GetValue(overwrite) || !File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllText(target, decoded.Text);
                    written++;
                }
            }
        }

        progress.Clear();
        Console.WriteLine();
        Console.WriteLine($"{found} metadata entries decoded, {failed} could not be read, {names.Count} names known."
            + (directory is null ? string.Empty : $" {written} written to {directory.FullName}."));
        return failed == 0 && !cancellation.IsCancellationRequested ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildModelsCommand()
{
    Argument<FileInfo> file = FileArgument("The archive to look for models in.");
    Option<string> query = QueryOption();
    var output = new Option<DirectoryInfo>("--export", "-o") { Description = "Folder to export each drawable into." };
    var format = new Option<string>("--format") { Description = "glb (one file, textures inside), fbx (binary FBX 7.4, textures inside) or obj (with MTL and PNG).", DefaultValueFactory = _ => "glb" };
    format.AcceptOnlyFromAmong("glb", "obj", "fbx");
    var lod = new Option<int>("--lod") { Description = "Level of detail to export, 0 = most detailed; the nearest one present is used.", DefaultValueFactory = _ => 0 };
    var lists = NamesOption();
    var textureFiles = new Option<string[]>("--textures")
    {
        Description = "More archives, .ttpf pools or folders (searched for both) to take textures from. "
            + "The archive's own texture dictionaries and the pools near it (beside it and in data/ttdb folders) are always used.",
        AllowMultipleArgumentsPerToken = true,
    };
    Option<bool> rescan = RescanOption();
    var command = new Command("models", "List the drawables in an archive's model resources, and optionally export them.")
    {
        file, query, output, format, lod, lists, textureFiles, rescan,
    };
    command.SetAction(parseResult => Guard(() =>
    {
        string archivePath = parseResult.GetValue(file)!.FullName;
        using var source = new FileByteSource(archivePath);
        NameDictionary names = new NameStore(NameStore.DefaultDirectory).Load(parseResult.GetValue(lists));
        ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
        ArchiveEntry[] resources = [.. Filter(index, parseResult.GetValue(query)).Where(e => ResourceAssembler.LooksLikeRoot(e)
            && (e.Category == EntryCategory.Models || e.Content == ContentKind.NotChecked))];
        DirectoryInfo? directory = parseResult.GetValue(output);

        // Textures from elsewhere matter only for exports.
        using var library = new TextureLibrary();
        if (directory is not null)
        {
            string archiveName = Path.GetFileName(archivePath);
            library.AddLater(archivePath, archiveName, (p, ct) => ArchiveTextureIndex.Build(source, index, archiveName, p, ct));
            foreach (string pool in TextureLibrary.NearbyPools(archivePath))
            {
                string poolName = TextureLibrary.PoolName(pool);
                library.AddLater(pool, poolName, (_, _) => SourceTextureLookup.OpenPool(pool, poolName));
            }

            AddTextureFiles(library, parseResult.GetValue(textureFiles) ?? [], archivePath, parseResult.GetValue(rescan));
            var indexing = new ConsoleProgress<string>(text => text);
            library.BuildPendingAsync(indexing).GetAwaiter().GetResult();
            indexing.Clear();
            Console.WriteLine("Texture sources:");
            foreach (string line in library.Summary)
            {
                Console.WriteLine($"  {line}");
            }

            Console.WriteLine();
        }

        string modelFormat = parseResult.GetValue(format) ?? "glb";
        int wantedLod = parseResult.GetValue(lod);
        int drawables = 0, exported = 0, failed = 0;
        var progress = new ConsoleProgress<int>(done => $"Reading resources: {done} of {resources.Length}");
        for (int i = 0; i < resources.Length && !cancellation.IsCancellationRequested; i++)
        {
            progress.Report(i);
            ArchiveEntry entry = resources[i];
            ModelResource? models;
            try
            {
                models = ModelResource.TryRead(ResourceAssembler.Assemble(source, index, entry, cancellation.Token), names);
            }
            catch (InvalidDataException)
            {
                continue; // not a model, or not assembled; textures and metadata have their own commands
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (models is null)
            {
                continue;
            }

            progress.Clear();
            foreach (DrawableInfo drawable in models.Drawables)
            {
                drawables++;
                string lods = drawable.Lods.Count == 0 ? "no geometry" : $"LOD {string.Join(" ", drawable.Lods)}";
                Console.WriteLine($"{entry.Offset,-12:X10}{entry.DisplayName,-32}  {models.Kind,-20} {drawable.Name}  ({lods})");
                if (directory is null || drawable.Lods.Count == 0)
                {
                    continue;
                }

                int chosen = drawable.Lods.OrderBy(l => Math.Abs(l - wantedLod)).First();
                try
                {
                    Model model = models.Decode(drawable, chosen, names, TilingRules.Default, 2048 * 2048, library);
                    // "prop_bin_0000001010" for a lone drawable named like its entry, else "<entry>_<drawable>".
                    string entryStem = Path.GetFileNameWithoutExtension(entry.FileName);
                    string stem = SafePath.SanitizeSegment(models.Drawables.Count == 1 && drawable.ShortName == entry.Label
                        ? entryStem
                        : $"{entryStem}_{drawable.ShortName}");
                    string target = Path.Combine(directory.FullName, $"{stem}_lod{chosen}.{modelFormat}");
                    Directory.CreateDirectory(directory.FullName);
                    if (modelFormat != "obj")
                    {
                        using var stream = new FileStream(target, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                        if (modelFormat == "fbx")
                        {
                            ModelExport.WriteFbx(model, stream);
                        }
                        else
                        {
                            ModelExport.WriteGlb(model, stream);
                        }
                    }
                    else
                    {
                        ModelExport.WriteObj(model, target);
                    }

                    exported++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    failed++;
                    Console.Error.WriteLine($"{entry.DisplayName} / {drawable.Name}: {ex.Message}");
                }
            }
        }

        progress.Clear();
        Console.WriteLine();
        Console.WriteLine($"{drawables} drawables found."
            + (directory is null ? string.Empty : $" {exported} exported to {directory.FullName}, {failed} failed."));
        return failed == 0 && !cancellation.IsCancellationRequested ? ExitOk : ExitPartial;
    }));
    return command;
}

Command BuildUsageCommand()
{
    var paths = new Argument<string[]>("paths")
    {
        Description = "Archives, pools, or folders (every .rpf and .ttpf below them).",
        Arity = ArgumentArity.OneOrMore,
    };
    var users = new Option<string[]>("--users")
    {
        Description = "Texture names or asset keys (hex) to list the models of.",
        AllowMultipleArgumentsPerToken = true,
    };
    var details = new Option<bool>("--details") { Description = "Also count how materials keep texture references, and which shader parameters they fill." };
    var saveNames = new Option<bool>("--save-names") { Description = "Write the texture names found into the names folder, so the other commands use them too." };
    Option<string[]> lists = NamesOption();
    Option<bool> rescan = RescanOption();
    var command = new Command("usage", "Find which textures the models use, name pool textures from that, and report how many are named.")
    {
        paths, users, details, saveNames, lists, rescan,
    };
    command.SetAction(parseResult => Guard(() =>
    {
        var archives = new List<string>();
        var pools = new List<(string Path, string Folder)>();
        foreach (string item in parseResult.GetValue(paths)!)
        {
            string full = Path.GetFullPath(item);
            bool folder = Directory.Exists(full);
            IEnumerable<string> files = folder ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories) : [full];
            foreach (string file in files.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (file.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                {
                    archives.Add(file);
                }
                else if (file.EndsWith(".ttpf", StringComparison.OrdinalIgnoreCase))
                {
                    string where = folder ? Path.GetRelativePath(full, Path.GetDirectoryName(file)!) : Path.GetDirectoryName(file)!;
                    pools.Add((file, where.Replace('\\', '/')));
                }
            }
        }

        var cache = new TextureUsageCache(TextureUsageCache.DefaultDirectory);
        int namerVersion = new ContentNamer().Version;
        var harvested = new List<ArchiveTextureUsage>();
        bool showDetails = parseResult.GetValue(details);
        Console.WriteLine($"{"Archive",-28} {"Resources",10} {"Failed",7} {"Models",9} {"Uses",10} {"As text",9} {"Key only",9} {"Hash only",9} {"Guessed",9} {"Seconds",8}");
        foreach (string archivePath in archives)
        {
            if (cancellation.IsCancellationRequested)
            {
                break;
            }

            var timer = System.Diagnostics.Stopwatch.StartNew();
            using var source = new FileByteSource(archivePath);
            ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
            string label = Path.GetFileName(archivePath);
            var progress = new ConsoleProgress<UsageProgress>(p => $"{label}: {p.Done:N0} of {p.Total:N0} resources");
            ArchiveTextureUsage usage = TextureUsageCache.LoadOrHarvest(source, index, cache, namerVersion, out bool fromCache, progress, cancellation.Token);
            progress.Clear();
            harvested.Add(usage);
            int text = 0, keyOnly = 0, hashOnly = 0;
            foreach (UsageRef reference in usage.Refs)
            {
                if (usage.TextureNames[reference.Texture] >= 0)
                {
                    text++;
                }
                else if (usage.Keys[reference.Texture] != 0)
                {
                    keyOnly++;
                }
                else
                {
                    hashOnly++;
                }
            }

            Console.WriteLine($"{label,-28} {usage.ResourcesRead,10:N0} {usage.ResourcesFailed,7:N0} {usage.Models.Count,9:N0} {usage.Refs.Count,10:N0} {text,9:N0} {keyOnly,9:N0} {hashOnly,9:N0} {usage.GuessedNames.Count,9:N0} {timer.Elapsed.TotalSeconds,8:F1}{(fromCache ? " (cached)" : string.Empty)}");
        }

        var indexTimer = System.Diagnostics.Stopwatch.StartNew();
        var usageIndex = new TextureUsageIndex(harvested);
        indexTimer.Stop();
        var store = new NameStore(NameStore.DefaultDirectory);
        NameDictionary names = store.Load(parseResult.GetValue(lists));
        Console.WriteLine();
        int guessedNames = harvested.Sum(u => u.GuessedNames.Count);
        Console.WriteLine($"{usageIndex.ModelCount:N0} drawables use {usageIndex.TextureCount:N0} distinct textures. "
            + $"{usageIndex.NameCount:N0} textures have a name: kept as text, embedded, or guessed from model names ({guessedNames:N0} guesses, each matching both hashes).");
        if (parseResult.GetValue(saveNames))
        {
            string saved = store.Save("texture-usage", usageIndex.Names.Distinct(StringComparer.OrdinalIgnoreCase));
            Console.WriteLine($"Saved them to {saved}, which the app and the other commands load.");
        }

        if (showDetails)
        {
            var roles = new Dictionary<uint, (int Uses, int Text)>();
            foreach (ArchiveTextureUsage usage in harvested)
            {
                foreach (UsageRef reference in usage.Refs)
                {
                    uint parameter = usage.ParameterOf(reference.Texture);
                    (int uses, int asText) = roles.GetValueOrDefault(parameter);
                    roles[parameter] = (uses + 1, asText + (usage.TextureNames[reference.Texture] >= 0 ? 1 : 0));
                }
            }

            Console.WriteLine();
            Console.WriteLine($"Joining the archives into one index took {indexTimer.Elapsed.TotalSeconds:F2} s.");
            Console.WriteLine("Shader parameters (uses, of them kept as text):");
            foreach ((uint parameter, (int uses, int asText)) in roles.OrderByDescending(r => r.Value.Uses).Take(40))
            {
                Console.WriteLine($"  {ShaderParameters.Describe(parameter),-24} {uses,10:N0} {asText,10:N0}");
            }
        }

        if (pools.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"{"Pool folder",-40} {"Pools",5} {"Textures",9} {"Used",9} {"%",6} {"Named",9} {"Guessed",9} {"Lists",9} {"Any",9} {"%",6}");
            int allTextures = 0, allUsed = 0, allNamed = 0, allGuessed = 0, allListed = 0, allEither = 0;
            foreach (IGrouping<string, (string Path, string Folder)> group in pools.GroupBy(p => p.Folder, StringComparer.OrdinalIgnoreCase))
            {
                int textures = 0, used = 0, named = 0, guessed = 0, listed = 0, either = 0, opened = 0;
                foreach ((string poolPath, _) in group)
                {
                    try
                    {
                        using var file = new FileByteSource(poolPath);
                        TexturePool pool = TexturePool.Open(file);
                        opened++;
                        foreach (TextureInfo texture in pool.Textures)
                        {
                            textures++;
                            if (texture.AssetKey is not { } key || key == 0)
                            {
                                continue;
                            }

                            used += usageIndex.UserCount(key) > 0 ? 1 : 0;
                            bool fromUsage = usageIndex.NameOf(key) is not null;
                            bool fromLists = names.Find(key) is not null;
                            named += fromUsage ? 1 : 0;
                            guessed += usageIndex.NameOriginOf(key) == TextureNameOrigin.Guessed ? 1 : 0;
                            listed += fromLists ? 1 : 0;
                            either += fromUsage || fromLists ? 1 : 0;
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        Console.Error.WriteLine($"{poolPath}: {ex.Message}");
                    }
                }

                Console.WriteLine($"{group.Key,-40} {opened,5} {textures,9:N0} {used,9:N0} {Percent(used, textures),6} {named,9:N0} {guessed,9:N0} {listed,9:N0} {either,9:N0} {Percent(either, textures),6}");
                allTextures += textures;
                allUsed += used;
                allNamed += named;
                allGuessed += guessed;
                allListed += listed;
                allEither += either;
            }

            Console.WriteLine($"{"All",-40} {pools.Count,5} {allTextures,9:N0} {allUsed,9:N0} {Percent(allUsed, allTextures),6} {allNamed,9:N0} {allGuessed,9:N0} {allListed,9:N0} {allEither,9:N0} {Percent(allEither, allTextures),6}");
            Console.WriteLine("Used: some model's material refers to it. Named: by this index (Guessed: of those, from model names). Lists: by the name lists. Any: either.");
        }

        foreach (string wanted in parseResult.GetValue(users) ?? [])
        {
            string digits = wanted.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? wanted[2..] : wanted;
            ulong key = digits.Length == 16 && ulong.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out ulong parsed)
                ? parsed
                : Murmur3.AssetKey(wanted);
            IReadOnlyList<TextureUser> found = usageIndex.UsersOf(key);
            Console.WriteLine();
            Console.WriteLine($"0x{key:X16} {usageIndex.NameOf(key) ?? names.Find(key) ?? string.Empty}: used by {found.Count:N0} drawables");
            foreach (TextureUser user in found.Take(50))
            {
                Console.WriteLine($"  {user.ArchiveName,-24} {user.EntryOffset,12:X10} #{user.Drawable,-4} {user.Name}");
            }
        }

        return cancellation.IsCancellationRequested ? ExitPartial : ExitOk;
    }));
    return command;

    static string Percent(int part, int whole) => whole == 0 ? "-" : $"{100.0 * part / whole:F1}";
}

Command BuildNamesCommand()
{
    var store = new NameStore(NameStore.DefaultDirectory);
    var command = new Command("names", "Name lists that turn hashes back into names. Without a subcommand, shows what is loaded.");
    command.SetAction(_ => Guard(() =>
    {
        NameDictionary names = store.Load();
        Console.WriteLine($"Folder: {store.Directory}");
        foreach (string list in store.Lists())
        {
            Console.WriteLine($"  {Path.GetFileName(list)}");
        }

        Console.WriteLine($"Names:  {names.Count} ({names.Collisions} hash collisions)");
        return ExitOk;
    }));

    var texts = new Argument<string[]>("names") { Description = "Names to hash.", Arity = ArgumentArity.OneOrMore };
    var hash = new Command("hash", "Print the 32-bit name hash (joaat, case-insensitive) and the 64-bit asset key of each name.") { texts };
    hash.SetAction(parseResult =>
    {
        foreach (string text in parseResult.GetValue(texts)!)
        {
            Console.WriteLine($"0x{Joaat.HashName(text):X8}  0x{Murmur3.AssetKey(text):X16}  {text}");
        }

        return ExitOk;
    });

    var values = new Argument<string[]>("hashes") { Description = "Hashes in hex: 8 digits for a name hash, 16 for an asset key.", Arity = ArgumentArity.OneOrMore };
    var lists = NamesOption();
    var find = new Command("find", "Look hashes up in the name lists.") { values, lists };
    find.SetAction(parseResult => Guard(() =>
    {
        NameDictionary names = store.Load(parseResult.GetValue(lists));
        int missing = 0;
        foreach (string value in parseResult.GetValue(values)!)
        {
            string digits = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
            if (!ulong.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out ulong number))
            {
                Console.Error.WriteLine($"{value}: not a hexadecimal number.");
                missing++;
                continue;
            }

            string? name = digits.Length <= 8 ? names.Find((uint)number) : names.Find(number);
            Console.WriteLine($"{value}  {name ?? "(unknown)"}");
            missing += name is null ? 1 : 0;
        }

        return missing == 0 ? ExitOk : ExitPartial;
    }));

    Argument<FileInfo> archive = FileArgument("The archive to harvest names from.");
    var output = new Option<FileInfo>("--output", "-o") { Description = "Where to write the list; by default into the names folder, which the app and this tool load." };
    Option<bool> rescan = RescanOption();
    var harvest = new Command("harvest", "Collect candidate names (identifiers, paths, strings) from everything in an archive.") { archive, output, rescan };
    harvest.SetAction(parseResult => Guard(() =>
    {
        using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
        ArchiveIndex index = LoadIndex(source, parseResult.GetValue(rescan)).Index;
        var progress = new ConsoleProgress<ExtractProgress>(p => $"Harvesting {p.Completed} of {p.Total}");
        SortedSet<string> found = NameStore.Harvest(source, index.Entries, progress: progress, cancellationToken: cancellation.Token);
        progress.Clear();

        string path;
        if (parseResult.GetValue(output) is { } file)
        {
            File.WriteAllLines(file.FullName, found);
            path = file.FullName;
        }
        else
        {
            path = store.Save($"harvested-{Path.GetFileNameWithoutExtension(source.Path)}", found);
        }

        Console.WriteLine($"{found.Count} names from {index.Entries.Count} entries written to {path}.");
        return cancellation.IsCancellationRequested ? ExitPartial : ExitOk;
    }));

    command.Subcommands.Add(hash);
    command.Subcommands.Add(find);
    command.Subcommands.Add(harvest);
    return command;
}

Option<string[]> NamesOption() => new("--names")
{
    Description = "Extra name lists to load, besides those in the names folder.",
    AllowMultipleArgumentsPerToken = true,
};

Command BuildCacheCommand()
{
    var clear = new Option<bool>("--clear") { Description = "Delete every cached index." };
    var command = new Command("cache", "Show where scan results are cached, or clear them.") { clear };
    command.SetAction(parseResult => Guard(() =>
    {
        var cache = new ScanCache(ScanCache.DefaultDirectory);
        if (parseResult.GetValue(clear))
        {
            Console.WriteLine($"Deleted {cache.Clear()} cached indexes.");
            return ExitOk;
        }

        (int count, long bytes) = cache.Measure();
        Console.WriteLine($"Folder:  {cache.Directory}");
        Console.WriteLine($"Indexes: {count} ({bytes} bytes)");
        return ExitOk;
    }));
    return command;
}

Argument<FileInfo> FileArgument(string description)
{
    var argument = new Argument<FileInfo>("file") { Description = description };
    argument.AcceptExistingOnly();
    return argument;
}

Option<string> QueryOption() => new("--query", "-q")
{
    Description = "Filter, e.g. \"kind:xml size:>1mb -0004\". Terms: text, kind:, size:, and -term to exclude.",
};

Option<bool> RescanOption() => new("--rescan")
{
    Description = "Scan the archive even if its scan results are cached, and cache the new results.",
};

IndexResult LoadIndex(FileByteSource source, bool rescan)
{
    var progress = new ConsoleProgress<CarveProgress>(p => p.ToString());
    IndexResult result = ArchiveIndexer.Load(
        source, new ScanCache(ScanCache.DefaultDirectory), rescan, progress: progress, cancellationToken: cancellation.Token, namer: new ContentNamer());
    progress.Clear();
    return result;
}

// Adds archives and pools to take textures from; a folder adds every .rpf and .ttpf below it.
void AddTextureFiles(TextureLibrary library, IEnumerable<string> given, string skip, bool rescan)
{
    foreach (string item in given)
    {
        IEnumerable<string> paths = Directory.Exists(item)
            ? Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories)
                .Where(p => p.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".ttpf", StringComparison.OrdinalIgnoreCase))
            : [item];
        foreach (string path in paths.Select(Path.GetFullPath))
        {
            if (string.Equals(path, skip, StringComparison.OrdinalIgnoreCase) || library.Contains(path))
            {
                continue;
            }

            string name = Path.GetFileName(path);
            library.AddLater(path, name, (progress, token) =>
            {
                var file = new FileByteSource(path);
                try
                {
                    if (FileProbe.Probe(file.Path, file).Kind == FileKind.TexturePool)
                    {
                        return new SourceTextureLookup(TexturePool.Open(file), name, file);
                    }

                    ArchiveIndex other = LoadIndex(file, rescan).Index;
                    return new OwnedTextureLookup(ArchiveTextureIndex.Build(file, other, name, progress, token), file);
                }
                catch
                {
                    file.Dispose();
                    throw;
                }
            });
        }
    }
}

List<ArchiveEntry> Filter(ArchiveIndex index, string? queryText)
{
    EntryQuery query = EntryQuery.Parse(queryText);
    return [.. index.Entries.Where(query.Matches)];
}

int Guard(Func<int> action)
{
    try
    {
        return action();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
    {
        Console.Error.WriteLine(ex.Message);
        return ExitError;
    }
}

/// <summary>A one-line progress display on stderr, shown only when a person is watching. Safe to report to from several threads.</summary>
internal sealed class ConsoleProgress<T>(Func<T, string> format) : IProgress<T>
{
    private readonly bool _enabled = !Console.IsErrorRedirected;
    private readonly Lock _lock = new();
    private int _lastLength;

    public void Report(T value)
    {
        if (!_enabled)
        {
            return;
        }

        string text = format(value);
        lock (_lock)
        {
            Console.Error.Write('\r' + text.PadRight(_lastLength));
            _lastLength = text.Length;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_enabled && _lastLength > 0)
            {
                Console.Error.Write('\r' + new string(' ', _lastLength) + '\r');
                _lastLength = 0;
            }
        }
    }
}
