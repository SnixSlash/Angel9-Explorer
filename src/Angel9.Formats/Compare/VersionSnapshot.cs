using System.IO.Compression;
using Angel9.Core;
using Angel9.Core.IO;

namespace Angel9.Formats.Compare;

/// <summary>
/// A game version saved to one file: every archive's and pool's entries with their fingerprints,
/// so the install can be compared after it updates and the old files are gone. Layout: "A9SN",
/// version 1, then one deflated block of entries per file, then the table of files, then the
/// table's offset.
/// </summary>
public sealed class VersionSnapshot : IGameVersion
{
    public const string Extension = ".a9snap";
    private const uint Magic = 0x4E533941; // "A9SN"
    private const int FormatVersion = 1;

    private readonly FileStream _stream;
    private readonly List<(VersionFile File, long Offset, long Length, string? Problem)> _table;

    private VersionSnapshot(string path, FileStream stream, string source, DateTime takenUtc, bool deep, List<(VersionFile, long, long, string?)> table)
    {
        Path = path;
        _stream = stream;
        Source = source;
        TakenUtc = takenUtc;
        Deep = deep;
        _table = table;
        Files = [.. table.Select(t => t.Item1)];
    }

    /// <summary>The folder snapshots are kept in by default: <c>%LOCALAPPDATA%\Angel9\snapshots</c>.</summary>
    public static string DefaultFolder => System.IO.Path.Combine(AppDataFolder.Root, "snapshots");

    public string Path { get; }

    /// <summary>The game folder it was taken of.</summary>
    public string Source { get; }

    public DateTime TakenUtc { get; }

    /// <summary>Taken with deep fingerprints; it is compared that way too.</summary>
    public bool Deep { get; }

    public string Name => $"snapshot of {Source} ({TakenUtc.ToLocalTime():yyyy-MM-dd HH:mm})";

    public IReadOnlyList<VersionFile> Files { get; }

    /// <summary>True if the file starts the way a snapshot does.</summary>
    public static bool IsSnapshot(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return stream.Read(head) == 4 && BitConverter.ToUInt32(head) == Magic;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <exception cref="InvalidDataException">Not a snapshot, or a damaged one.</exception>
    public static VersionSnapshot Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (stream.Length < 16 || reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
            {
                throw new InvalidDataException($"{path} is not an Angel9 snapshot.");
            }

            stream.Position = stream.Length - 8;
            long tableAt = reader.ReadInt64();
            if (tableAt < 8 || tableAt >= stream.Length - 8)
            {
                throw new InvalidDataException("The snapshot's table is damaged.");
            }

            stream.Position = tableAt;
            string source = reader.ReadString();
            var taken = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            bool deep = reader.ReadBoolean();
            int count = reader.ReadInt32();
            var table = new List<(VersionFile, long, long, string?)>(count);
            for (int i = 0; i < count; i++)
            {
                var file = new VersionFile(reader.ReadString(), reader.ReadBoolean(), reader.ReadInt64(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc));
                long offset = reader.ReadInt64(), length = reader.ReadInt64();
                string? problem = reader.ReadBoolean() ? reader.ReadString() : null;
                table.Add((file, offset, length, problem));
            }

            return new VersionSnapshot(path, stream, source, taken, deep, table);
        }
        catch (EndOfStreamException)
        {
            stream.Dispose();
            throw new InvalidDataException("The snapshot ends early.");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads every file of <paramref name="version"/> and saves them to <paramref name="path"/>.</summary>
    /// <param name="progress">Files done of all, and what is being read.</param>
    public static void Save(IGameVersion version, string path, FingerprintOptions options, IProgress<CompareProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        string partial = path + ".partial";
        try
        {
            using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                var table = new List<(VersionFile, long, long, string?)>();
                int count = version.Files.Count, done = 0;
                const int AtOnce = 3;
                for (int batch = 0; batch < count; batch += AtOnce)
                {
                    // A few files read at once, then written in order.
                    var read = new VersionFileContents[Math.Min(AtOnce, count - batch)];
                    Parallel.For(0, read.Length, new ParallelOptions { CancellationToken = cancellationToken }, k =>
                    {
                        VersionFile file = version.Files[batch + k];
                        var status = new Progress<string>(s => progress?.Report(new CompareProgress(Volatile.Read(ref done), count, s)));
                        progress?.Report(new CompareProgress(Volatile.Read(ref done), count, $"Reading {file.RelativePath}…"));
                        read[k] = version.Read(file, options, status, cancellationToken);
                        Interlocked.Increment(ref done);
                    });
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int k = 0; k < read.Length; k++)
                    {
                        WriteBlock(writer, stream, table, version.Files[batch + k], read[k]);
                    }
                }

                WriteTable(writer, stream, table, version, options);
            }

            File.Move(partial, path, overwrite: true);
            progress?.Report(new CompareProgress(version.Files.Count, version.Files.Count, null));
        }
        finally
        {
            if (File.Exists(partial))
            {
                File.Delete(partial);
            }
        }
    }

    private static void WriteBlock(BinaryWriter writer, FileStream stream, List<(VersionFile, long, long, string?)> table, VersionFile file, VersionFileContents contents)
    {
        writer.Flush();
        long at = stream.Position;
        using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var block = new BinaryWriter(deflate))
        {
            block.Write(contents.Entries.Count);
            foreach (VersionEntry e in contents.Entries)
            {
                block.Write(e.Label is not null);
                if (e.Label is not null)
                {
                    block.Write(e.Label);
                }

                block.Write((byte)e.Kind);
                block.Write((byte)e.Content);
                block.Write(e.Offset);
                block.Write(e.DecodedSize);
                block.Write(e.StoredSize);
                block.Write(e.Fingerprint);
            }
        }

        table.Add((file, at, stream.Position - at, contents.Problem));
    }

    private static void WriteTable(BinaryWriter writer, FileStream stream, List<(VersionFile, long, long, string?)> table, IGameVersion version, FingerprintOptions options)
    {
        long tableAt = stream.Position;
        writer.Write(version is GameFolderVersion folder ? folder.Folder : version.Name);
        writer.Write(DateTime.UtcNow.Ticks);
        writer.Write(options.Deep);
        writer.Write(table.Count);
        foreach ((VersionFile file, long offset, long length, string? problem) in table)
        {
            writer.Write(file.RelativePath);
            writer.Write(file.IsPool);
            writer.Write(file.Length);
            writer.Write(file.LastWriteTimeUtc.Ticks);
            writer.Write(offset);
            writer.Write(length);
            writer.Write(problem is not null);
            if (problem is not null)
            {
                writer.Write(problem);
            }
        }

        writer.Write(tableAt);
    }

    public VersionFileContents Read(VersionFile file, FingerprintOptions options, IProgress<string>? status, CancellationToken cancellationToken)
    {
        int at = _table.FindIndex(t => t.File == file);
        if (at < 0)
        {
            throw new ArgumentException($"{file.RelativePath} is not in this snapshot.", nameof(file));
        }

        (_, long offset, _, string? problem) = _table[at];
        lock (_stream)
        {
            _stream.Position = offset;
            using var deflate = new DeflateStream(_stream, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new BinaryReader(deflate);
            int count = reader.ReadInt32();
            var entries = new VersionEntry[count];
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? label = reader.ReadBoolean() ? reader.ReadString() : null;
                entries[i] = new VersionEntry(label, (FileKind)reader.ReadByte(), (ContentKind)reader.ReadByte(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadUInt64());
            }

            return new VersionFileContents(entries, problem);
        }
    }

    public void Dispose() => _stream.Dispose();
}
