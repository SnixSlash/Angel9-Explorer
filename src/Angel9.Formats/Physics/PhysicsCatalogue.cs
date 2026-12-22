using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Compression;
using Angel9.Core.IO;
using Angel9.Formats.Navigation;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Physics;

/// <summary>What a physics catalogue found a resource to be.</summary>
public enum PhysicsKind : byte
{
    Bounds,
    NavMesh,
    RayTracingBvh,
}

/// <summary>
/// One resource of an archive that holds collision or navigation, with its box in the world
/// (for a model's own bounds, around its origin).
/// </summary>
/// <param name="Offset">The resource's entry offset.</param>
/// <param name="Count">A bound's children, or a tile's polygons.</param>
/// <param name="AreaId">A tile's area id; 0 otherwise.</param>
/// <param name="Flags">A tile's content flags; 0 otherwise.</param>
public readonly record struct PhysicsItem(long Offset, PhysicsKind Kind, Vector3 Min, Vector3 Max, int Count, uint AreaId, uint Flags = 0)
{
    public Vector3 Centre => (Min + Max) / 2;

    /// <summary>Map collision placed in the world as it is (see <see cref="CollisionBounds.IsPlacedInWorld"/>).</summary>
    public bool InWorld => Kind switch
    {
        PhysicsKind.NavMesh => !NavMesh.IsVehicleFlags(Flags),
        PhysicsKind.Bounds => CollisionBounds.IsWorldBox(Min, Max),
        _ => false,
    };

    /// <summary>A readable label for the entry list: where it is.</summary>
    public string? Label => Kind switch
    {
        PhysicsKind.NavMesh when !InWorld => "navmesh_vehicle",
        PhysicsKind.NavMesh => $"navmesh_{AreaId % NavMesh.GridSize}_{AreaId / NavMesh.GridSize}",
        PhysicsKind.Bounds when InWorld => $"collision_{Coordinate(Centre.X)}_{Coordinate(Centre.Y)}",
        PhysicsKind.Bounds => "collision_model",
        _ => null,
    };

    public ContentKind Content => Kind switch
    {
        PhysicsKind.Bounds => ContentKind.Bounds,
        PhysicsKind.NavMesh => ContentKind.NavMesh,
        _ => ContentKind.RayTracingBvh,
    };

    private static string Coordinate(float value) => value < 0 ? $"m{-MathF.Round(value):0}" : $"{MathF.Round(value):0}";
}

/// <summary>Progress of a catalogue pass: resources looked at, of how many.</summary>
public readonly record struct PhysicsProgress(int Done, int Total);

/// <summary>
/// An archive's collision bounds, navmesh tiles and ray-tracing BVHs, found after the scan by
/// reading the first block of every resource the scan could not name, and the two resources of
/// the road graph. The scan cache stays as it is; entries are typed from this in memory.
/// </summary>
public sealed class PhysicsCatalogue
{
    /// <summary>Bump when what a pass finds changes, so cached catalogues are rebuilt.</summary>
    public const int Version = 1;

    private readonly Dictionary<long, int> _byOffset;

    public PhysicsCatalogue(string archivePath, FileStamp stamp, PhysicsItem[] items, long roadNodes = -1, long roadLinks = -1)
    {
        ArchivePath = archivePath;
        Stamp = stamp;
        Items = items;
        RoadNodes = roadNodes;
        RoadLinks = roadLinks;
        _byOffset = new Dictionary<long, int>(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            _byOffset[items[i].Offset] = i;
        }
    }

    public string ArchivePath { get; }

    public FileStamp Stamp { get; }

    /// <summary>In entry order.</summary>
    public PhysicsItem[] Items { get; }

    /// <summary>The entry offset of the road graph's nodes resource, or −1.</summary>
    public long RoadNodes { get; }

    /// <summary>The entry offset of the road graph's links resource, or −1.</summary>
    public long RoadLinks { get; }

    public bool HasRoads => RoadNodes >= 0 && RoadLinks >= 0;

    public int Count(PhysicsKind kind) => Items.Count(i => i.Kind == kind);

    public PhysicsItem? ItemAt(long offset) => _byOffset.TryGetValue(offset, out int i) ? Items[i] : null;

    /// <summary>True for the archives that hold only ray-tracing BVHs (<c>*_bvh4.rpf</c>).</summary>
    public static bool IsBvhArchive(string path) => Path.GetFileNameWithoutExtension(path).EndsWith("_bvh4", StringComparison.OrdinalIgnoreCase);

    /// <summary>Resources the scan could not name: the only ones that can be any of these.</summary>
    public static bool IsCandidate(ArchiveEntry entry) => entry.Kind == FileKind.Resource && entry.Content is ContentKind.Other or ContentKind.NotChecked;

    /// <summary>
    /// Looks at the first block of every candidate resource, and of every big metadata resource
    /// (for the road graph), in one pass in archive order: on a hard disk that order is what keeps it quick.
    /// </summary>
    public static PhysicsCatalogue Build(IByteSource source, ArchiveIndex index, string archivePath, FileStamp stamp, IProgress<PhysicsProgress>? progress = null, CancellationToken cancellationToken = default, int maxThreads = 0)
    {
        if (IsBvhArchive(archivePath))
        {
            // Built for the GPU from the models at run time: every resource there is one, and none holds geometry.
            return new PhysicsCatalogue(archivePath, stamp, [.. index.Entries.Where(IsCandidate).Select(e => new PhysicsItem(e.Offset, PhysicsKind.RayTracingBvh, default, default, 0, 0))]);
        }

        ArchiveEntry[] candidates = [.. index.Entries.Where(e => IsCandidate(e) || RoadGraph.MightHold(e))];
        var found = new PhysicsItem?[candidates.Length];
        long nodes = long.MaxValue;
        long links = long.MaxValue;
        int done = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxThreads > 0 ? maxThreads : Math.Max(1, Environment.ProcessorCount / 2),
        };
        progress?.Report(new PhysicsProgress(0, candidates.Length));
        Parallel.For(0, candidates.Length, options, () => (Reader: new ResourceReader(source), Types: new List<uint>()), (i, _, state) =>
        {
            try
            {
                ReadOnlySpan<byte> head = state.Reader.ReadFirstBlock(candidates[i]);
                if (!IsCandidate(candidates[i]))
                {
                    switch (RoadGraph.Classify(head, state.Types))
                    {
                        case RoadGraph.Part.Nodes:
                            InterlockedMin(ref nodes, candidates[i].Offset);
                            break;
                        case RoadGraph.Part.Links:
                            InterlockedMin(ref links, candidates[i].Offset);
                            break;
                    }
                }
                else
                {
                    found[i] = Classify(head, candidates[i].Offset);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                // Not readable as indexed: leave it as it was.
            }

            if (Interlocked.Increment(ref done) % 1024 == 0)
            {
                progress?.Report(new PhysicsProgress(done, candidates.Length));
            }

            return state;
        }, _ => { });
        progress?.Report(new PhysicsProgress(candidates.Length, candidates.Length));
        return new PhysicsCatalogue(archivePath, stamp, [.. found.OfType<PhysicsItem>()], nodes == long.MaxValue ? -1 : nodes, links == long.MaxValue ? -1 : links);
    }

    private static void InterlockedMin(ref long target, long value)
    {
        long seen = Volatile.Read(ref target);
        while (value < seen)
        {
            long before = Interlocked.CompareExchange(ref target, value, seen);
            if (before == seen)
            {
                return;
            }

            seen = before;
        }
    }

    /// <summary>What a resource's first block shows it to be, or null for none of these.</summary>
    public static PhysicsItem? Classify(ReadOnlySpan<byte> head, long offset)
    {
        if (CollisionBounds.TryReadRoot(head, out byte type, out Vector3 min, out Vector3 max, out _))
        {
            int children = type == CollisionBounds.CompositeType ? BitConverter.ToUInt16(head[0x98..]) : 1;
            return new PhysicsItem(offset, PhysicsKind.Bounds, min, max, children, 0);
        }

        if (NavMesh.TryReadArea(head, out uint area, out int polygons))
        {
            uint flags = BitConverter.ToUInt32(head[0x10..]);
            float height = BitConverter.ToSingle(head[0x68..]);
            height = float.IsFinite(height) ? height : 0;
            if (NavMesh.IsVehicleFlags(flags))
            {
                // In the vehicle's own space: only the size is known from the header.
                var size = new Vector3(BitConverter.ToSingle(head[0x60..]), BitConverter.ToSingle(head[0x64..]), height);
                return new PhysicsItem(offset, PhysicsKind.NavMesh, -size / 2, size / 2, polygons, area, flags);
            }

            Vector2 corner = NavMesh.TileMin(area);
            return new PhysicsItem(offset, PhysicsKind.NavMesh, new Vector3(corner, 0), new Vector3(corner + new Vector2(NavMesh.TileSize), height), polygons, area, flags);
        }

        return null;
    }
}

/// <summary>Physics catalogues kept between runs, one file per archive, keyed by its path, size and time.</summary>
public sealed class PhysicsCatalogueCache(string directory)
{
    private const string Extension = ".e9phys";
    private const int FormatVersion = 2;
    private static ReadOnlySpan<byte> Magic => "E9PH"u8;

    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "physics-cache");

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>The cached catalogue, or a fresh build that is then cached if the archive did not change meanwhile.</summary>
    public static PhysicsCatalogue LoadOrBuild(FileByteSource archive, ArchiveIndex index, PhysicsCatalogueCache? cache, out bool fromCache, IProgress<PhysicsProgress>? progress = null, CancellationToken cancellationToken = default, int maxThreads = 0)
    {
        string path = Path.GetFullPath(archive.Path);
        FileStamp? before = TryStamp(path);
        if (cache is not null && before is { } stamp && cache.TryLoad(path, stamp) is { } cached)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        PhysicsCatalogue catalogue = PhysicsCatalogue.Build(archive, index, path, before ?? default, progress, cancellationToken, maxThreads);
        if (cache is not null && before is { } start && index.IsComplete && TryStamp(path) == start)
        {
            cache.TrySave(catalogue);
        }

        return catalogue;
    }

    public PhysicsCatalogue? TryLoad(string archivePath, FileStamp stamp)
    {
        string archive = Path.GetFullPath(archivePath);
        string file = FileFor(archive);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            byte[] data = File.ReadAllBytes(file);
            PhysicsCatalogue? catalogue = Parse(data, archive, stamp);
            if (catalogue is null)
            {
                TryDelete(file);
            }

            return catalogue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException)
        {
            TryDelete(file);
            return null;
        }
    }

    public bool TrySave(PhysicsCatalogue catalogue)
    {
        string file = FileFor(Path.GetFullPath(catalogue.ArchivePath));
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllBytes(partial, Serialize(catalogue));
            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    private string FileFor(string fullArchivePath)
    {
        string key = OperatingSystem.IsWindows() ? fullArchivePath.ToUpperInvariant() : fullArchivePath;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

    private static byte[] Serialize(PhysicsCatalogue catalogue)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(PhysicsCatalogue.Version);
            writer.Write(CarvingScanner.Version);
            writer.Write(catalogue.ArchivePath);
            writer.Write(catalogue.Stamp.Length);
            writer.Write(catalogue.Stamp.LastWriteTimeUtc.Ticks);
            writer.Write(catalogue.RoadNodes);
            writer.Write(catalogue.RoadLinks);
            writer.Write(catalogue.Items.Length);
            foreach (PhysicsItem item in catalogue.Items)
            {
                writer.Write(item.Offset);
                writer.Write((byte)item.Kind);
                Write(writer, item.Min);
                Write(writer, item.Max);
                writer.Write(item.Count);
                writer.Write(item.AreaId);
                writer.Write(item.Flags);
            }
        }

        stream.Write(BitConverter.GetBytes(Adler32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length))));
        return stream.ToArray();
    }

    private static PhysicsCatalogue? Parse(byte[] data, string archive, FileStamp stamp)
    {
        if (data.Length < Magic.Length + sizeof(uint) || !data.AsSpan().StartsWith(Magic))
        {
            return null;
        }

        int bodyLength = data.Length - sizeof(uint);
        if (Adler32.Compute(data.AsSpan(0, bodyLength)) != BitConverter.ToUInt32(data, bodyLength))
        {
            return null;
        }

        using var reader = new BinaryReader(new MemoryStream(data, Magic.Length, bodyLength - Magic.Length), Encoding.UTF8);
        if (reader.ReadInt32() != FormatVersion || reader.ReadInt32() != PhysicsCatalogue.Version || reader.ReadInt32() != CarvingScanner.Version
            || !string.Equals(reader.ReadString(), archive, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stored = new FileStamp(reader.ReadInt64(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc));
        if (stored != stamp)
        {
            return null;
        }

        long nodes = reader.ReadInt64();
        long links = reader.ReadInt64();
        int count = reader.ReadInt32();
        if (count < 0 || count > bodyLength / 44)
        {
            return null;
        }

        var items = new PhysicsItem[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = new PhysicsItem(reader.ReadInt64(), (PhysicsKind)reader.ReadByte(), Read(reader), Read(reader), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32());
        }

        return new PhysicsCatalogue(archive, stamp, items, nodes, links);
    }

    private static void Write(BinaryWriter writer, Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    private static Vector3 Read(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static FileStamp? TryStamp(string path)
    {
        try
        {
            return FileStamp.Of(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
