using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Resources;

/// <summary>
/// Puts resources back together by the rules <see cref="ResourceAssembler"/> describes, reusing
/// its buffers from one resource to the next: for passes over many thousands of resources.
/// What <see cref="Read"/> returns stays valid only until the next call. Not thread-safe; use
/// one per thread.
/// </summary>
public sealed class ResourceReader(IByteSource archive)
{
    private const long MaxPartBytes = 256L << 20;

    private readonly EntryDecoder _decoder = new(archive, readBufferSize: 64 * 1024);
    private readonly List<string> _notes = [];
    private byte[] _system = new byte[64 * 1024];
    private byte[] _graphics = [];
    private int _systemLength;
    private int _graphicsLength;

    // The zlib stream the system part stopped short of (entry and chunk in the index), or −1.
    private int _stoppedEntry = -1;
    private int _stoppedChunk;
    private EntryChunk _lastSystemBlock;

    // The notes saying a part stopped short, which a fallback that fills the part replaces.
    private string? _systemShortfall;
    private string? _graphicsShortfall;

    public IByteSource Archive { get; } = archive;

    /// <summary>The system blocks the last resource's page map counts.</summary>
    public int SystemBlocks { get; private set; }

    /// <summary>The graphics blocks the last resource's page map counts.</summary>
    public int GraphicsBlocks { get; private set; }

    /// <summary>The graphics blocks of the last resource that were found as zlib streams.</summary>
    public int GraphicsBlocksFound { get; private set; }

    /// <summary>
    /// Where the last resource's graphics part would start if it were stored without compression:
    /// the end of its last system block, rounded up to 16 bytes. -1 when the system part was not whole.
    /// </summary>
    public long GraphicsStart { get; private set; } = -1;

    /// <summary>Decodes only the first block of an entry, into a buffer valid until the next call.</summary>
    /// <exception cref="InvalidDataException">The archive no longer matches the index.</exception>
    public ReadOnlySpan<byte> ReadFirstBlock(ArchiveEntry root) => _decoder.DecodeChunk(root.Chunks[0]);

    /// <summary>Decodes the resource whose system part starts with <paramref name="root"/>.</summary>
    /// <param name="index">The archive's index, in offset order, which <paramref name="root"/> belongs to.</param>
    /// <param name="includeGraphics">False to stop after the system part, when only the structures are needed.</param>
    /// <exception cref="InvalidDataException">The data does not fit the reported layout.</exception>
    public ResourceData Read(ArchiveIndex index, ArchiveEntry root, bool includeGraphics = true, CancellationToken cancellationToken = default)
    {
        _notes.Clear();
        _systemLength = _graphicsLength = 0;
        SystemBlocks = GraphicsBlocks = GraphicsBlocksFound = 0;
        GraphicsStart = -1;
        _stoppedEntry = -1;
        _systemShortfall = _graphicsShortfall = null;
        bool inSystem = true;

        IReadOnlyList<ArchiveEntry> entries = index.Entries;
        int entry = FindEntry(entries, root);
        int chunk = -1;
        EntryChunk? previous = null;

        // The page map can lie past the first block; read system blocks until it is covered.
        int systemBlocks = 0;
        int systemCount = -1;
        while (systemCount < 0 || systemBlocks < systemCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Next(out EntryChunk block, $"The system part ends after {systemBlocks} blocks"))
            {
                break;
            }

            Append(ref _system, ref _systemLength, _decoder.DecodeChunk(block), "The system part is too large.");
            systemBlocks++;
            if (systemBlocks == 1)
            {
                CheckRoot();
            }

            if (systemCount < 0 && TryReadPageMap(out int sys, out int gfx))
            {
                if (sys is < 1 or > ResourceAssembler.MaxSystemBlocks || gfx is < 0 or > ResourceAssembler.MaxGraphicsBlocks)
                {
                    throw new InvalidDataException($"The page map asks for {sys} system and {gfx} graphics blocks, which is out of range.");
                }

                systemCount = sys;
                GraphicsBlocks = gfx;
            }

            if (systemCount < 0 && systemBlocks >= ResourceAssembler.MaxSystemBlocks)
            {
                throw new InvalidDataException("The page map is not inside the system part.");
            }
        }

        if (systemCount < 0)
        {
            throw new InvalidDataException("The resource ended before its page map.");
        }

        SystemBlocks = systemCount;
        inSystem = false;
        _lastSystemBlock = previous ?? default;
        if (systemBlocks == systemCount && previous is { } lastSystem)
        {
            GraphicsStart = (lastSystem.Offset + lastSystem.StoredSize + 15) & ~15L;
        }

        int graphicsBlocks = 0;
        while (includeGraphics && graphicsBlocks < GraphicsBlocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Next(out EntryChunk block, $"Only {graphicsBlocks} of {GraphicsBlocks} graphics blocks follow as zlib streams"))
            {
                break;
            }

            Append(ref _graphics, ref _graphicsLength, _decoder.DecodeChunk(block), "The graphics part is too large.");
            graphicsBlocks++;
        }

        GraphicsBlocksFound = graphicsBlocks;

        // A part can spill into more streams than the page map counts: seen in real files after
        // a block of exactly 32 MiB or 8 MiB, with the textures in the extra stream. The scan
        // folds those streams into the resource's entry, so the entry's own blocks are read to the end.
        if (includeGraphics || GraphicsBlocks == 0)
        {
            bool toGraphics = GraphicsBlocks > 0;
            for (int i = systemBlocks + graphicsBlocks; i < root.Chunks.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (toGraphics)
                {
                    Append(ref _graphics, ref _graphicsLength, _decoder.DecodeChunk(root.Chunks[i]), "A part is too large.");
                }
                else
                {
                    Append(ref _system, ref _systemLength, _decoder.DecodeChunk(root.Chunks[i]), "A part is too large.");
                }
            }
        }

        return Result();

        void Shortfall(string note)
        {
            _notes.Add(note);
            if (inSystem)
            {
                _systemShortfall ??= note;
            }
            else
            {
                _graphicsShortfall ??= note;
            }
        }

        // Takes the next block if it follows closely; otherwise notes why the part stops early.
        bool Next(out EntryChunk block, string shortfall)
        {
            block = default;
            if (!MoveNext())
            {
                Shortfall($"{shortfall}: the archive has no more zlib streams.");
                return false;
            }

            EntryChunk candidate = entry < 0 ? root.Chunks[chunk] : entries[entry].Chunks[chunk];
            if (previous is { } last)
            {
                long gap = candidate.Offset - (last.Offset + last.StoredSize);
                if (gap > ResourceAssembler.MaxBlockGap)
                {
                    if (inSystem && entry >= 0)
                    {
                        (_stoppedEntry, _stoppedChunk) = (entry, chunk);
                    }

                    Shortfall($"{shortfall}; the next zlib stream is {gap:N0} bytes later. "
                        + "The missing blocks may be stored uncompressed, which carving does not find.");
                    return false;
                }
            }

            previous = candidate;
            block = candidate;
            return true;
        }

        // Steps through the chunks of the root and every entry after it, in archive order; or only
        // the root's own chunks when it is not found by offset (the index may not be sorted).
        bool MoveNext()
        {
            if (entry < 0)
            {
                return ++chunk < root.Chunks.Length;
            }

            chunk++;
            while (entry < entries.Count && chunk >= entries[entry].Chunks.Length)
            {
                entry++;
                chunk = 0;
            }

            return entry < entries.Count;
        }
    }

    /// <summary>
    /// For a resource whose system part came up short at a gap: takes the bytes up to the next zlib
    /// stream as the missing system block, stored as it is (real metadata resources do this: the
    /// page map counts two system blocks and only the first is a zlib stream). Any padding after
    /// the block comes along; nothing points into it. Call right after <see cref="Read"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The system part did not stop at a gap, or the gap is implausibly large.</exception>
    public ResourceData ReadStoredSystemBlock(ArchiveIndex index, int maxLength = 8 << 20)
    {
        if (_stoppedEntry < 0 || _lastSystemBlock.StoredSize == 0 || SystemBlocks < 2)
        {
            throw new InvalidDataException("The system part did not stop at a gap.");
        }

        long start = (_lastSystemBlock.Offset + _lastSystemBlock.StoredSize + 15) & ~15L;
        long length = index.Entries[_stoppedEntry].Chunks[_stoppedChunk].Offset - start;
        if (length <= 0 || length > maxLength)
        {
            throw new InvalidDataException($"A {length:N0}-byte gap is not taken for a stored system block.");
        }

        if (_systemLength + length > _system.Length)
        {
            Array.Resize(ref _system, (int)Math.Max(_systemLength + length, _system.Length * 2L));
        }

        if (Archive.Read(start, _system.AsSpan(_systemLength, (int)length)) < length)
        {
            throw new InvalidDataException("The archive ends inside the stored system block.");
        }

        _systemLength += (int)length;
        Replace(ref _systemShortfall, $"A system block is stored uncompressed; {length:N0} bytes were read at 0x{start:X}.");
        return Result();
    }

    /// <summary>
    /// For a resource whose system part came up short because a later system block is stored as
    /// it is (not a zlib stream, so carving skipped it): takes the zlib streams after that gap as
    /// the graphics part. On the full install every such map resource was laid out this way: the
    /// stream after the gap never started another resource, and its prop instances fell inside
    /// their batches' boxes as often as anywhere else. Call right after <see cref="Read"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The system part did not stop at a gap, there is no graphics part, or what follows is another resource.</exception>
    public ResourceData ReadGraphicsAfterGap(ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        if (_stoppedEntry < 0 || GraphicsBlocks == 0)
        {
            throw new InvalidDataException("The system part did not stop at a gap before a graphics part.");
        }

        IReadOnlyList<ArchiveEntry> entries = index.Entries;
        int entry = _stoppedEntry, chunk = _stoppedChunk, found = 0;
        EntryChunk? previous = null;
        _graphicsLength = 0;
        while (found < GraphicsBlocks && entry < entries.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EntryChunk block = entries[entry].Chunks[chunk];
            if (previous is { } last && block.Offset - (last.Offset + last.StoredSize) > ResourceAssembler.MaxBlockGap)
            {
                break;
            }

            ReadOnlySpan<byte> data = _decoder.DecodeChunk(block);
            if (found == 0 && data.Length >= 16 && BitConverter.ToUInt64(data) == 0 && ResourceData.IsSystemPointer(BitConverter.ToUInt64(data[8..])))
            {
                throw new InvalidDataException("The zlib stream after the system part starts another resource, so no graphics part was found.");
            }

            Append(ref _graphics, ref _graphicsLength, data, "The graphics part is too large.");
            found++;
            previous = block;
            if (++chunk >= entries[entry].Chunks.Length)
            {
                entry++;
                chunk = 0;
            }
        }

        GraphicsBlocksFound = found;
        Replace(ref _graphicsShortfall, $"The graphics part was taken from the {found} zlib stream(s) after the uncompressed system block.");
        return Result();
    }

    /// <summary>
    /// Takes the graphics part as <paramref name="length"/> bytes stored as they are, from
    /// <see cref="GraphicsStart"/> on. Real metadata resources store a small graphics part this
    /// way (no zlib stream follows the system part), which carving cannot find.
    /// Call right after <see cref="Read"/>; the result replaces the graphics part.
    /// </summary>
    /// <exception cref="InvalidDataException">The system part was not whole, or the archive ends first.</exception>
    public ResourceData ReadStoredGraphics(int length)
    {
        if (GraphicsStart < 0)
        {
            throw new InvalidDataException("The system part is not whole, so where the graphics part starts is not known.");
        }

        if (length < 0 || length > MaxPartBytes)
        {
            throw new InvalidDataException($"A {length:N0}-byte graphics part is out of range.");
        }

        if (_graphics.Length < length)
        {
            _graphics = new byte[Math.Max(length, _graphics.Length * 2)];
        }

        int read = Archive.Read(GraphicsStart, _graphics.AsSpan(0, length));
        if (read < length)
        {
            throw new InvalidDataException($"The archive ends {length - read:N0} bytes before the stored graphics part does.");
        }

        _graphicsLength = length;
        Replace(ref _graphicsShortfall, $"The graphics part is stored without compression ({length:N0} bytes read at 0x{GraphicsStart:X}).");
        return Result();
    }

    /// <summary>Puts <paramref name="note"/> where the shortfall note it answers was, or at the end.</summary>
    private void Replace(ref string? shortfall, string note)
    {
        int at = shortfall is null ? -1 : _notes.IndexOf(shortfall);
        if (at >= 0)
        {
            _notes[at] = note;
        }
        else
        {
            _notes.Add(note);
        }

        shortfall = null;
    }

    private ResourceData Result() =>
        new(_system.AsMemory(0, _systemLength), _graphics.AsMemory(0, _graphicsLength), _notes.Count == 0 ? [] : [.. _notes]);

    private static void Append(ref byte[] buffer, ref int length, ReadOnlySpan<byte> data, string tooLarge)
    {
        if ((long)length + data.Length > MaxPartBytes)
        {
            throw new InvalidDataException(tooLarge);
        }

        if (length + data.Length > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(length + data.Length, buffer.Length * 2));
        }

        data.CopyTo(buffer.AsSpan(length));
        length += data.Length;
    }

    /// <summary>The root's position in the index by offset, or -1.</summary>
    private static int FindEntry(IReadOnlyList<ArchiveEntry> entries, ArchiveEntry root)
    {
        int low = 0, high = entries.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            long offset = entries[middle].Offset;
            if (offset == root.Offset)
            {
                return middle;
            }

            if (offset < root.Offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    private void CheckRoot()
    {
        if (_systemLength < 16
            || BitConverter.ToUInt64(_system, 0) != 0
            || !ResourceData.IsSystemPointer(BitConverter.ToUInt64(_system, 8)))
        {
            throw new InvalidDataException("This does not start like a resource: no zero word followed by a page map pointer.");
        }
    }

    private bool TryReadPageMap(out int systemBlocks, out int graphicsBlocks)
    {
        long pageMap = (long)(BitConverter.ToUInt64(_system, 8) - ResourceData.SystemBase);
        systemBlocks = graphicsBlocks = 0;
        if (pageMap + 10 > _systemLength)
        {
            return false;
        }

        systemBlocks = _system[pageMap + 8];
        graphicsBlocks = _system[pageMap + 9];
        return true;
    }
}
