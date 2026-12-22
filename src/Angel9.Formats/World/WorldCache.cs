using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.Compression;
using Angel9.Core.IO;
using Microsoft.Win32.SafeHandles;

namespace Angel9.Formats.World;

/// <summary>
/// Keeps built worlds on disk, one file per set of archives, so a world is built once and then
/// loads in about a second. A file is used only if every archive still has the path, size and
/// modification time it was built from, and the builder and record layouts are unchanged;
/// otherwise the world is built again. Records are stored as they are in memory (little-endian),
/// with an Adler-32 over everything before the prop instances, which come last and are read
/// from the file when asked for unless loaded up front. Lives in its own folder, apart from
/// the scan cache. Failing to read or write it is never an error: the caller just builds.
/// </summary>
public sealed class WorldCache(string directory)
{
    private const string Extension = ".e9world";
    private const int FormatVersion = 1;
    private const int InstanceAlignment = 64;
    private static ReadOnlySpan<byte> Magic => "E9WD"u8;

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Where worlds are kept unless told otherwise.</summary>
    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "world-cache");

    /// <summary>The cache file for a set of archives.</summary>
    public string FileFor(IReadOnlyList<string> archivePaths)
    {
        var key = new StringBuilder();
        foreach (string path in archivePaths.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase))
        {
            key.Append(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path).Append('\n');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()));
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

    /// <summary>The world built from exactly these archives as they are now, or null.</summary>
    /// <param name="loadInstances">Read the prop instances into memory too, rather than from the file when asked for.</param>
    public WorldIndex? TryLoad(IReadOnlyList<string> archivePaths, bool loadInstances = false)
    {
        string file = FileFor(archivePaths);
        SafeFileHandle? handle = null;
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            WorldIndex? index = Read(handle, archivePaths, loadInstances);
            if (index is null || loadInstances)
            {
                handle.Dispose();
            }

            return index;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ArgumentException or OverflowException)
        {
            handle?.Dispose();
            return null;
        }
    }

    /// <summary>Saves a world built from its <see cref="WorldIndex.Archives"/>. Returns false if nothing was written.</summary>
    public bool TrySave(WorldIndex index)
    {
        string file = FileFor([.. index.Archives.Select(a => a.Path)]);
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                Write(stream, index);
            }

            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    /// <summary>Deletes every cached world and returns how many there were.</summary>
    public int Clear()
    {
        int count = 0;
        foreach (string file in Files())
        {
            if (TryDelete(file))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>How many worlds are cached and how much space they take.</summary>
    public (int Count, long Bytes) Measure()
    {
        string[] files = Files();
        return (files.Length, files.Sum(f => new FileInfo(f).Length));
    }

    /// <summary>
    /// The world for these archives from the cache, or built and then cached.
    /// </summary>
    public static WorldIndex LoadOrBuild(
        IReadOnlyList<string> archivePaths,
        WorldCache? cache,
        ScanCache? scanCache,
        out bool fromCache,
        bool rebuild = false,
        bool loadInstances = false,
        IProgress<WorldBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!rebuild && cache?.TryLoad(archivePaths, loadInstances) is { } cached)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        WorldIndex built = WorldIndexBuilder.Build(archivePaths, scanCache, progress, cancellationToken);
        cache?.TrySave(built);
        return built;
    }

    private static void Write(Stream stream, WorldIndex index)
    {
        uint checksum = Adler32.Seed;
        var header = new MemoryStream();
        using (var writer = new BinaryWriter(header, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(WorldIndexBuilder.Version);
            foreach (int size in RecordSizes())
            {
                writer.Write(size);
            }

            writer.Write(index.Archives.Count);
            foreach (WorldArchive archive in index.Archives)
            {
                writer.Write(archive.Path);
                writer.Write(archive.Stamp.Length);
                writer.Write(archive.Stamp.LastWriteTimeUtc.Ticks);
            }

            writer.Write(index.Stats.Count);
            foreach (WorldStat stat in index.Stats)
            {
                writer.Write(stat.Key);
                writer.Write(stat.Value);
                writer.Write(stat.Label);
            }

            writer.Write(index.Names.Length);
            foreach (string name in index.Names)
            {
                writer.Write(name);
            }
        }

        Put(header.ToArray());
        Array(index.MapFiles);
        Array(index.Entities);
        Array(index.Batches);
        Array(index.GrassBatches);
        Array(index.Archetypes);
        Array(index.Interiors);
        Array(index.InteriorEntities);
        Array(index.InteriorEntitySets);
        Array(index.InteriorPlacements);
        Array(index.Drawables);
        Grid(index.EntityGrid);
        Grid(index.BatchGrid);
        Put(BitConverter.GetBytes(index.InstanceCount));

        // The checksum covers everything up to here; then padding, then the instances.
        stream.Write(BitConverter.GetBytes(checksum));
        long pad = (InstanceAlignment - (stream.Position % InstanceAlignment)) % InstanceAlignment;
        stream.Write(new byte[pad]);
        var buffer = new PropInstance[64 * 1024];
        for (long first = 0; first < index.InstanceCount; first += buffer.Length)
        {
            int count = (int)Math.Min(buffer.Length, index.InstanceCount - first);
            index.ReadInstances(first, buffer.AsSpan(0, count));
            stream.Write(MemoryMarshal.AsBytes(buffer.AsSpan(0, count)));
        }

        void Put(ReadOnlySpan<byte> bytes)
        {
            checksum = Adler32.Update(checksum, bytes);
            stream.Write(bytes);
        }

        void Array<T>(T[] items)
            where T : unmanaged
        {
            Put(BitConverter.GetBytes(items.Length));
            Put(MemoryMarshal.AsBytes(items.AsSpan()));
        }

        void Grid(SpatialGrid grid)
        {
            Array(grid.CellSizes);
            Array(grid.Reach);
            Array(grid.Keys);
            Array(grid.Starts);
            Array(grid.Items);
        }
    }

    private static WorldIndex? Read(SafeFileHandle handle, IReadOnlyList<string> archivePaths, bool loadInstances)
    {
        long length = RandomAccess.GetLength(handle);
        using var stream = new FileStream(new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false), FileAccess.Read, 1 << 20);
        uint checksum = Adler32.Seed;
        byte[] word = new byte[8];

        byte[] magic = new byte[Magic.Length];
        stream.ReadExactly(magic);
        checksum = Adler32.Update(checksum, magic);
        if (!magic.AsSpan().SequenceEqual(Magic))
        {
            return null;
        }

        // The header is short; read it through a reader that also feeds the checksum.
        using var reader = new BinaryReader(new ChecksumStream(stream, c => checksum = Adler32.Update(checksum, c)), Encoding.UTF8, leaveOpen: true);
        if (reader.ReadInt32() != FormatVersion || reader.ReadInt32() != WorldIndexBuilder.Version)
        {
            return null;
        }

        foreach (int size in RecordSizes())
        {
            if (reader.ReadInt32() != size)
            {
                return null;
            }
        }

        int archiveCount = reader.ReadInt32();
        if (archiveCount != archivePaths.Count || archiveCount > 4096)
        {
            return null;
        }

        var wanted = new HashSet<string>(archivePaths.Select(Path.GetFullPath), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var archives = new List<WorldArchive>(archiveCount);
        for (int i = 0; i < archiveCount; i++)
        {
            string path = reader.ReadString();
            var stamp = new FileStamp(reader.ReadInt64(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc));
            if (!wanted.Contains(path) || !File.Exists(path) || FileStamp.Of(path) != stamp)
            {
                return null;
            }

            archives.Add(new WorldArchive(path, stamp));
        }

        int statCount = reader.ReadInt32();
        if (statCount is < 0 or > 100_000)
        {
            throw new InvalidDataException("The world cache's stats are out of range.");
        }

        var stats = new List<WorldStat>(statCount);
        for (int i = 0; i < statCount; i++)
        {
            stats.Add(new WorldStat(reader.ReadString(), reader.ReadDouble(), reader.ReadString()));
        }

        int nameCount = reader.ReadInt32();
        if (nameCount is < 0 or > 10_000_000)
        {
            throw new InvalidDataException("The world cache's names are out of range.");
        }

        string[] names = new string[nameCount];
        for (int i = 0; i < nameCount; i++)
        {
            names[i] = reader.ReadString();
        }

        var data = new WorldData
        {
            Archives = archives,
            Stats = stats,
            Names = names,
            MapFiles = ReadArray<MapFile>(),
            Entities = ReadArray<WorldEntity>(),
            Batches = ReadArray<PropBatch>(),
            Grass = ReadArray<GrassBatch>(),
            Archetypes = ReadArray<ArchetypeDef>(),
            Interiors = ReadArray<InteriorDef>(),
            InteriorEntities = ReadArray<WorldEntity>(),
            InteriorEntitySets = ReadArray<InteriorEntitySet>(),
            InteriorPlacements = ReadArray<InteriorPlacement>(),
            Drawables = ReadArray<DrawableRef>(),
            EntityGrid = ReadGrid(),
            BatchGrid = ReadGrid(),
        };
        stream.ReadExactly(word);
        checksum = Adler32.Update(checksum, word);
        data.InstanceCount = BitConverter.ToInt64(word);

        stream.ReadExactly(word.AsSpan(0, 4));
        if (BitConverter.ToUInt32(word) != checksum)
        {
            throw new InvalidDataException("The world cache's checksum does not match.");
        }

        long instanceOffset = stream.Position + ((InstanceAlignment - (stream.Position % InstanceAlignment)) % InstanceAlignment);
        if (data.InstanceCount < 0 || instanceOffset + (data.InstanceCount * Unsafe.SizeOf<PropInstance>()) != length)
        {
            throw new InvalidDataException("The world cache's length does not match its instance count.");
        }

        Validate(data);
        PropInstance[]? instances = null;
        if (loadInstances)
        {
            instances = new PropInstance[data.InstanceCount];
            stream.Position = instanceOffset;
            stream.ReadExactly(MemoryMarshal.AsBytes(instances.AsSpan()));
            return new WorldIndex(data, instances, null, 0);
        }

        return new WorldIndex(data, null, handle, instanceOffset);

        T[] ReadArray<T>()
            where T : unmanaged
        {
            stream.ReadExactly(word.AsSpan(0, 4));
            checksum = Adler32.Update(checksum, word.AsSpan(0, 4));
            int count = BitConverter.ToInt32(word);
            if (count < 0 || (long)count * Unsafe.SizeOf<T>() > length - stream.Position)
            {
                throw new InvalidDataException("A world cache section is out of range.");
            }

            var items = new T[count];
            Span<byte> bytes = MemoryMarshal.AsBytes(items.AsSpan());
            stream.ReadExactly(bytes);
            checksum = Adler32.Update(checksum, bytes);
            return items;
        }

        SpatialGrid ReadGrid()
        {
            float[] sizes = ReadArray<float>();
            float[] reach = ReadArray<float>();
            long[] keys = ReadArray<long>();
            int[] starts = ReadArray<int>();
            int[] items = ReadArray<int>();
            if (reach.Length != sizes.Length || starts.Length != keys.Length + 1)
            {
                throw new InvalidDataException("A world cache grid is out of shape.");
            }

            return new SpatialGrid(sizes, reach, keys, starts, items);
        }
    }

    /// <summary>Index fields that point into other arrays must point inside them, so a damaged file cannot crash a query.</summary>
    private static void Validate(WorldData data)
    {
        int entities = data.Entities.Length;
        foreach (ref readonly WorldEntity e in data.Entities.AsSpan())
        {
            if (e.Parent < -1 || e.Parent >= entities || e.Archetype < -1 || e.Archetype >= data.Archetypes.Length || e.ParentInstance < -1 || e.ParentInstance >= data.InstanceCount)
            {
                throw new InvalidDataException("A cached entity points outside the world.");
            }
        }

        foreach (ref readonly ArchetypeDef a in data.Archetypes.AsSpan())
        {
            if (a.Drawable >= data.Drawables.Length)
            {
                throw new InvalidDataException("A cached archetype points outside the models.");
            }
        }

        foreach (ref readonly PropBatch b in data.Batches.AsSpan())
        {
            if (b.FirstInstance < 0 || b.InstanceCount < 0 || (long)b.FirstInstance + b.InstanceCount > data.InstanceCount)
            {
                throw new InvalidDataException("A cached batch points outside the instances.");
            }
        }

        foreach (SpatialGrid grid in (ReadOnlySpan<SpatialGrid>)[data.EntityGrid, data.BatchGrid])
        {
            int limit = ReferenceEquals(grid, data.EntityGrid) ? entities : data.Batches.Length;
            if (grid.Items.Any(i => i < 0 || i >= limit) || grid.Starts.Any(s => s < 0 || s > grid.Items.Length))
            {
                throw new InvalidDataException("A cached grid points outside the world.");
            }
        }
    }

    private static int[] RecordSizes() =>
    [
        Unsafe.SizeOf<MapFile>(), Unsafe.SizeOf<WorldEntity>(), Unsafe.SizeOf<PropBatch>(), Unsafe.SizeOf<PropInstance>(),
        Unsafe.SizeOf<GrassBatch>(), Unsafe.SizeOf<ArchetypeDef>(), Unsafe.SizeOf<InteriorDef>(), Unsafe.SizeOf<InteriorEntitySet>(),
        Unsafe.SizeOf<InteriorPlacement>(), Unsafe.SizeOf<DrawableRef>(),
    ];

    private string[] Files()
    {
        try
        {
            return System.IO.Directory.Exists(Directory) ? System.IO.Directory.GetFiles(Directory, "*" + Extension) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Passes reads through and shows each piece read to a callback.</summary>
    private sealed class ChecksumStream(Stream inner, Action<ReadOnlySpan<byte>> seen) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            seen(buffer[..read]);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
