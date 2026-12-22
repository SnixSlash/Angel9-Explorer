using System.Buffers.Binary;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Scripts;

/// <summary>
/// An archive kept inside another: script.rpf and story000_script.rpf are archives of archives.
/// Only the plain header fields are read; the encrypted table of contents is not.
/// </summary>
/// <param name="Offset">Where its header starts (always on a 4 KiB boundary).</param>
/// <param name="PayloadStart">The end of its header and table of contents, where its files start.</param>
/// <param name="PayloadEnd">Where its files end and its trailer (the encrypted names) starts.</param>
/// <param name="EntryCount">How many files its header says it holds.</param>
/// <param name="Level">The header's u16 at +0x20, which differs between the nested archives (meaning unknown).</param>
public sealed record NestedArchive(long Offset, long PayloadStart, long PayloadEnd, int EntryCount, int Level);

/// <summary>
/// A file of a nested archive that is stored neither as zlib streams nor as known media: the
/// compiled scripts, which the game keeps encrypted. Angel9 shows where they are; it does not decrypt them.
/// </summary>
/// <param name="Offset">The first byte of the stored data.</param>
/// <param name="Length">Up to the last non-zero byte before the next file.</param>
/// <param name="Archive">Index of the nested archive in <see cref="ScriptArchiveLayout.Archives"/>.</param>
public sealed record ProtectedFile(long Offset, long Length, int Archive);

/// <summary>
/// How a script archive is laid out: its nested archives and the protected files among their
/// payloads. Worked out on the full game (2026-12-01; see docs/format-notes.md, Scripts):
/// <list type="bullet">
/// <item>Each archive's header and table of contents come first; its last bytes are a trailer whose
/// length is the header's u32 at +0x0C (the encrypted names). The outer archive's entries are the
/// nested archives, each starting on a 4 KiB boundary with its own header.</item>
/// <item>A nested archive's files follow its table of contents, each on a 4 KiB boundary. Files stored
/// as zlib start on the boundary; the protected ones start there too, or 16 zero bytes after it.</item>
/// <item>A file ends where zero padding reaches the next 4 KiB boundary.</item>
/// </list>
/// </summary>
public sealed class ScriptArchiveLayout
{
    private const int Page = 4096;

    private ScriptArchiveLayout(IReadOnlyList<NestedArchive> archives, IReadOnlyList<ProtectedFile> files)
    {
        Archives = archives;
        ProtectedFiles = files;
    }

    /// <summary>No nested archives and no protected files.</summary>
    public static ScriptArchiveLayout None { get; } = new([], []);

    public IReadOnlyList<NestedArchive> Archives { get; }

    public IReadOnlyList<ProtectedFile> ProtectedFiles { get; }

    /// <summary>
    /// Reads an archive's layout. An archive without nested archives has none, and no protected files.
    /// </summary>
    /// <param name="index">The scan's entries: files stored as zlib, which are not protected.</param>
    public static ScriptArchiveLayout Read(IByteSource source, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        Span<byte> header = stackalloc byte[0x30];
        if (source.Read(0, header) < header.Length || !Rpf9Header.HasMagic(header))
        {
            return None;
        }

        long fileEnd = source.Length;
        long outerTrailer = BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..]);
        long outerEnd = outerTrailer < fileEnd ? fileEnd - outerTrailer : fileEnd;
        long outerStart = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);

        // Nested headers sit on 4 KiB boundaries after the outer table of contents.
        var headers = new List<(long Offset, uint TocEnd, uint Trailer, int Entries, int Level)>();
        for (long at = AlignUp(Math.Max(outerStart, 1), Page); at + header.Length <= outerEnd; at += Page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Read(at, header) < header.Length || !Rpf9Header.HasMagic(header))
            {
                continue;
            }

            uint tocEnd = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            uint trailer = BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..]);
            int entries = BinaryPrimitives.ReadInt32LittleEndian(header[0x24..]);
            int level = BinaryPrimitives.ReadUInt16LittleEndian(header[0x20..]);
            if (tocEnd < 0x40 || at + tocEnd > outerEnd || entries <= 0 || entries > 1_000_000)
            {
                continue;
            }

            headers.Add((at, tocEnd, trailer, entries, level));
            at = AlignUp(at + tocEnd, Page) - Page; // skip the table of contents
        }

        var starts = index.Entries.Select(e => (e.Offset, End: e.Offset + e.StoredSize)).OrderBy(e => e.Offset).ToArray();
        var archives = new List<NestedArchive>();
        var files = new List<ProtectedFile>();
        var reader = new PageReader(source);
        for (int i = 0; i < headers.Count; i++)
        {
            (long offset, uint tocEnd, uint trailer, int entries, int level) = headers[i];
            long end = i + 1 < headers.Count ? headers[i + 1].Offset : outerEnd;
            long lastData = reader.LastNonZero(offset + tocEnd, end) + 1;
            long payloadEnd = trailer > 0 && lastData - trailer >= offset + tocEnd ? lastData - trailer : lastData;
            var archive = new NestedArchive(offset, offset + tocEnd, payloadEnd, entries, level);
            archives.Add(archive);
            FindProtected(reader, archive, archives.Count - 1, starts, files, cancellationToken);
        }

        return new ScriptArchiveLayout(archives, files);
    }

    private static void FindProtected(PageReader reader, NestedArchive archive, int number, (long Offset, long End)[] entries, List<ProtectedFile> files, CancellationToken cancellationToken)
    {
        long position = archive.PayloadStart;
        while (position < archive.PayloadEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            position = reader.NextNonZero(position, archive.PayloadEnd);
            if (position < 0)
            {
                return;
            }

            if (Covering(entries, position) is { } covered)
            {
                position = Math.Max(position + 1, covered);
                continue;
            }

            // Files start after a boundary that zero padding reaches (or that an all-zero 16-byte
            // prefix follows), with only zeros between the boundary and the first byte: most right on
            // it or 16 bytes after, a few later in the page. Data that runs on into a boundary is the
            // rest of something else, and so is zlib data the scan did not attach to an entry (the
            // rest of a cut chain).
            long pageStart = position / Page * Page;
            if (!reader.IsFileBoundary(pageStart) || reader.NextNonZero(pageStart, position) >= 0 || reader.StartsLikeZlib(position))
            {
                position = AlignUp(position + 1, Page);
                continue;
            }

            // A protected file: up to the next boundary where zero padding ends or begins one, or a scanned entry starts.
            long start = position;
            long boundary = AlignUp(start + 1, Page);
            while (boundary < archive.PayloadEnd && !reader.IsFileBoundary(boundary) && !StartsAt(entries, boundary))
            {
                boundary += Page;
            }

            long stop = Math.Min(boundary, archive.PayloadEnd);
            long last = reader.LastNonZero(start, stop);
            files.Add(new ProtectedFile(start, last + 1 - start, number));
            position = stop;
        }
    }

    /// <summary>The end of the scanned entry that covers a position, or null.</summary>
    private static long? Covering((long Offset, long End)[] entries, long position)
    {
        int lo = 0, hi = entries.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (entries[mid].Offset <= position)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found >= 0 && position < entries[found].End ? entries[found].End : null;
    }

    private static bool StartsAt((long Offset, long End)[] entries, long position) =>
        Array.BinarySearch(entries, (position, long.MaxValue), Comparer<(long Offset, long End)>.Create((a, b) => a.Offset.CompareTo(b.Offset))) >= 0;

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>Reads 4 KiB pages through a small cache, for the byte tests above.</summary>
    private sealed class PageReader(IByteSource source)
    {
        private readonly byte[] _page = new byte[Page];
        private long _pageAt = -1;
        private int _pageLength;

        private ReadOnlySpan<byte> PageAt(long pageStart)
        {
            if (_pageAt != pageStart)
            {
                _pageLength = Math.Max(0, source.Read(pageStart, _page));
                _pageAt = pageStart;
            }

            return _page.AsSpan(0, _pageLength);
        }

        /// <summary>Sixteen zero bytes end at the boundary, or begin at it (a protected file's prefix).</summary>
        public bool IsFileBoundary(long boundary)
        {
            ReadOnlySpan<byte> before = PageAt(boundary - Page);
            if (before.Length == Page && before[^16..].IndexOfAnyExcept((byte)0) < 0)
            {
                return true;
            }

            ReadOnlySpan<byte> after = PageAt(boundary);
            return after.Length >= 16 && after[..16].IndexOfAnyExcept((byte)0) < 0;
        }

        /// <summary>A zlib header: deflate with a window of at most 32 KiB, and a check that divides by 31.</summary>
        public bool StartsLikeZlib(long position)
        {
            long pageStart = position / Page * Page;
            ReadOnlySpan<byte> page = PageAt(pageStart);
            int at = (int)(position - pageStart);
            if (at + 2 > page.Length)
            {
                return false;
            }

            byte cmf = page[at], flg = page[at + 1];
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && ((cmf << 8) | flg) % 31 == 0;
        }

        /// <summary>The first non-zero byte in [from, to), or -1.</summary>
        public long NextNonZero(long from, long to)
        {
            long position = from;
            while (position < to)
            {
                long pageStart = position / Page * Page;
                ReadOnlySpan<byte> page = PageAt(pageStart);
                int begin = (int)(position - pageStart);
                int end = (int)Math.Min(page.Length, to - pageStart);
                if (begin >= end)
                {
                    return -1;
                }

                int found = page[begin..end].IndexOfAnyExcept((byte)0);
                if (found >= 0)
                {
                    return position + found;
                }

                position = pageStart + Page;
            }

            return -1;
        }

        /// <summary>The last non-zero byte in [from, to), or from - 1.</summary>
        public long LastNonZero(long from, long to)
        {
            long position = to;
            while (position > from)
            {
                long pageStart = (position - 1) / Page * Page;
                ReadOnlySpan<byte> page = PageAt(pageStart);
                int begin = (int)Math.Max(0, from - pageStart);
                int end = (int)Math.Min(page.Length, position - pageStart);
                if (end > begin)
                {
                    int found = page[begin..end].LastIndexOfAnyExcept((byte)0);
                    if (found >= 0)
                    {
                        return pageStart + begin + found;
                    }
                }

                position = pageStart;
            }

            return from - 1;
        }
    }
}
