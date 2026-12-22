using System.Collections.Concurrent;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Naming;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;

/// <summary>
/// <c>angel9 bounds</c>, <c>angel9 navmesh</c> and <c>angel9 paths</c>: collision bounds, navmesh
/// tiles and the road graph, with figures that check the decoding over a whole archive, and export.
/// </summary>
internal static class PhysicsCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static IEnumerable<Command> Build(CancellationToken cancellationToken)
    {
        var bounds = new Command("bounds", "Collision bounds (the unnamed resources of levels.rpf and the packs): figures over an archive, and export to OBJ or GLB coloured by surface.");
        bounds.Subcommands.Add(BuildBoundsStats(cancellationToken));
        bounds.Subcommands.Add(BuildExport(PhysicsKind.Bounds, cancellationToken));
        yield return bounds;

        var navmesh = new Command("navmesh", "Navmesh tiles (navmeshes.rpf): figures over the archive, and export to OBJ or GLB coloured by polygon kind.");
        navmesh.Subcommands.Add(BuildNavStats(cancellationToken));
        navmesh.Subcommands.Add(BuildExport(PhysicsKind.NavMesh, cancellationToken));
        yield return navmesh;

        var paths = new Command("paths", "The road graph (path nodes and links, in levels.rpf): figures, and export as lines (OBJ) or a node table (CSV).");
        paths.Subcommands.Add(BuildPathStats(cancellationToken));
        paths.Subcommands.Add(BuildPathExport(cancellationToken));
        yield return paths;
    }

    private static Argument<FileInfo> ArchiveArgument() => new Argument<FileInfo>("archive") { Description = "The archive: levels.rpf (or a pack) for bounds and paths, navmeshes.rpf for navmeshes." }.AcceptExistingOnly();

    private static Option<int> SampleOption() => new("--sample")
    {
        Description = "Decode only this many, spread over the archive (0: all).",
    };

    private static Command BuildBoundsStats(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        Option<int> sample = SampleOption();
        var command = new Command("stats", "Find every collision bound in an archive, decode them, and count what decodes: children, shapes, surfaces, BVHs.") { archive, sample };
        command.SetAction(parseResult => Guard(() =>
        {
            string path = parseResult.GetValue(archive)!.FullName;
            using var source = new FileByteSource(path);
            (ArchiveIndex index, PhysicsCatalogue catalogue) = Open(source, cancellationToken);
            PhysicsItem[] items = Sample([.. catalogue.Items.Where(i => i.Kind == PhysicsKind.Bounds)], parseResult.GetValue(sample));
            SurfaceNames names = LoadSurfaceNames(path, cancellationToken);
            Console.WriteLine($"{catalogue.Count(PhysicsKind.Bounds):N0} collision bounds ({catalogue.Items.Count(i => i.Kind == PhysicsKind.Bounds && i.InWorld):N0} in world space), "
                + $"{catalogue.Count(PhysicsKind.NavMesh):N0} navmesh tiles, {catalogue.Count(PhysicsKind.RayTracingBvh):N0} ray-tracing BVHs. Decoding {items.Length:N0} bounds…");

            var stats = new BoundsStats();
            var clock = Stopwatch.StartNew();
            var progress = new ConsoleProgress<int>(n => $"Decoded {n:N0} of {items.Length:N0}");
            int done = 0;
            ArchiveEntry[] entries = [.. items.Select(i => index.Entries[FindEntry(index, i.Offset)])];
            Parallel.For(0, items.Length, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, () => new ResourceReader(source), (i, _, reader) =>
            {
                try
                {
                    ResourceData data = CollisionBounds.Assemble(reader, index, entries[i], cancellationToken);
                    bool stored = data.Notes.Any(n => n.Contains("stored uncompressed", StringComparison.Ordinal));
                    if (CollisionBounds.TryRead(data) is { } bound)
                    {
                        stats.Add(bound, stored, items[i].Offset);
                    }
                    else
                    {
                        stats.Fail("does not read as a bound", items[i].Offset);
                    }
                }
                catch (InvalidDataException ex)
                {
                    stats.Fail(ex.Message, items[i].Offset);
                }

                int n = Interlocked.Increment(ref done);
                if (n % 2000 == 0)
                {
                    progress.Report(n);
                }

                return reader;
            }, _ => { });
            progress.Clear();
            stats.Print(names, clock.Elapsed);
            return stats.Failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildNavStats(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        Option<int> sample = SampleOption();
        var command = new Command("stats", "Find every navmesh tile in an archive, decode them, and count what decodes: polygons, edges, flags, where the tiles lie.") { archive, sample };
        command.SetAction(parseResult => Guard(() =>
        {
            string path = parseResult.GetValue(archive)!.FullName;
            using var source = new FileByteSource(path);
            (ArchiveIndex index, PhysicsCatalogue catalogue) = Open(source, cancellationToken);
            PhysicsItem[] items = Sample([.. catalogue.Items.Where(i => i.Kind == PhysicsKind.NavMesh)], parseResult.GetValue(sample));
            Console.WriteLine($"{catalogue.Count(PhysicsKind.NavMesh):N0} navmesh tiles. Decoding {items.Length:N0}…");
            var stats = new NavStats();
            var clock = Stopwatch.StartNew();
            ArchiveEntry[] entries = [.. items.Select(i => index.Entries[FindEntry(index, i.Offset)])];
            Parallel.For(0, items.Length, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, () => new ResourceReader(source), (i, _, reader) =>
            {
                try
                {
                    ResourceData data = reader.Read(index, entries[i], includeGraphics: false, cancellationToken);
                    if (NavMesh.TryRead(data) is { } tile)
                    {
                        stats.Add(tile);
                    }
                    else
                    {
                        stats.Fail("does not read as a tile");
                    }
                }
                catch (InvalidDataException ex)
                {
                    stats.Fail(ex.Message);
                }

                return reader;
            }, _ => { });
            stats.Print(clock.Elapsed);
            return stats.Failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildExport(PhysicsKind kind, CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var query = new Option<string>("--query", "-q") { Description = "Which ones, by label or offset, e.g. \"navmesh_160_179\" or \"collision_m5113\". Required." };
        var output = new Option<DirectoryInfo>("--output", "-o") { Description = "Folder to write into.", Required = true };
        var glb = new Option<bool>("--glb") { Description = "Write GLB (one file each) instead of OBJ with a material file." };
        var limit = new Option<int>("--limit") { Description = "Export at most this many.", DefaultValueFactory = _ => 100 };
        var command = new Command("export", kind == PhysicsKind.Bounds
            ? "Export collision bounds, one mesh per surface, each in its surface's colour."
            : "Export navmesh tiles, one mesh per polygon kind, each in its colour.")
        {
            archive, query, output, glb, limit,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            string? text = parseResult.GetValue(query);
            if (string.IsNullOrWhiteSpace(text))
            {
                Console.Error.WriteLine("Say which ones with --query (a label or an offset; angel9 list shows them once typed).");
                return ExitError;
            }

            string path = parseResult.GetValue(archive)!.FullName;
            using var source = new FileByteSource(path);
            (ArchiveIndex index, PhysicsCatalogue catalogue) = Open(source, cancellationToken);
            EntryQuery filter = EntryQuery.Parse(text);
            List<(ArchiveEntry Entry, PhysicsItem Item)> chosen =
            [
                .. catalogue.Items.Where(i => i.Kind == kind)
                    .Select(i => (Entry: index.Entries[FindEntry(index, i.Offset)].Relabel(i.Label, i.Content), Item: i))
                    .Where(x => filter.Matches(x.Entry))
                    .Take(Math.Max(1, parseResult.GetValue(limit))),
            ];
            if (chosen.Count == 0)
            {
                Console.Error.WriteLine($"Nothing matches \"{text}\".");
                return ExitError;
            }

            SurfaceNames names = kind == PhysicsKind.Bounds ? LoadSurfaceNames(path, cancellationToken) : SurfaceNames.Empty;
            string folder = parseResult.GetValue(output)!.FullName;
            Directory.CreateDirectory(folder);
            int failed = 0;
            foreach ((ArchiveEntry entry, PhysicsItem item) in chosen)
            {
                string stem = $"{entry.Label ?? "item"}_{entry.Offset:X}";
                try
                {
                    ShownData shown = kind == PhysicsKind.Bounds
                        ? CollisionModel.Build(CollisionBounds.TryRead(CollisionBounds.Assemble(source, index, entry, cancellationToken)) ?? throw new InvalidDataException("not a bound"), stem, names)
                        : NavMeshModel.Build(NavMesh.TryRead(ResourceAssembler.Assemble(source, index, entry, cancellationToken)) ?? throw new InvalidDataException("not a tile"), stem);
                    string file = Path.Combine(folder, stem + (parseResult.GetValue(glb) ? ".glb" : ".obj"));
                    if (parseResult.GetValue(glb))
                    {
                        using var stream = File.Create(file);
                        ModelExport.WriteGlb(shown.Model, stream);
                    }
                    else
                    {
                        ModelExport.WriteObj(shown.Model, file);
                    }

                    Console.WriteLine($"{file}: {shown.Model.TriangleCount:N0} triangles, {shown.Legend.Count} colours.");
                }
                catch (InvalidDataException ex)
                {
                    failed++;
                    Console.Error.WriteLine($"{stem}: {ex.Message}");
                }
            }

            return failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildPathStats(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var command = new Command("stats", "Find the road graph, read it, and count nodes, links, flags and classes.") { archive };
        command.SetAction(parseResult => Guard(() =>
        {
            string path = parseResult.GetValue(archive)!.FullName;
            using var source = new FileByteSource(path);
            (ArchiveIndex index, PhysicsCatalogue catalogue) = Open(source, cancellationToken);
            RoadGraph graph = LoadRoads(source, index, catalogue, cancellationToken);
            PrintRoads(graph);
            return graph.Notes.Count == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildPathExport(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var output = new Option<FileInfo>("--output", "-o") { Description = "The file: .obj for lines (Y-up), .csv for a table of nodes.", Required = true };
        var command = new Command("export", "Write the road graph as lines (one per link, each way once) or as a table of nodes.") { archive, output };
        command.SetAction(parseResult => Guard(() =>
        {
            string path = parseResult.GetValue(archive)!.FullName;
            using var source = new FileByteSource(path);
            (ArchiveIndex index, PhysicsCatalogue catalogue) = Open(source, cancellationToken);
            RoadGraph graph = LoadRoads(source, index, catalogue, cancellationToken);
            string file = parseResult.GetValue(output)!.FullName;
            if (file.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                RoadExport.WriteCsv(graph, file);
            }
            else
            {
                RoadExport.WriteObj(graph, file);
            }

            Console.WriteLine($"{file}: {graph.Nodes.Length:N0} nodes, {graph.Links.Length:N0} links.");
            return ExitOk;
        }));
        return command;
    }

    private static RoadGraph LoadRoads(FileByteSource source, ArchiveIndex index, PhysicsCatalogue catalogue, CancellationToken cancellationToken)
    {
        if (!catalogue.HasRoads)
        {
            throw new InvalidDataException($"{Path.GetFileName(source.Path)} holds no road graph (it is in levels.rpf).");
        }

        ArchiveEntry nodes = index.Entries[FindEntry(index, catalogue.RoadNodes)];
        ArchiveEntry links = index.Entries[FindEntry(index, catalogue.RoadLinks)];
        return RoadGraph.Read(MetaResource.Assemble(source, index, nodes, cancellationToken), MetaResource.Assemble(source, index, links, cancellationToken));
    }

    private static void PrintRoads(RoadGraph graph)
    {
        Console.WriteLine($"{graph.Nodes.Length:N0} nodes, {graph.Links.Length:N0} links.");
        foreach (string note in graph.Notes)
        {
            Console.WriteLine($"  Note: {note}");
        }

        int noReverse = 0;
        var lengths = new List<double>();
        for (int i = 0; i < graph.Nodes.Length; i++)
        {
            foreach (RoadLink link in graph.LinksOf(i))
            {
                if ((uint)link.Target >= (uint)graph.Nodes.Length)
                {
                    continue;
                }

                bool back = false;
                foreach (RoadLink other in graph.LinksOf(link.Target))
                {
                    back |= other.Target == i;
                }

                noReverse += back ? 0 : 1;
                lengths.Add(Vector3.Distance(graph.Nodes[i].Position, graph.Nodes[link.Target].Position));
            }
        }

        lengths.Sort();
        Console.WriteLine($"Links without a link back: {noReverse:N0}. Distance between linked nodes: median {(lengths.Count == 0 ? 0 : lengths[lengths.Count / 2]):0.0} m.");
        int storedMatch = 0, compared = 0;
        for (int i = 0; i < graph.Nodes.Length; i++)
        {
            foreach (RoadLink link in graph.LinksOf(i))
            {
                if ((uint)link.Target < (uint)graph.Nodes.Length)
                {
                    compared++;
                    storedMatch += Math.Abs(link.Length - Vector3.Distance(graph.Nodes[i].Position, graph.Nodes[link.Target].Position)) <= 1.5 ? 1 : 0;
                }
            }
        }

        Console.WriteLine($"Stored link length within 1.5 m of the distance: {storedMatch:N0} of {compared:N0}.");
        Histogram("Node flag bits", graph.Nodes.Select(n => n.Flags), 51);
        Histogram("Link flag bits", graph.Links.Select(l => (ulong)l.Flags), 11);
        Console.WriteLine("Road classes: " + string.Join(", ", graph.Nodes.GroupBy(n => n.RoadClass).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count():N0} (median {Median(g.Select(n => n.SpeedLimit)):0.#} m/s)")));
        Console.WriteLine("Kinds (+0x2A): " + string.Join(", ", graph.Nodes.GroupBy(n => n.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count():N0}")));
        Console.WriteLine("Links per node: " + string.Join(", ", graph.Nodes.GroupBy(n => n.LinkCount).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count():N0}")));
        Console.WriteLine($"Street names: {graph.Nodes.Select(n => n.StreetName).Where(h => h != 0).Distinct().Count():N0} distinct.");
        Vector3 min = graph.Nodes.Aggregate(new Vector3(float.MaxValue), (m, n) => Vector3.Min(m, n.Position));
        Vector3 max = graph.Nodes.Aggregate(new Vector3(float.MinValue), (m, n) => Vector3.Max(m, n.Position));
        Console.WriteLine($"Extent: {min} to {max}.");
    }

    private static float Median(IEnumerable<float> values)
    {
        float[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static void Histogram(string title, IEnumerable<ulong> words, int bits)
    {
        long[] counts = new long[64];
        long total = 0;
        foreach (ulong word in words)
        {
            total++;
            for (int b = 0; b < 64; b++)
            {
                counts[b] += (long)((word >> b) & 1);
            }
        }

        Console.WriteLine($"{title} (of {total:N0}): " + string.Join(", ", Enumerable.Range(0, 64).Where(b => counts[b] > 0).Select(b => $"{b}{(b >= bits ? "!" : string.Empty)}: {counts[b]:N0}")));
    }

    private static (ArchiveIndex Index, PhysicsCatalogue Catalogue) Open(FileByteSource source, CancellationToken cancellationToken)
    {
        var scanning = new ConsoleProgress<CarveProgress>(p => $"Scanning: {(p.Length == 0 ? 100 : 100 * p.Position / p.Length)}%");
        ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), progress: scanning, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
        scanning.Clear();
        var clock = Stopwatch.StartNew();
        var progress = new ConsoleProgress<PhysicsProgress>(p => $"Looking for collision and navmeshes: {p.Done:N0} of {p.Total:N0}");
        PhysicsCatalogue catalogue = PhysicsCatalogueCache.LoadOrBuild(source, index, new PhysicsCatalogueCache(PhysicsCatalogueCache.DefaultDirectory), out bool fromCache, progress, cancellationToken, Environment.ProcessorCount);
        progress.Clear();
        Console.Error.WriteLine(fromCache ? "Physics catalogue from the cache." : $"Physics catalogue built in {clock.Elapsed.TotalSeconds:F1} s and cached.");
        return (index, catalogue);
    }

    private static SurfaceNames LoadSurfaceNames(string archivePath, CancellationToken cancellationToken)
    {
        if (SurfaceNameSource.FindArchive(archivePath) is not { } common)
        {
            Console.Error.WriteLine("common.rpf was not found near the archive: surfaces are shown by id.");
            return SurfaceNames.Default;
        }

        using var source = new FileByteSource(common);
        ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
        IReadOnlyList<string> names = SurfaceNameSource.Harvest(source, index, cancellationToken);
        Console.Error.WriteLine($"{names.Count:N0} material names read from {common}.");
        return SurfaceNames.FromGame(names);
    }

    private static PhysicsItem[] Sample(PhysicsItem[] items, int sample)
    {
        if (sample <= 0 || sample >= items.Length)
        {
            return items;
        }

        double step = (double)items.Length / sample;
        return [.. Enumerable.Range(0, sample).Select(i => items[(int)(i * step)])];
    }

    private static int FindEntry(ArchiveIndex index, long offset)
    {
        int lo = 0, hi = index.Entries.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            long at = index.Entries[mid].Offset;
            if (at == offset)
            {
                return mid;
            }

            if (at < offset)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        throw new InvalidDataException($"No entry at 0x{offset:X}: the archive changed since it was catalogued.");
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

    /// <summary>Figures over many bounds, gathered from several threads.</summary>
    private sealed class BoundsStats
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (int Count, long Example)> _notes = [];
        private readonly Dictionary<string, (int Count, long Example)> _failures = [];
        private readonly Dictionary<ushort, long> _surfacePolygons = [];
        private readonly long[] _shapes = new long[6];
        private int _decoded, _complete, _world, _stored, _children, _transforms;
        private long _vertices, _polygons, _outside, _boxes, _boxesFit, _rounds, _roundsFit;
        private long _withBvh, _bvhCovered, _bvhNodes, _childrenWithPolygons;

        public int Failed { get; private set; }

        public void Fail(string message, long offset)
        {
            lock (_gate)
            {
                Failed++;
                string key = Shorten(message);
                _failures[key] = (_failures.GetValueOrDefault(key).Count + 1, _failures.TryGetValue(key, out var f) ? f.Example : offset);
            }
        }

        public void Add(CollisionBounds bound, bool stored, long offset)
        {
            long outside = 0, boxes = 0, boxesFit = 0, rounds = 0, roundsFit = 0, withBvh = 0, covered = 0, nodes = 0, withPolygons = 0;
            var shapes = new long[6];
            var surfaces = new Dictionary<ushort, long>();
            int transforms = 0;
            foreach (CollisionGeometry child in bound.Children)
            {
                transforms += child.Transform.IsIdentity ? 0 : 1;
                Vector3 lo = child.BoundsMin - new Vector3(0.05f);
                Vector3 hi = child.BoundsMax + new Vector3(0.05f);
                foreach (Vector3 v in child.Vertices)
                {
                    outside += Inside(v, lo, hi) ? 0 : 1;
                }

                withPolygons += child.Polygons.Length > 0 ? 1 : 0;
                foreach (CollisionPolygon p in child.Polygons)
                {
                    shapes[p.Shape == CollisionShape.Unknown ? 5 : (int)p.Shape]++;
                    ushort surface = child.SurfaceOf(p);
                    surfaces[surface] = surfaces.GetValueOrDefault(surface) + 1;
                    if (p.Shape == CollisionShape.Box)
                    {
                        boxes++;
                        Vector3 c = (child.Vertices[p.A] + child.Vertices[p.B] + child.Vertices[p.C] + child.Vertices[p.D]) / 4;
                        bool fit = true;
                        foreach (int k in (int[])[p.A, p.B, p.C, p.D])
                        {
                            fit &= Inside(child.Vertices[k], lo, hi) && Inside((2 * c) - child.Vertices[k], lo, hi);
                        }

                        boxesFit += fit ? 1 : 0;
                    }
                    else if (p.Shape is CollisionShape.Sphere or CollisionShape.Capsule or CollisionShape.Cylinder)
                    {
                        rounds++;
                        var r = new Vector3(p.Radius);
                        bool fit = Inside(child.Vertices[p.A] - r, lo, hi) && Inside(child.Vertices[p.A] + r, lo, hi);
                        if (p.B >= 0)
                        {
                            fit &= Inside(child.Vertices[p.B] - r, lo, hi) && Inside(child.Vertices[p.B] + r, lo, hi);
                        }

                        roundsFit += fit ? 1 : 0;
                    }
                }

                if (child.Nodes.Length > 0)
                {
                    withBvh++;
                    nodes += child.Nodes.Length;
                    long leafPolygons = child.Nodes.Where(n => n.IsLeaf).Sum(n => (long)n.PolygonCount);
                    covered += leafPolygons == child.Polygons.Length ? 1 : 0;
                }
            }

            lock (_gate)
            {
                _decoded++;
                _complete += bound.Notes.Count == 0 ? 1 : 0;
                _world += bound.IsPlacedInWorld ? 1 : 0;
                _stored += stored ? 1 : 0;
                _children += bound.Children.Count;
                _transforms += transforms;
                _vertices += bound.VertexCount;
                _polygons += bound.PolygonCount;
                _outside += outside;
                _boxes += boxes;
                _boxesFit += boxesFit;
                _rounds += rounds;
                _roundsFit += roundsFit;
                _withBvh += withBvh;
                _bvhCovered += covered;
                _bvhNodes += nodes;
                _childrenWithPolygons += withPolygons;
                for (int i = 0; i < shapes.Length; i++)
                {
                    _shapes[i] += shapes[i];
                }

                foreach ((ushort id, long count) in surfaces)
                {
                    _surfacePolygons[id] = _surfacePolygons.GetValueOrDefault(id) + count;
                }

                foreach (string note in bound.Notes)
                {
                    string key = Shorten(note);
                    _notes[key] = (_notes.GetValueOrDefault(key).Count + 1, _notes.TryGetValue(key, out var n) ? n.Example : offset);
                }
            }
        }

        public void Print(SurfaceNames names, TimeSpan time)
        {
            int total = _decoded + Failed;
            Console.WriteLine();
            Console.WriteLine($"Decoded {_decoded:N0} of {total:N0} ({Percent(_decoded, total)}) in {time.TotalSeconds:F1} s; {_complete:N0} with nothing left over; {Failed:N0} failed.");
            Console.WriteLine($"  In world space: {_world:N0}. With a system block stored uncompressed after the stream: {_stored:N0}.");
            Console.WriteLine($"  Children: {_children:N0} (decoded geometries), {_transforms:N0} with a transform that is not identity.");
            Console.WriteLine($"  Vertices: {_vertices:N0}, of which {_outside:N0} lie more than 5 cm outside their geometry's box.");
            Console.WriteLine($"  Polygons: {_polygons:N0}: triangles {_shapes[0]:N0}, spheres {_shapes[1]:N0}, capsules {_shapes[2]:N0}, boxes {_shapes[3]:N0}, cylinders {_shapes[4]:N0}, unknown {_shapes[5]:N0}.");
            Console.WriteLine($"  Boxes whose 8 corners lie in the geometry's box: {_boxesFit:N0} of {_boxes:N0}. Spheres, capsules, cylinders inside: {_roundsFit:N0} of {_rounds:N0}.");
            Console.WriteLine($"  BVH: {_withBvh:N0} of {_childrenWithPolygons:N0} geometries with polygons have one ({_bvhNodes:N0} nodes); in {_bvhCovered:N0} the leaves cover every polygon exactly once.");
            long named = _surfacePolygons.Where(s => names.Find(s.Key) is not null).Sum(s => s.Value);
            Console.WriteLine($"  Surfaces: {_surfacePolygons.Count:N0} distinct ids, {_surfacePolygons.Keys.Count(k => names.Find(k) is not null):N0} named from {names.Count:N0} material names; named polygons {Percent(named, _polygons)}.");
            foreach ((ushort id, long count) in _surfacePolygons.OrderByDescending(s => s.Value).Take(25))
            {
                Console.WriteLine($"    0x{id:X4} {names.NameOf(id),-32} {count,12:N0}  {Percent(count, _polygons)}");
            }

            foreach ((string note, (int count, long example)) in _notes.OrderByDescending(n => n.Value.Count).Take(10))
            {
                Console.WriteLine($"  Note ×{count:N0} (e.g. 0x{example:X}): {note}");
            }

            foreach ((string failure, (int count, long example)) in _failures.OrderByDescending(n => n.Value.Count).Take(10))
            {
                Console.WriteLine($"  Failed ×{count:N0} (e.g. 0x{example:X}): {failure}");
            }
        }

        private static bool Inside(Vector3 v, Vector3 lo, Vector3 hi) => v.X >= lo.X && v.Y >= lo.Y && v.Z >= lo.Z && v.X <= hi.X && v.Y <= hi.Y && v.Z <= hi.Z;
    }

    /// <summary>Figures over many tiles.</summary>
    private sealed class NavStats
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _notes = [];
        private readonly Dictionary<string, int> _failures = [];
        private readonly long[] _flagBits = new long[32], _word08 = new long[32], _word1C = new long[32], _word20 = new long[32], _word24 = new long[32];
        private readonly Dictionary<int, long> _corners = [];
        private readonly Dictionary<uint, int> _content = [];
        private readonly Dictionary<uint, long> _flagHighs = [];
        private readonly HashSet<uint> _areas = [];
        private int _decoded, _complete, _duplicateAreas;
        private long _vertices, _polygons, _edges, _edgesSame, _edgesOther, _edgesNone, _edgesSameValid, _edgesBack;
        private long _cellFit, _cellChecked;

        public int Failed { get; private set; }

        public void Fail(string message)
        {
            lock (_gate)
            {
                Failed++;
                string key = Shorten(message);
                _failures[key] = _failures.GetValueOrDefault(key) + 1;
            }
        }

        public void Add(NavMesh tile)
        {
            long same = 0, other = 0, none = 0, sameValid = 0, back = 0, cellFit = 0, cellChecked = 0;
            var corners = new Dictionary<int, long>();
            var bits = new long[5, 32];
            var highs = new Dictionary<uint, long>();
            for (int p = 0; p < tile.Polygons.Length; p++)
            {
                NavPolygon polygon = tile.Polygons[p];
                corners[polygon.Count] = corners.GetValueOrDefault(polygon.Count) + 1;
                uint[] words = [polygon.Flags, polygon.Word08, polygon.Word1C, polygon.Word20, polygon.Word24];
                for (int w = 0; w < 5; w++)
                {
                    for (int b = 0; b < 32; b++)
                    {
                        bits[w, b] += (words[w] >> b) & 1;
                    }
                }

                highs[polygon.Flags >> 16] = highs.GetValueOrDefault(polygon.Flags >> 16) + 1;
                if (polygon.Count == 0)
                {
                    continue;
                }

                // The cell box (whole metres) should hold the polygon's corners.
                cellChecked++;
                bool fits = true;
                foreach (Vector3 c in tile.Corners(polygon))
                {
                    fits &= c.X >= polygon.CellMin.X - 1 && c.X <= polygon.CellMax.X + 1 && c.Y >= polygon.CellMin.Y - 1 && c.Y <= polygon.CellMax.Y + 1;
                }

                cellFit += fits ? 1 : 0;
                for (int k = 0; k < polygon.Count; k++)
                {
                    NavEdge edge = tile.Edges[polygon.FirstIndex + k];
                    if (edge.Polygon == 0x3FFF || edge.Polygon == 0xFFFF || edge.AreaId >= NavMesh.GridSize * NavMesh.GridSize)
                    {
                        none++;
                    }
                    else if (edge.AreaId == tile.AreaId)
                    {
                        same++;
                        if (edge.Polygon < tile.Polygons.Length)
                        {
                            sameValid++;

                            // Does the polygon across lead back here?
                            NavPolygon across = tile.Polygons[edge.Polygon];
                            for (int j = 0; j < across.Count; j++)
                            {
                                if (tile.Edges[across.FirstIndex + j].Polygon == p && tile.Edges[across.FirstIndex + j].AreaId == tile.AreaId)
                                {
                                    back++;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        other++;
                    }
                }
            }

            lock (_gate)
            {
                _decoded++;
                _complete += tile.Notes.Count == 0 ? 1 : 0;
                _duplicateAreas += _areas.Add(tile.AreaId) ? 0 : 1;
                _vertices += tile.Vertices.Length;
                _polygons += tile.Polygons.Length;
                _edges += tile.Edges.Length;
                _edgesSame += same;
                _edgesOther += other;
                _edgesNone += none;
                _edgesSameValid += sameValid;
                _edgesBack += back;
                _cellFit += cellFit;
                _cellChecked += cellChecked;
                _content[tile.ContentFlags] = _content.GetValueOrDefault(tile.ContentFlags) + 1;
                foreach ((int count, long n) in corners)
                {
                    _corners[count] = _corners.GetValueOrDefault(count) + n;
                }

                foreach ((uint high, long n) in highs)
                {
                    _flagHighs[high] = _flagHighs.GetValueOrDefault(high) + n;
                }

                for (int b = 0; b < 32; b++)
                {
                    _flagBits[b] += bits[0, b];
                    _word08[b] += bits[1, b];
                    _word1C[b] += bits[2, b];
                    _word20[b] += bits[3, b];
                    _word24[b] += bits[4, b];
                }

                foreach (string note in tile.Notes)
                {
                    string key = Shorten(note);
                    _notes[key] = _notes.GetValueOrDefault(key) + 1;
                }
            }
        }

        public void Print(TimeSpan time)
        {
            int total = _decoded + Failed;
            Console.WriteLine();
            Console.WriteLine($"Decoded {_decoded:N0} of {total:N0} ({Percent(_decoded, total)}) in {time.TotalSeconds:F1} s; {_complete:N0} with nothing left over; {Failed:N0} failed.");
            Console.WriteLine($"  Distinct tiles: {_areas.Count:N0} (and {_duplicateAreas:N0} more of an area already seen).");
            Console.WriteLine($"  Content flags (+0x10): " + string.Join(", ", _content.OrderBy(c => c.Key).Select(c => $"{c.Key}: {c.Value:N0}")));
            Console.WriteLine($"  Vertices {_vertices:N0}, polygons {_polygons:N0}, edges {_edges:N0}.");
            Console.WriteLine("  Corners per polygon: " + string.Join(", ", _corners.OrderBy(c => c.Key).Select(c => $"{c.Key}: {c.Value:N0}")));
            Console.WriteLine($"  Polygons inside their cell box (±1 m): {_cellFit:N0} of {_cellChecked:N0}.");
            Console.WriteLine($"  Edges to a polygon of the same tile {_edgesSame:N0} ({_edgesSameValid:N0} in range, {_edgesBack:N0} leading back), of another tile {_edgesOther:N0}, to none {_edgesNone:N0}.");
            Bits("Flags (+0x18)", _flagBits);
            Console.WriteLine("  Flags (+0x18) high half: " + string.Join(", ", _flagHighs.OrderBy(c => c.Key).Take(40).Select(c => $"{c.Key}: {c.Value:N0}")));
            Bits("Word +0x08", _word08);
            Bits("Word +0x1C", _word1C);
            Bits("Word +0x20", _word20);
            Bits("Word +0x24", _word24);
            foreach ((string note, int count) in _notes.OrderByDescending(n => n.Value).Take(10))
            {
                Console.WriteLine($"  Note ×{count:N0}: {note}");
            }

            foreach ((string failure, int count) in _failures.OrderByDescending(n => n.Value).Take(10))
            {
                Console.WriteLine($"  Failed ×{count:N0}: {failure}");
            }

            void Bits(string title, long[] counts) =>
                Console.WriteLine($"  {title} bits: " + string.Join(", ", Enumerable.Range(0, 32).Where(b => counts[b] > 0).Select(b => $"{b}: {counts[b]:N0}")));
        }
    }

    private static string Percent(long part, long whole) => whole == 0 ? "–" : (100.0 * part / whole).ToString("0.##", Invariant) + "%";

    /// <summary>A message with its numbers taken out, so like messages count together.</summary>
    private static string Shorten(string message)
    {
        var builder = new StringBuilder(message.Length);
        bool digits = false;
        foreach (char c in message)
        {
            if (char.IsDigit(c) || (digits && (c is ',' or '.' or 'x' or (>= 'A' and <= 'F'))))
            {
                if (!digits)
                {
                    builder.Append('#');
                }

                digits = true;
                continue;
            }

            digits = false;
            builder.Append(c);
        }

        return builder.ToString();
    }
}
