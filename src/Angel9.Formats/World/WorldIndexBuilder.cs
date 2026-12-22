using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text.RegularExpressions;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Formats.World;

/// <summary>Where a world build is.</summary>
public sealed record WorldBuildProgress(string Stage, long Done, long Total);

/// <summary>
/// Reads every map placement resource in a set of archives into a <see cref="WorldIndex"/>:
/// one pass over the archives' metadata and model entries, on all cores, then the links between
/// them (map file parents, LOD parents, interiors, archetypes and their models), then the checks
/// the stats report. Archive indexes come from the scan cache, or a scan when there is none.
/// </summary>
public static partial class WorldIndexBuilder
{
    /// <summary>Bump when what the builder produces changes, so cached worlds are rebuilt.</summary>
    public const int Version = 3;

    /// <summary>How far (metres) a batch instance may be from an entity it is the LOD parent of.</summary>
    private const float InstanceParentTolerance = 1f;

    /// <summary>Every .rpf archive under a game folder, in a fixed order.</summary>
    public static IReadOnlyList<string> FindArchives(string gameFolder) =>
        [.. Directory.EnumerateFiles(gameFolder, "*.rpf", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <exception cref="IOException">An archive cannot be read.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static WorldIndex Build(
        IReadOnlyList<string> archivePaths,
        ScanCache? scanCache,
        IProgress<WorldBuildProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxThreads = 0)
    {
        var clock = Stopwatch.StartNew();
        var sources = new List<FileByteSource>();
        try
        {
            var archives = new List<WorldArchive>();
            var indexes = new List<ArchiveIndex>();
            var namer = new ContentNamer();
            for (int a = 0; a < archivePaths.Count; a++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new WorldBuildProgress($"Loading the index of {Path.GetFileName(archivePaths[a])}", a, archivePaths.Count));
                var source = new FileByteSource(archivePaths[a]);
                sources.Add(source);
                FileStamp stamp = FileStamp.Of(source.Path);
                IndexResult index = ArchiveIndexer.Load(source, scanCache, cancellationToken: cancellationToken, namer: namer);
                archives.Add(new WorldArchive(source.Path, stamp));
                indexes.Add(index.Index);
            }

            var pass = new Pass(sources, indexes, maxThreads, progress, cancellationToken);
            pass.Run();
            var stats = new StatsBuilder();
            stats.Add("time.read", clock.Elapsed.TotalSeconds, "Seconds reading the archives");
            WorldData data = Assemble(archives, pass, stats, cancellationToken);
            stats.Add("time.total", clock.Elapsed.TotalSeconds, "Seconds in all");
            data.Stats = stats.Items;
            return new WorldIndex(data, pass.Instances, null, 0);
        }
        finally
        {
            foreach (FileByteSource source in sources)
            {
                source.Dispose();
            }
        }
    }

    /// <summary>The parallel read of every metadata and model entry.</summary>
    private sealed class Pass(List<FileByteSource> sources, List<ArchiveIndex> indexes, int maxThreads, IProgress<WorldBuildProgress>? progress, CancellationToken cancellationToken)
    {
        public readonly ConcurrentBag<MapResourceContent> Contents = [];
        public readonly ConcurrentDictionary<string, int> Failures = new();
        public readonly List<DrawableRef> Drawables = [];
        public readonly HashSet<string> Names = new(StringComparer.Ordinal);
        public PropInstance[] Instances = [];
        public long MetadataEntries, MapResources, StoredGraphics, Models, UnnamedModels, UnreadableModels;
        public long BlockTablesPastFirstBlock, SystemIncomplete, GraphicsAfterGap;

        /// <summary>Per archive: entity records in resources that are not map files (entity groups).</summary>
        public long[] GroupEntityRecords = new long[sources.Count];

        public void Run()
        {
            var work = new List<(int Archive, int Entry, bool Model)>();
            for (int a = 0; a < indexes.Count; a++)
            {
                IReadOnlyList<ArchiveEntry> entries = indexes[a].Entries;
                for (int e = 0; e < entries.Count; e++)
                {
                    ArchiveEntry entry = entries[e];
                    if (entry.Kind == FileKind.Resource && entry.Content == ContentKind.Metadata)
                    {
                        work.Add((a, e, false));
                    }
                    else if (DrawableCatalogue.IsModel(entry))
                    {
                        work.Add((a, e, true));
                    }
                }
            }

            long done = 0;
            var parts = new ConcurrentBag<(int Archive, DrawableCatalogue.Part Part)>();
            var options = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = maxThreads > 0 ? maxThreads : Environment.ProcessorCount,
            };
            Parallel.ForEach(
                System.Collections.Concurrent.Partitioner.Create(0, work.Count, 64),
                options,
                () => new Worker(sources, indexes),
                (range, _, worker) =>
                {
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        (int archive, int entry, bool model) = work[i];
                        if (model)
                        {
                            worker.Model(archive, indexes[archive].Entries[entry], cancellationToken);
                        }
                        else
                        {
                            worker.Metadata(archive, indexes[archive].Entries[entry], this, cancellationToken);
                        }
                    }

                    long now = Interlocked.Add(ref done, range.Item2 - range.Item1);
                    progress?.Report(new WorldBuildProgress("Reading map data and models", now, work.Count));
                    return worker;
                },
                worker =>
                {
                    foreach ((int archive, DrawableCatalogue.Part part) in worker.Parts)
                    {
                        parts.Add((archive, part));
                    }

                    Interlocked.Add(ref MetadataEntries, worker.MetadataEntries);
                    Interlocked.Add(ref MapResources, worker.MapResources);
                    Interlocked.Add(ref StoredGraphics, worker.StoredGraphics);
                    Interlocked.Add(ref BlockTablesPastFirstBlock, worker.TablesPastFirstBlock);
                    Interlocked.Add(ref SystemIncomplete, worker.SystemIncomplete);
                    Interlocked.Add(ref GraphicsAfterGap, worker.GraphicsAfterGap);
                    for (int a = 0; a < GroupEntityRecords.Length; a++)
                    {
                        Interlocked.Add(ref GroupEntityRecords[a], worker.GroupEntityRecords[a]);
                    }
                    foreach ((string reason, int count) in worker.Failures)
                    {
                        Failures.AddOrUpdate(reason, count, (_, old) => old + count);
                    }
                });

            // Drawables in archive and entry order, so the lookup's tie-break does not depend on threads.
            foreach ((int _, DrawableCatalogue.Part part) in parts.OrderBy(p => p.Archive))
            {
                Drawables.AddRange(part.Drawables);
                Names.UnionWith(part.Names);
                Models += part.Models;
                UnnamedModels += part.Unnamed;
                UnreadableModels += part.Unreadable;
            }

            Drawables.Sort((x, y) => x.Archive != y.Archive ? x.Archive.CompareTo(y.Archive)
                : x.EntryOffset != y.EntryOffset ? x.EntryOffset.CompareTo(y.EntryOffset)
                : x.DictionaryIndex.CompareTo(y.DictionaryIndex));
        }
    }

    /// <summary>One thread's readers and results.</summary>
    private sealed class Worker(List<FileByteSource> sources, List<ArchiveIndex> indexes)
    {
        private readonly ResourceReader?[] _readers = new ResourceReader?[sources.Count];
        private readonly MetaView _view = new();
        private readonly MapResourceReader _maps = new();
        private readonly List<uint> _types = [];
        private readonly Dictionary<int, DrawableCatalogue.Part> _parts = [];

        public readonly Dictionary<string, int> Failures = [];
        public long MetadataEntries, MapResources, StoredGraphics, TablesPastFirstBlock, SystemIncomplete, GraphicsAfterGap;
        public readonly long[] GroupEntityRecords = new long[sources.Count];

        public IEnumerable<(int, DrawableCatalogue.Part)> Parts => _parts.Select(p => (p.Key, p.Value));

        public void Metadata(int archive, ArchiveEntry entry, Pass pass, CancellationToken cancellationToken)
        {
            MetadataEntries++;
            ResourceReader reader = Reader(archive);
            try
            {
                // The block table is nearly always in the first block, which says whether the
                // resource is map data without decoding the rest.
                ReadOnlySpan<byte> head = reader.ReadFirstBlock(entry);
                if (!MetaView.LooksLikeMeta(head))
                {
                    return;
                }

                bool known = MetaView.TryReadBlockTypes(head, _types);
                if (known && !MapResourceReader.IsMapResource(_types))
                {
                    // Entity groups keep entities in their own space and nothing places them: counted only.
                    if (_types.Contains(MapSchema.EntityDef) && _view.Open(reader.Read(indexes[archive], entry, includeGraphics: false, cancellationToken)))
                    {
                        GroupEntityRecords[archive] += MapResourceReader.CountEntityRecords(_view);
                    }

                    return;
                }

                // Grass instances are only counted, so the graphics part is wanted only for props.
                bool props = !known || _types.Contains(MapSchema.PropInstance);
                // Parts stored uncompressed (a later system block, or the graphics part) are taken
                // in as real map resources lay them out.
                (ResourceData data, MetaStorage storage) = MetaResource.Assemble(reader, indexes[archive], entry, includeGraphics: props, cancellationToken);
                if (!_view.Open(data))
                {
                    return;
                }

                if (!known)
                {
                    TablesPastFirstBlock++;
                    _types.Clear();
                    _types.AddRange(_view.Blocks.Select(b => b.Type));
                    if (!MapResourceReader.IsMapResource(_types))
                    {
                        GroupEntityRecords[archive] += MapResourceReader.CountEntityRecords(_view);
                        return;
                    }
                }

                SystemIncomplete += (storage & MetaStorage.SystemBlockStored) != 0 ? 1 : 0;
                GraphicsAfterGap += (storage & MetaStorage.GraphicsAfterGap) != 0 ? 1 : 0;
                StoredGraphics += (storage & MetaStorage.GraphicsStored) != 0 ? 1 : 0;

                MapResourceContent? content = _maps.Read(_view);
                if (content is null)
                {
                    return;
                }

                MapResources++;
                content.Archive = archive;
                content.EntryOffset = entry.Offset;
                pass.Contents.Add(content);
            }
            catch (InvalidDataException ex)
            {
                string reason = Digits().Replace(ex.Message, "#");
                Failures[reason] = Failures.GetValueOrDefault(reason) + 1;
            }
        }

        public void Model(int archive, ArchiveEntry entry, CancellationToken cancellationToken)
        {
            if (!_parts.TryGetValue(archive, out DrawableCatalogue.Part? part))
            {
                _parts[archive] = part = new DrawableCatalogue.Part();
            }

            DrawableCatalogue.Add(Reader(archive), indexes[archive], entry, (ushort)archive, part, cancellationToken);
        }

        private ResourceReader Reader(int archive) => _readers[archive] ??= new ResourceReader(sources[archive]);
    }

    private static WorldData Assemble(List<WorldArchive> archives, Pass pass, StatsBuilder stats, CancellationToken cancellationToken)
    {
        MapResourceContent[] contents = [.. pass.Contents.OrderBy(c => c.Archive).ThenBy(c => c.EntryOffset)];
        var mapFiles = new MapFile[contents.Length];
        var entities = new List<WorldEntity>();
        var batches = new List<PropBatch>();
        var grass = new List<GrassBatch>();
        var archetypes = new List<ArchetypeDef>();
        var uniqueArchetypes = new Dictionary<ArchetypeDef, int>(ArchetypeComparer.Instance);
        long archetypeRecords = 0;
        var interiors = new List<InteriorDef>();
        var interiorEntities = new List<WorldEntity>();
        var sets = new List<InteriorEntitySet>();
        var placements = new List<(int Entity, RawPlacement Raw)>();
        long instanceCount = contents.Sum(c => (long)c.Instances.Length);
        if (instanceCount > Array.MaxLength)
        {
            throw new InvalidDataException($"{instanceCount:N0} prop instances are more than one array holds.");
        }

        var instances = new PropInstance[instanceCount];
        pass.Instances = instances;
        int instanceBase = 0;
        long entityRecords = 0, otherRecords = 0, nonUnit = 0, outside = 0, badMatrices = 0, grassInstances = 0;
        var problems = new Dictionary<string, int>();

        for (int m = 0; m < contents.Length; m++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MapResourceContent content = contents[m];
            ref MapFile file = ref mapFiles[m];
            file = content.File;
            file.Archive = content.Archive;
            file.EntryOffset = content.EntryOffset;
            file.Parent = -1;
            file.FirstEntity = entities.Count;
            file.EntityCount = content.Entities.Length;
            file.FirstBatch = batches.Count;
            file.BatchCount = content.Batches.Length;
            file.FirstGrass = grass.Count;
            file.GrassCount = content.Grass.Length;
            int[] archetypeIndex = new int[content.Archetypes.Length];
            file.ArchetypeCount = content.Archetypes.Length;

            foreach (WorldEntity raw in content.Entities)
            {
                WorldEntity entity = raw;
                entity.MapFile = m;
                entities.Add(entity);
            }

            foreach (RawPlacement placement in content.Placements)
            {
                placements.Add((file.FirstEntity + placement.Entity, placement));
            }

            foreach (PropBatch raw in content.Batches)
            {
                PropBatch batch = raw;
                batch.MapFile = m;
                batch.FirstInstance += instanceBase;
                batches.Add(batch);
            }

            content.Instances.CopyTo(instances, instanceBase);
            instanceBase += content.Instances.Length;

            foreach (GrassBatch raw in content.Grass)
            {
                GrassBatch batch = raw;
                batch.MapFile = m;
                grass.Add(batch);
            }

            // Most names are defined many times over, identically; each definition is kept once,
            // under the first file that has it.
            for (int a = 0; a < content.Archetypes.Length; a++)
            {
                ArchetypeDef key = content.Archetypes[a];
                key.MapFile = -1;
                if (!uniqueArchetypes.TryGetValue(key, out int index))
                {
                    index = archetypes.Count;
                    uniqueArchetypes.Add(key, index);
                    archetypes.Add(key with { MapFile = m });
                }

                archetypeIndex[a] = index;
            }

            archetypeRecords += content.Archetypes.Length;

            foreach (RawInterior raw in content.Interiors)
            {
                var interior = new InteriorDef
                {
                    NameHash = content.Archetypes[raw.Archetype].NameHash,
                    Archetype = archetypeIndex[raw.Archetype],
                    MapFile = m,
                    FirstEntity = interiorEntities.Count,
                    EntityCount = raw.Entities.Length,
                    FirstEntitySet = sets.Count,
                    EntitySetCount = raw.Sets.Length,
                    RoomCount = raw.Rooms,
                    PortalCount = raw.Portals,
                };
                foreach (WorldEntity local in raw.Entities)
                {
                    interiorEntities.Add(local with { MapFile = m });
                }

                foreach ((uint name, WorldEntity[] members) in raw.Sets)
                {
                    sets.Add(new InteriorEntitySet { NameHash = name, FirstEntity = interiorEntities.Count, EntityCount = members.Length });
                    foreach (WorldEntity local in members)
                    {
                        interiorEntities.Add(local with { MapFile = m });
                    }
                }

                interiors.Add(interior);
            }

            entityRecords += content.EntityRecords;
            otherRecords += content.OtherEntityRecords;
            nonUnit += content.NonUnitRotations;
            outside += content.InstancesOutsideBatch;
            badMatrices += content.BadInstanceMatrices;
            grassInstances += content.GrassInstances;
            foreach (string problem in content.Problems ?? [])
            {
                string reason = Digits().Replace(problem, "#");
                problems[reason] = problems.GetValueOrDefault(reason) + 1;
            }
        }

        var resolver = new Resolver(mapFiles, entities, batches, instances, archetypes, interiors, interiorEntities, sets, pass.Drawables, stats);

        // What was read.
        stats.Add("archives", archives.Count, "Archives read");
        stats.Add("resources.metadata", pass.MetadataEntries, "Metadata resources looked at");
        stats.Add("resources.map", pass.MapResources, "Map resources read (CMapData or CMapTypes)");
        stats.Add("resources.storedGraphics", pass.StoredGraphics, "Map resources whose graphics part is stored uncompressed");
        stats.Add("resources.tablePastFirstBlock", pass.BlockTablesPastFirstBlock, "Resources whose block table is past the first block");
        stats.Add("resources.systemIncomplete", pass.SystemIncomplete, "Map resources with a later system block stored uncompressed (read from the gap)");
        stats.Add("resources.graphicsAfterGap", pass.GraphicsAfterGap, "… whose graphics part was taken from the zlib stream after that block");
        stats.Add("resources.failed", pass.Failures.Values.Sum(), "Metadata resources that could not be read");
        stats.Add("mapFiles.world", mapFiles.Count(f => f.Space == MapSpace.World), "Map files (CMapData)");
        stats.Add("mapFiles.interior", mapFiles.Count(f => f.Space == MapSpace.Interior), "Interior definition files");
        stats.Add("mapFiles.other", mapFiles.Count(f => f.Space == MapSpace.Other), "Other CMapTypes files");
        long groupRecords = pass.GroupEntityRecords.Sum();
        stats.Add("entities.records", entityRecords + groupRecords, "Entity records (every CEntityDef in every block)");
        stats.Add("entities.map", entities.Count, "Entities placed by map files (incl. interior placements)");
        stats.Add("entities.interiorDefined", interiorEntities.Count, "Entities in interior definitions (incl. entity sets)");
        stats.Add("entities.groups", groupRecords, "Entity records in entity groups (own space, placed by nothing; counted only)");
        stats.Add("entities.other", otherRecords, "Other entity records in map files that nothing refers to");

        // Per archive, to compare with figures others give for levels.rpf alone.
        foreach (IGrouping<int, MapResourceContent> group in contents.GroupBy(c => c.Archive))
        {
            string name = Path.GetFileName(archives[group.Key].Path);
            stats.Add($"archive.{name}.mapFiles", group.Count(c => c.File.Space == MapSpace.World), $"{name}: map files");
            stats.Add($"archive.{name}.entityRecords", group.Sum(c => (long)c.EntityRecords) + pass.GroupEntityRecords[group.Key], $"{name}: entity records");
            stats.Add($"archive.{name}.propBatches", group.Sum(c => (long)c.Batches.Length), $"{name}: prop batches");
            stats.Add($"archive.{name}.propInstances", group.Sum(c => (long)c.Instances.Length), $"{name}: prop instances");
            stats.Add($"archive.{name}.grassBatches", group.Sum(c => (long)c.Grass.Length), $"{name}: grass batches");
            stats.Add($"archive.{name}.grassInstances", group.Sum(c => c.GrassInstances), $"{name}: grass instances");
            stats.Add($"archive.{name}.archetypes", group.Sum(c => (long)c.Archetypes.Length), $"{name}: archetype records");
        }
        stats.Add("entities.nonUnitRotation", nonUnit, "Entity rotations not of unit length (±0.001)");
        stats.Add("batches.prop", batches.Count, "Prop batches");
        stats.Add("instances.prop", instanceCount, "Prop instances");
        stats.Add("instances.outsideBatch", outside, "Prop instances more than 1 m outside their batch box");
        stats.Add("instances.badMatrix", badMatrices, "Prop instance matrices that are not rotation × scale");
        stats.Add("batches.grass", grass.Count, "Grass batches");
        stats.Add("instances.grass", grassInstances, "Grass instances (counted only)");
        stats.Add("archetypes.records", archetypeRecords, "Archetype records");
        stats.Add("archetypes.recordsTime", contents.Sum(c => c.Archetypes.Count(a => a.Kind == ArchetypeKind.Time)), "… of which CTimeArchetypeDef");
        stats.Add("archetypes.recordsInterior", contents.Sum(c => c.Archetypes.Count(a => a.Kind == ArchetypeKind.Interior)), "… of which CMloArchetypeDef");
        stats.Add("archetypes.unique", archetypes.Count, "Different archetype definitions (identical records kept once)");
        stats.Add("archetypes.distinct", archetypes.Select(a => a.NameHash).Distinct().Count(), "Distinct archetype names");
        stats.Add("interiors", interiors.Count, "Interior definitions (CMloArchetypeDef)");
        foreach ((string reason, int count) in pass.Failures.OrderByDescending(f => f.Value).Take(8))
        {
            stats.Add($"failure:{reason}", count, $"Failed: {reason}");
        }

        foreach ((string reason, int count) in problems.OrderByDescending(f => f.Value).Take(8))
        {
            stats.Add($"problem:{reason}", count, $"Problem: {reason}");
        }

        resolver.Run(placements, pass, cancellationToken);
        return new WorldData
        {
            Archives = archives,
            MapFiles = mapFiles,
            Entities = [.. resolver.Entities],
            Batches = [.. batches],
            Grass = [.. grass],
            Archetypes = [.. archetypes],
            Interiors = [.. interiors],
            InteriorEntities = [.. interiorEntities],
            InteriorEntitySets = [.. sets],
            InteriorPlacements = [.. resolver.Placements],
            Drawables = [.. pass.Drawables],
            Names = [.. pass.Names.Order(StringComparer.Ordinal)],
            InstanceCount = instanceCount,
            EntityGrid = resolver.EntityGrid!,
            BatchGrid = resolver.BatchGrid!,
        };
    }

    [GeneratedRegex("[0-9][0-9,.]*")]
    private static partial Regex Digits();

    internal sealed class StatsBuilder
    {
        public readonly List<WorldStat> Items = [];

        public void Add(string key, double value, string label) => Items.Add(new WorldStat(key, value, label));
    }
}

/// <summary>Compares archetype definitions byte for byte (they hold only numbers).</summary>
internal sealed class ArchetypeComparer : IEqualityComparer<ArchetypeDef>
{
    public static readonly ArchetypeComparer Instance = new();

    public bool Equals(ArchetypeDef x, ArchetypeDef y) => Bytes(ref x).SequenceEqual(Bytes(ref y));

    public int GetHashCode(ArchetypeDef value)
    {
        var hash = new HashCode();
        hash.AddBytes(Bytes(ref value));
        return hash.ToHashCode();
    }

    private static ReadOnlySpan<byte> Bytes(ref ArchetypeDef value) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref value, 1));
}
