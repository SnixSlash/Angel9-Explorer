using System.Buffers.Binary;
using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Export.Jobs;

/// <summary>What a job exports.</summary>
public enum ExportJobKind
{
    /// <summary>Entries of an archive: all of it, or those a filter kept.</summary>
    Archive,

    /// <summary>The parts of one entry: a drawable dictionary's models, a texture dictionary's textures.</summary>
    Dictionary,

    /// <summary>The textures of a <c>.ttpf</c> pool.</summary>
    Pool,

    /// <summary>The models placed in an area of the map, and a list of the placements.</summary>
    MapArea,
}

/// <summary>Where a job stands.</summary>
public enum ExportJobState
{
    /// <summary>Waiting for its turn.</summary>
    Queued,

    Running,

    /// <summary>Stopped by the user; resumes where it was.</summary>
    Paused,

    Done,

    /// <summary>Could not go on, for example because an archive changed; see the error.</summary>
    Failed,

    /// <summary>Stopped for good.</summary>
    Cancelled,
}

/// <summary>A file a job reads, and the stamp that says which version it was planned on.</summary>
public sealed record ExportJobSource(string Path, bool IsPool, long Length, DateTime LastWriteTimeUtc);

/// <summary>
/// One piece of work. <paramref name="Offset"/> is the entry's offset in its archive (for a pool,
/// the texture's index); <paramref name="Part"/> the drawable or texture within the entry, or -1
/// for the whole entry; <paramref name="Path"/> where it goes under the output folder, without
/// extension, or empty to derive it from the entry.
/// </summary>
public readonly record struct ExportJobItem(ushort Source, long Offset, int Part, string Path);

/// <summary>What job.json holds: everything about a job but its items and progress.</summary>
public sealed record ExportJobInfo
{
    public int Version { get; init; } = 1;

    public required string Id { get; init; }

    public required string Title { get; init; }

    public required ExportJobKind Kind { get; init; }

    /// <summary>One line on what is exported, for the Jobs panel.</summary>
    public string Description { get; init; } = string.Empty;

    public required string Output { get; init; }

    public ModelFileFormat Models { get; init; } = ModelFileFormat.Glb;

    public TextureFileFormat Textures { get; init; } = TextureFileFormat.Png;

    public bool Overwrite { get; init; }

    /// <summary>
    /// Where under the output folder models' textures are written once and shared (see
    /// <see cref="SharedTextures"/>); null to put each model's textures inside it.
    /// </summary>
    public string? TexturesFolder { get; init; }

    public required IReadOnlyList<ExportJobSource> Sources { get; init; }

    public int Items { get; init; }

    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    public ExportJobState State { get; init; } = ExportJobState.Queued;

    public DateTime? FinishedUtc { get; init; }

    public string? Error { get; init; }
}

/// <summary>
/// A batch export kept in its own folder under the jobs folder, so it outlives the process:
/// <c>job.json</c> (what and where), <c>items.bin</c> (every item, written once when planned) and
/// <c>done.bin</c> (each finished item's number, appended as it finishes). Resuming skips what
/// <c>done.bin</c> lists. Safe to read from several processes; one process runs it at a time.
/// </summary>
public sealed class ExportJob
{
    private const uint ItemsMagic = 0x494A3941; // "A9JI"
    private const uint FailedBit = 0x80000000;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly Lock _gate = new();
    private ExportJobInfo _info;
    private BitArray? _finished;
    private int _done;
    private int _failed;
    private long _bytes;
    private int _files;

    private ExportJob(string folder, ExportJobInfo info)
    {
        Folder = folder;
        _info = info;
    }

    /// <summary>The folder jobs are kept in: <c>%LOCALAPPDATA%\Angel9\jobs</c>.</summary>
    public static string DefaultRoot => Path.Combine(AppDataFolder.Root, "jobs");

    public string Folder { get; }

    public string Id => _info.Id;

    public ExportJobInfo Info
    {
        get
        {
            lock (_gate)
            {
                return _info;
            }
        }
    }

    public ExportJobState State => Info.State;

    /// <summary>Items finished so far, failed ones included.</summary>
    public int Done => Volatile.Read(ref _done);

    public int Failed => Volatile.Read(ref _failed);

    public int Total => Info.Items;

    /// <summary>Files and bytes written by this process's runs (not counted again after a restart).</summary>
    public (int Files, long Bytes) Written => (Volatile.Read(ref _files), Interlocked.Read(ref _bytes));

    public string FailuresPath => Path.Combine(Folder, "failed.txt");

    private string InfoPath => Path.Combine(Folder, "job.json");

    private string ItemsPath => Path.Combine(Folder, "items.bin");

    private string DonePath => Path.Combine(Folder, "done.bin");

    private string LockPath => Path.Combine(Folder, "lock");

    /// <summary>A new id: the time, then four random characters, so ids sort by age.</summary>
    public static string NewId() => $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    /// <summary>Writes a new job's folder: its record and its items.</summary>
    public static ExportJob Create(string root, ExportJobInfo info, IReadOnlyList<ExportJobItem> items)
    {
        string folder = Path.Combine(root, info.Id);
        Directory.CreateDirectory(folder);
        info = info with { Items = items.Count };
        var job = new ExportJob(folder, info) { _finished = new BitArray(items.Count) };
        WriteItems(job.ItemsPath, items);
        File.WriteAllBytes(job.DonePath, []);
        job.Save();
        return job;
    }

    /// <summary>Reads a job's folder; null if it is not one or is damaged.</summary>
    public static ExportJob? TryLoad(string folder)
    {
        try
        {
            ExportJobInfo? info = JsonSerializer.Deserialize<ExportJobInfo>(File.ReadAllBytes(Path.Combine(folder, "job.json")), Json);
            if (info is null || info.Version != 1)
            {
                return null;
            }

            var job = new ExportJob(folder, info);
            job.ReadDone();
            return job;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Every job under <paramref name="root"/>, oldest first.</summary>
    public static List<ExportJob> LoadAll(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        return [.. Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal).Select(TryLoad).OfType<ExportJob>()];
    }

    /// <summary>Reads the progress again from disk, for a job another process runs.</summary>
    public void Refresh()
    {
        if (TryLoad(Folder) is { } fresh)
        {
            lock (_gate)
            {
                _info = fresh._info;
            }

            ReadDone();
        }
    }

    /// <summary>The items, read from disk.</summary>
    public ExportJobItem[] ReadItems()
    {
        using var stream = new FileStream(ItemsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != ItemsMagic || reader.ReadInt32() != 1)
        {
            throw new InvalidDataException("The job's item list is damaged.");
        }

        int count = reader.ReadInt32();
        var items = new ExportJobItem[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = new ExportJobItem(reader.ReadUInt16(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadString());
        }

        return items;
    }

    /// <summary>True if item <paramref name="index"/> finished (or failed) in an earlier run.</summary>
    public bool IsFinished(int index)
    {
        lock (_gate)
        {
            return _finished is { } finished && index < finished.Length && finished[index];
        }
    }

    /// <summary>Changes the state (and error) and saves the record.</summary>
    public void SetState(ExportJobState state, string? error = null)
    {
        lock (_gate)
        {
            _info = _info with
            {
                State = state,
                Error = error,
                FinishedUtc = state is ExportJobState.Done or ExportJobState.Failed or ExportJobState.Cancelled ? DateTime.UtcNow : null,
            };
        }

        Save();
    }

    /// <summary>Takes the job for this process; null if another process runs it.</summary>
    public IDisposable? TryLock()
    {
        try
        {
            return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>True if a process holds the job's lock.</summary>
    public bool IsLockedElsewhere()
    {
        using IDisposable? held = TryLock();
        return held is null;
    }

    /// <summary>Deletes the job's folder (not what it exported).</summary>
    public void Delete()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>Opens the log finished items are appended to.</summary>
    internal DoneLog OpenDoneLog() => new(this, new FileStream(DonePath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096));

    internal void CountWritten(EntryOutput output)
    {
        Interlocked.Add(ref _files, output.Files);
        Interlocked.Add(ref _bytes, output.Bytes);
    }

    internal void Save()
    {
        ExportJobInfo info = Info;
        string partial = InfoPath + ".partial";
        File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(info, Json));
        File.Move(partial, InfoPath, overwrite: true);
    }

    private void ReadDone()
    {
        int count = Info.Items;
        var finished = new BitArray(count);
        int done = 0, failed = 0;
        if (File.Exists(DonePath))
        {
            using var stream = new FileStream(DonePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            Span<byte> record = stackalloc byte[4];
            // A record cut short by a crash is ignored; that item runs again.
            while (stream.Read(record) == 4)
            {
                uint value = BinaryPrimitives.ReadUInt32LittleEndian(record);
                int index = (int)(value & ~FailedBit);
                if (index < count && !finished[index])
                {
                    finished[index] = true;
                    done++;
                    failed += (value & FailedBit) != 0 ? 1 : 0;
                }
            }
        }

        lock (_gate)
        {
            _finished = finished;
        }

        Volatile.Write(ref _done, done);
        Volatile.Write(ref _failed, failed);
    }

    private static void WriteItems(string path, IReadOnlyList<ExportJobItem> items)
    {
        string partial = path + ".partial";
        using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(ItemsMagic);
            writer.Write(1);
            writer.Write(items.Count);
            foreach (ExportJobItem item in items)
            {
                writer.Write(item.Source);
                writer.Write(item.Offset);
                writer.Write(item.Part);
                writer.Write(item.Path);
            }
        }

        File.Move(partial, path, overwrite: true);
    }

    /// <summary>Appends finished items; flushed at most every half second and when closed.</summary>
    internal sealed class DoneLog(ExportJob job, FileStream stream) : IDisposable
    {
        private readonly byte[] _record = new byte[4];
        private long _lastFlush = Environment.TickCount64;

        public void Add(int index, bool failed)
        {
            lock (job._gate)
            {
                if (job._finished is { } finished && index < finished.Length)
                {
                    if (finished[index])
                    {
                        return;
                    }

                    finished[index] = true;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(_record, (uint)index | (failed ? FailedBit : 0));
                stream.Write(_record);
                long now = Environment.TickCount64;
                if (now - _lastFlush >= 500)
                {
                    stream.Flush();
                    _lastFlush = now;
                }
            }

            Interlocked.Increment(ref job._done);
            if (failed)
            {
                Interlocked.Increment(ref job._failed);
            }
        }

        public void Dispose()
        {
            lock (job._gate)
            {
                stream.Dispose();
            }
        }
    }
}
