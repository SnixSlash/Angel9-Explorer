using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;
using Angel9.Formats.Scripts;

/// <summary>
/// <c>angel9 script</c>: what script.rpf and story000_script.rpf hold. The script-data trees and the
/// object graph decode; the compiled scripts are protected (encrypted by the game) and are listed by
/// where they are stored, not decrypted.
/// </summary>
internal static class ScriptCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Build(CancellationToken cancellationToken)
    {
        var command = new Command("script", "Script archives (script.rpf, story000_script.rpf): their layout, script-data trees and object graph. The compiled scripts are protected and only listed.")
        {
            BuildList(cancellationToken),
            BuildData(cancellationToken),
            BuildGraph(cancellationToken),
        };
        return command;
    }

    private static Command BuildList(CancellationToken cancellationToken)
    {
        Argument<FileInfo> file = ArchiveArgument();
        var json = new Option<bool>("--json") { Description = "Print the result as JSON." };
        var command = new Command("list", "List the nested archives, the protected files (the compiled scripts, encrypted by the game: where they are and how big), the script-data trees and the object graph.") { file, json };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
            ArchiveIndex index = LoadIndex(source, cancellationToken);
            NameDictionary names = LoadNames([]);
            var clock = Stopwatch.StartNew();
            ScriptCatalogue catalogue = ScriptCatalogue.Build(source, index, names, cancellationToken);
            clock.Stop();
            ScriptArchiveLayout layout = catalogue.Layout;

            if (parseResult.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(
                    new
                    {
                        archive = source.Path,
                        nested = layout.Archives.Select((a, i) => new
                        {
                            number = i + 1,
                            offset = a.Offset,
                            payloadStart = a.PayloadStart,
                            payloadEnd = a.PayloadEnd,
                            entries = a.EntryCount,
                            scanned = index.Entries.Count(e => e.Offset >= a.PayloadStart && e.Offset < a.PayloadEnd),
                            @protected = layout.ProtectedFiles.Count(p => p.Archive == i),
                        }),
                        protectedScripts = catalogue.ProtectedEntries.Select(e => new { name = e.Label, offset = e.Offset, size = e.StoredSize }),
                        scriptData = catalogue.DataEntries,
                        objectGraphs = catalogue.GraphEntries,
                    },
                    Json));
                return ExitOk;
            }

            Console.WriteLine($"{"Nested archive",-16}{"Offset",-12}{"Files",8}{"Scanned",9}{"Protected",11}  Payload");
            for (int i = 0; i < layout.Archives.Count; i++)
            {
                NestedArchive a = layout.Archives[i];
                int scanned = index.Entries.Count(e => e.Offset >= a.PayloadStart && e.Offset < a.PayloadEnd);
                int protectedCount = layout.ProtectedFiles.Count(p => p.Archive == i);
                Console.WriteLine($"{i + 1,-16}{a.Offset,-12:X10}{a.EntryCount,8:N0}{scanned,9:N0}{protectedCount,11:N0}  0x{a.PayloadStart:X}–0x{a.PayloadEnd:X} ({(a.PayloadEnd - a.PayloadStart) / 1024.0 / 1024.0:0.0} MB)");
            }

            Console.WriteLine();
            if (catalogue.ProtectedEntries.Count > 0)
            {
                Console.WriteLine($"{"Offset",-12}{"Size",12}  Protected file (the game encrypts these; Angel9 lists them and does not decrypt them)");
                foreach (ArchiveEntry entry in catalogue.ProtectedEntries)
                {
                    Console.WriteLine($"{entry.Offset,-12:X10}{entry.StoredSize,12:N0}  {entry.Label}");
                }

                Console.WriteLine();
            }

            long protectedBytes = catalogue.ProtectedEntries.Sum(e => e.StoredSize);
            Console.WriteLine($"{layout.Archives.Count} nested archives; {catalogue.ProtectedEntries.Count:N0} protected file{(catalogue.ProtectedEntries.Count == 1 ? string.Empty : "s")} ({protectedBytes / 1024.0 / 1024.0:0.0} MB, the compiled scripts); "
                + $"{catalogue.DataEntries.Count:N0} script-data trees; {catalogue.GraphEntries.Count} object graph{(catalogue.GraphEntries.Count == 1 ? string.Empty : "s")}. "
                + $"Read in {clock.Elapsed.TotalMilliseconds:N0} ms.");
            return ExitOk;
        }));
        return command;
    }

    private static Command BuildData(CancellationToken cancellationToken)
    {
        Argument<FileInfo> file = ArchiveArgument();
        var entryOption = new Option<string?>("--entry", "-e") { Description = "Print one tree as XML: the entry's offset in hex (as `list` shows it)." };
        var query = new Option<string?>("--query", "-q") { Description = "Only trees whose tags or names contain every word; -word excludes." };
        var output = new Option<DirectoryInfo?>("--export", "-o") { Description = "Write each tree as XML into this folder." };
        var positions = new Option<bool>("--positions") { Description = "List every position in the trees (x, y, z), with the node it belongs to." };
        var lists = new Option<string[]>("--names") { Description = "Extra name lists to load, besides those in the names folder.", AllowMultipleArgumentsPerToken = true };
        var json = new Option<bool>("--json") { Description = "Print the summary as JSON." };
        var command = new Command("data", "The script-data trees: a summary of each, one tree as XML (--entry), every position (--positions), or all exported (--export).")
        {
            file, entryOption, query, output, positions, lists, json,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
            ArchiveIndex index = LoadIndex(source, cancellationToken);
            NameDictionary names = LoadNames(parseResult.GetValue(lists) ?? []);
            ScriptCatalogue catalogue = ScriptCatalogue.Build(source, index, names, cancellationToken);
            var decoder = new EntryDecoder(source);
            var byOffset = index.Entries.ToDictionary(e => e.Offset);

            if (parseResult.GetValue(entryOption) is { } wanted)
            {
                if (!long.TryParse(wanted.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long offset)
                    || !byOffset.TryGetValue(offset, out ArchiveEntry? entry))
                {
                    Console.Error.WriteLine($"No entry starts at {wanted}.");
                    return ExitError;
                }

                ScriptDataTree tree = ReadTree(decoder, entry) ?? throw new InvalidDataException($"{entry.DisplayName} is not script data.");
                Console.WriteLine(ScriptDataXml.Write(tree, names));
                return ExitOk;
            }

            string[] words = (parseResult.GetValue(query) ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            DirectoryInfo? folder = parseResult.GetValue(output);
            folder?.Create();
            bool listPositions = parseResult.GetValue(positions);
            var rows = new List<(long Offset, string Label, int Nodes, int Attributes, int Positions, int Named, int Hashes)>();
            int failed = 0;
            var clock = Stopwatch.StartNew();
            foreach (long offset in catalogue.DataEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArchiveEntry entry = byOffset[offset];
                ScriptDataTree? tree;
                try
                {
                    tree = ReadTree(decoder, entry);
                }
                catch (InvalidDataException ex)
                {
                    Console.Error.WriteLine($"{offset:X10}: {ex.Message}");
                    failed++;
                    continue;
                }

                if (tree is null)
                {
                    failed++;
                    continue;
                }

                ScriptDataSummary summary = ScriptDataSummary.Of(tree, names);
                if (!words.All(w => w.StartsWith('-') && w.Length > 1 ? !summary.Text.Contains(w[1..], StringComparison.OrdinalIgnoreCase) : summary.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                rows.Add((offset, ScriptDataSummary.Title(tree, names), tree.Nodes.Count, tree.Attributes.Count, summary.Positions.Count, summary.NamedHashes, summary.Hashes));
                if (folder is not null)
                {
                    File.WriteAllText(Path.Combine(folder.FullName, $"{offset:X10}_{SafePath.SanitizeSegment(ScriptDataSummary.Title(tree, names))}.xml"), ScriptDataXml.Write(tree, names));
                }

                if (listPositions)
                {
                    foreach (ScriptPosition p in summary.Positions)
                    {
                        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{offset:X10}  {p.Position.X,10:0.00} {p.Position.Y,10:0.00} {p.Position.Z,8:0.00}  {p.Heading?.ToString("0.0", CultureInfo.InvariantCulture) ?? "-",6}  {p.Label}"));
                    }
                }
            }

            clock.Stop();
            if (parseResult.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(rows.Select(r => new { offset = r.Offset, label = r.Label, nodes = r.Nodes, attributes = r.Attributes, positions = r.Positions }), Json));
                return failed > 0 ? ExitPartial : ExitOk;
            }

            if (!listPositions)
            {
                Console.WriteLine($"{"Offset",-12}{"Nodes",7}{"Attrs",7}{"Positions",10}  Label");
                foreach (var row in rows)
                {
                    Console.WriteLine($"{row.Offset,-12:X10}{row.Nodes,7:N0}{row.Attributes,7:N0}{row.Positions,10:N0}  {row.Label}");
                }
            }

            int hashes = rows.Sum(r => r.Hashes), named = rows.Sum(r => r.Named);
            Console.Error.WriteLine();
            Console.Error.WriteLine($"{rows.Count:N0} of {catalogue.DataEntries.Count:N0} script-data trees{(failed > 0 ? $" ({failed} could not be read)" : string.Empty)}: "
                + $"{rows.Sum(r => r.Nodes):N0} nodes, {rows.Sum(r => r.Attributes):N0} attributes, {rows.Sum(r => r.Positions):N0} positions; "
                + $"{named:N0} of {hashes:N0} hashes named. Read in {clock.Elapsed.TotalMilliseconds:N0} ms."
                + (folder is null ? string.Empty : $" Written to {folder.FullName}."));
            return failed > 0 ? ExitPartial : ExitOk;
        }));
        return command;
    }

    private static Command BuildGraph(CancellationToken cancellationToken)
    {
        Argument<FileInfo> file = ArchiveArgument();
        var root = new Option<string?>("--root", "-r") { Description = "Print one tree: the root's id or record number (as the summary lists them)." };
        var depth = new Option<int>("--depth") { Description = "How deep to print a tree.", DefaultValueFactory = _ => 6 };
        var command = new Command("graph", "The object graph of script.rpf: its record types and root trees, or one tree printed (--root).") { file, root, depth };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
            ArchiveIndex index = LoadIndex(source, cancellationToken);
            NameDictionary names = LoadNames([]);
            ScriptCatalogue catalogue = ScriptCatalogue.Build(source, index, names, cancellationToken);
            if (catalogue.GraphEntries.Count == 0)
            {
                Console.Error.WriteLine("This archive holds no object graph (script.rpf has one).");
                return ExitError;
            }

            ArchiveEntry entry = index.Entries.First(e => e.Offset == catalogue.GraphEntries[0]);
            using var data = new MemoryStream();
            new EntryDecoder(source).CopyTo(entry, data, cancellationToken);
            ScriptObjectGraph graph = ScriptObjectGraph.Read(data.GetBuffer().AsMemory(0, (int)data.Length));

            if (parseResult.GetValue(root) is { } wanted)
            {
                GraphRecord? found = FindRoot(graph, wanted);
                if (found is null)
                {
                    Console.Error.WriteLine($"No root {wanted}.");
                    return ExitError;
                }

                foreach (string line in ScriptGraphText.Lines(graph, found.Value, names, parseResult.GetValue(depth)))
                {
                    Console.WriteLine(line);
                }

                return ExitOk;
            }

            Console.WriteLine($"Object graph at {entry.Offset:X10}: {graph.Records.Count:N0} records, {graph.Roots.Count:N0} roots, {graph.PointerCount:N0} pointers, trees up to {graph.MaxDepth()} deep.");
            foreach (string note in graph.Notes)
            {
                Console.WriteLine("Note: " + note);
            }

            Console.WriteLine();
            Console.WriteLine($"{"Type",-26}{"Records",9}{"Roots",7}");
            foreach (var group in graph.Records.GroupBy(r => r.Type).OrderByDescending(g => g.Count()))
            {
                Console.WriteLine($"{ScriptGraphText.TypeName(group.Key, names),-26}{group.Count(),9:N0}{group.Count(r => r.RootId != 0),7:N0}");
            }

            Console.WriteLine();
            Console.WriteLine($"{"Root",-8}{"Id",-26}{"Type",-26}{"Records",8}");
            foreach (GraphRecord r in graph.Roots)
            {
                Console.WriteLine($"{r.Index,-8}{names.Describe(r.RootId),-26}{ScriptGraphText.TypeName(r.Type, names),-26}{ScriptGraphText.Count(graph, r),8:N0}");
            }

            return ExitOk;
        }));
        return command;
    }

    private static GraphRecord? FindRoot(ScriptObjectGraph graph, string wanted)
    {
        string hex = wanted.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (wanted.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id))
        {
            return graph.Roots.Cast<GraphRecord?>().FirstOrDefault(r => r!.Value.RootId == id);
        }

        if (int.TryParse(wanted, CultureInfo.InvariantCulture, out int number) && number >= 0 && number < graph.Records.Count)
        {
            return graph.Records[number];
        }

        uint hash = Angel9.Core.Hashing.Joaat.HashName(wanted);
        return graph.Roots.Cast<GraphRecord?>().FirstOrDefault(r => r!.Value.RootId == hash);
    }

    private static ScriptDataTree? ReadTree(EntryDecoder decoder, ArchiveEntry entry)
    {
        using var data = new MemoryStream();
        decoder.CopyTo(entry, data);
        PsinFile file = PsinFile.Read(data.ToArray());
        return file.Document is { } document ? ScriptDataTree.TryRead(document) : null;
    }

    /// <summary>The name lists, with the words script data uses.</summary>
    private static NameDictionary LoadNames(string[] extra)
    {
        NameDictionary names = new NameStore(NameStore.DefaultDirectory).Load(extra);
        ScriptNames.AddTo(names);
        return names;
    }

    private static Argument<FileInfo> ArchiveArgument()
    {
        var file = new Argument<FileInfo>("archive") { Description = "script.rpf, or a pack's *_script.rpf (pack/story000/story000_script.rpf)." };
        file.AcceptExistingOnly();
        return file;
    }

    private static ArchiveIndex LoadIndex(FileByteSource source, CancellationToken cancellationToken)
    {
        var scanning = new ConsoleProgress<CarveProgress>(p => $"Scanning {(p.Length == 0 ? 100 : p.Position * 100 / p.Length)}%");
        ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), progress: scanning, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
        scanning.Clear();
        return index;
    }

    private static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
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
}
