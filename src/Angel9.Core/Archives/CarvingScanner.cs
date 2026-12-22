using System.Collections.Immutable;
using Angel9.Core.Compression;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>
/// The layout assumptions behind carving. The defaults are what other tools report for
/// RPF9 and have not been checked against real files; see docs/format-notes.md.
/// </summary>
public sealed record CarveOptions
{
    public static CarveOptions Default { get; } = new();

    /// <summary>Streams start on a multiple of this many bytes.</summary>
    public int Alignment { get; init; } = 16;

    /// <summary>
    /// A file is split into streams that each decode to exactly this many bytes, except
    /// the last. Consecutive streams are joined into one entry on that basis.
    /// </summary>
    public int ChunkSize { get; init; } = 64 * 1024;

    /// <summary>Streams decoding to more than this are ignored. At most 1 GiB.</summary>
    public long MaxStreamDecodedSize { get; init; } = MaxSupportedStreamSize;

    internal const long MaxSupportedStreamSize = 1L << 30;
}

/// <summary>What a scan is doing: walking the file for streams, then (with a namer) naming what it found.</summary>
public enum CarveStage
{
    Scanning,
    Naming,
}

/// <summary>
/// How far a scan has got. While <see cref="Stage"/> is <see cref="CarveStage.Scanning"/>,
/// <see cref="Position"/> of <see cref="Length"/> bytes are walked; while naming, <see cref="Done"/>
/// of <see cref="Total"/> entries are named.
/// </summary>
public readonly record struct CarveProgress(long Position, long Length, int EntryCount, CarveStage Stage = CarveStage.Scanning, int Done = 0, int Total = 0)
{
    /// <summary>How far the current stage is, 0 to 1.</summary>
    public double Fraction => Stage == CarveStage.Naming
        ? (Total == 0 ? 1 : (double)Done / Total)
        : (Length == 0 ? 1 : (double)Position / Length);

    /// <summary>"Scanning 45%, 210,000 found" or "Naming 12,000 of 54,000 entries", for consoles and status bars.</summary>
    public override string ToString() => Stage == CarveStage.Naming
        ? $"Naming {Done:N0} of {Total:N0} entries"
        : $"Scanning {Fraction * 100:0}%, {EntryCount:N0} found";
}

/// <summary>
/// Builds an index without reading the archive's own table of contents: it walks the file
/// looking for zlib streams that decode cleanly and pass their checksum. This is the
/// fallback that works on any archive. Memory use does not depend on the archive size.
/// </summary>
public static class CarvingScanner
{
    /// <summary>
    /// Bump whenever a change to scanning or to <see cref="FileSignature"/> would give a
    /// different index for the same file, so cached indexes are rebuilt.
    /// </summary>
    public const int Version = 4;

    private const long ReportInterval = 8L << 20;

    /// <summary>The name given to an entry found at <paramref name="offset"/>, since its real name is unknown.</summary>
    public static string DefaultName(long offset, FileKind kind) => $"{offset:X10}{kind.Extension()}";

    /// <summary>
    /// Scans the whole source. Cancelling does not throw: the entries found so far are
    /// returned with <see cref="ArchiveIndex.IsComplete"/> set to false.
    /// </summary>
    /// <param name="namer">Suggests a readable label for each entry from its decoded start; null for none.</param>
    public static ArchiveIndex Scan(
        IByteSource source,
        CarveOptions? options = null,
        IProgress<CarveProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IEntryNamer? namer = null)
    {
        options ??= CarveOptions.Default;
        int alignment = options.Alignment;
        ArgumentOutOfRangeException.ThrowIfLessThan(alignment, 1);
        long streamLimit = Math.Min(options.MaxStreamDecodedSize, CarveOptions.MaxSupportedStreamSize);

        var reader = new ByteReader(source);
        var inflater = new ZlibInflater();
        var entries = new List<ArchiveEntry>();

        // The run of chunks being collected into the next entry, and the start of its decoded data.
        int headCapacity = Math.Max(FileSignature.HeadLength, namer?.HeadLength ?? 0);
        var run = new List<EntryChunk>();
        byte[] runHead = new byte[headCapacity];
        int runHeadLength = 0;
        long joinOffset = -1; // where the next chunk must start to belong to the run

        byte[] head = new byte[headCapacity];
        int headLength = 0;
        InflateSink captureHead = data =>
        {
            int count = Math.Min(data.Length, head.Length - headLength);
            data[..count].CopyTo(head.AsSpan(headLength));
            headLength += count;
        };

        long length = source.Length;
        long position = 0;
        long nextReport = 0;
        bool complete = true;

        while (position < length)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                complete = false;
                break;
            }

            if (position >= nextReport)
            {
                progress?.Report(new CarveProgress(position, length, entries.Count));
                nextReport = position + ReportInterval;
            }

            reader.Seek(position);
            ReadOnlySpan<byte> window = reader.Peek(2);
            if (window.Length < 2)
            {
                break;
            }

            int index = 0;
            bool found = false;
            bool media = false;
            for (; index + 2 <= window.Length; index += alignment)
            {
                byte first = window[index];
                if (first == 0x78 && Zlib.IsValidHeader(0x78, window[index + 1]))
                {
                    found = true;
                    break;
                }

                // "KB2…" (Bink 2) or "ADAT" (AWC): audio and video stored as they are.
                if ((first == (byte)'K' && window[index + 1] == (byte)'B') || (first == (byte)'A' && window[index + 1] == (byte)'D'))
                {
                    media = true;
                    break;
                }
            }

            position += index;
            if (media)
            {
                if (StoredMedia.TryMeasure(source, position, out FileKind mediaKind, out long mediaLength))
                {
                    FinishRun();
                    AddStored(position, mediaLength, mediaKind);
                    position = AlignUp(position + mediaLength, alignment);
                    joinOffset = -1;
                }
                else
                {
                    position += alignment;
                }

                continue;
            }

            if (!found)
            {
                continue;
            }

            // Only an entry's first stream needs its start kept; the rest are just validated.
            bool continuation = position == joinOffset;
            reader.Seek(position);
            headLength = 0;
            InflateResult result = inflater.Inflate(reader, continuation ? null : captureHead, streamLimit);
            if (!result.IsOk)
            {
                position += alignment;
                continue;
            }

            if (!continuation)
            {
                FinishRun();
                (head, runHead) = (runHead, head);
                runHeadLength = headLength;
            }

            run.Add(new EntryChunk(position, (int)result.StoredSize, (int)result.DecodedSize));

            long end = position + result.StoredSize;
            position = AlignUp(end, alignment);

            // The reader sits at the end of the stream, so the padding is next.
            bool continues = result.DecodedSize == options.ChunkSize && IsZero(reader.Peek((int)(position - end)), (int)(position - end));
            joinOffset = continues ? position : -1;
        }

        FinishRun();

        // A resource's blocks are separate streams; list each resource once.
        var scanned = new ArchiveIndex(ResourceFolding.Fold(entries), IndexSource.Carved, complete);
        if (namer is not null && complete)
        {
            scanned = Refine(source, scanned, namer, progress, length, cancellationToken);
        }

        if (scanned.IsComplete)
        {
            progress?.Report(namer is null
                ? new CarveProgress(length, length, entries.Count)
                : new CarveProgress(length, length, entries.Count, CarveStage.Naming, scanned.Entries.Count, scanned.Entries.Count));
        }

        return scanned;

        void FinishRun()
        {
            if (run.Count == 0)
            {
                return;
            }

            ReadOnlySpan<byte> start = runHead.AsSpan(0, runHeadLength);
            FileKind kind = FileSignature.Detect(start);
            EntryHint hint = namer?.Describe(start, kind) ?? default;
            entries.Add(new ArchiveEntry(DefaultName(run[0].Offset, kind), kind, [.. run], hint.Label, hint.Content));
            run.Clear();
        }

        // Stored media in pieces of at most StoredPieceSize, so any part can be viewed without reading it all.
        void AddStored(long offset, long size, FileKind kind)
        {
            var pieces = ImmutableArray.CreateBuilder<EntryChunk>((int)((size + StoredPieceSize - 1) / StoredPieceSize));
            for (long at = 0; at < size; at += StoredPieceSize)
            {
                int piece = (int)Math.Min(StoredPieceSize, size - at);
                pieces.Add(new EntryChunk(offset + at, piece, piece, Stored: true));
            }

            entries.Add(new ArchiveEntry(DefaultName(offset, kind), kind, pieces.MoveToImmutable(), null, ContentKind.Other));
        }
    }

    /// <summary>Stored entries are split into chunks of this size.</summary>
    public const int StoredPieceSize = 16 << 20;

    /// <summary>Lets the namer look again at entries it could not settle from their start, using every core but one.</summary>
    /// <summary>Entries named between two progress reports of the naming stage.</summary>
    private const int NamingReportEvery = 512;

    private static ArchiveIndex Refine(IByteSource source, ArchiveIndex index, IEntryNamer namer, IProgress<CarveProgress>? progress, long length, CancellationToken cancellationToken)
    {
        IReadOnlyList<ArchiveEntry> entries = index.Entries;
        var refined = new ArchiveEntry[entries.Count];
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
        };
        int done = 0;
        progress?.Report(new CarveProgress(length, length, entries.Count, CarveStage.Naming, 0, entries.Count));
        try
        {
            Parallel.For(0, entries.Count, options, i =>
            {
                ArchiveEntry entry = entries[i];
                refined[i] = namer.Refine(source, index, entry, cancellationToken) is { } hint
                    ? new ArchiveEntry(entry.Name, entry.Kind, entry.Chunks, hint.Label, hint.Content)
                    : entry;
                int now = Interlocked.Increment(ref done);
                if (now % NamingReportEvery == 0)
                {
                    progress?.Report(new CarveProgress(length, length, entries.Count, CarveStage.Naming, now, entries.Count));
                }
            });
        }
        catch (OperationCanceledException)
        {
            return index with { IsComplete = false };
        }

        return index with { Entries = refined };
    }

    private static long AlignUp(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private static bool IsZero(ReadOnlySpan<byte> data, int count) =>
        data[..Math.Min(count, data.Length)].IndexOfAnyExcept((byte)0) < 0;
}
