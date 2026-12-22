// The layout of the audio metadata files (header, index, reference table) and of the radio
// objects follows AWC_from_RPF9_Extractor's awc_gamedata.py (MIT, see THIRD-PARTY-NOTICES.md);
// checked on the full game.

using System.Buffers.Binary;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Media;

/// <summary>
/// One audio metadata file: u32 version, u32 data length, u32 magic 0x045A88EA, the objects;
/// then two blocks (u32 length and bytes), the index (u32 count, then a name hash and an offset
/// per object), three u32 arrays, and the reference table (u32 count, then a name hash and a
/// u32 per entry). Objects name each other by their position in the reference table; an
/// object's first byte is its type.
/// </summary>
public sealed class AudioMetaFile
{
    public const uint Magic = 0x045A88EA;

    /// <summary>The "none" reference.</summary>
    public const uint None = 0xFFFF_FFFF;

    private readonly byte[] _data;
    private readonly Dictionary<uint, (int Start, int End)> _objects;
    private readonly uint[] _references;

    private AudioMetaFile(byte[] data, Dictionary<uint, (int, int)> objects, uint[] references)
    {
        _data = data;
        _objects = objects;
        _references = references;
    }

    /// <summary>Name hashes of the objects, in index order.</summary>
    public IEnumerable<uint> Names => _objects.Keys;

    public int Count => _objects.Count;

    public static AudioMetaFile? TryRead(byte[] data)
    {
        try
        {
            if (data.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != Magic)
            {
                return null;
            }

            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            long p = 8L + length;
            for (int i = 0; i < 2; i++)
            {
                p += 4 + U32(data, p);
            }

            long count = U32(data, p);
            p += 4;
            if (p + (8 * count) > data.Length)
            {
                return null;
            }

            var entries = new List<(uint Hash, int Offset)>((int)count);
            for (long k = 0; k < count; k++)
            {
                entries.Add((U32(data, p + (8 * k)), (int)U32(data, p + (8 * k) + 4)));
            }

            int[] starts = [.. entries.Select(e => e.Offset).Distinct().Order(), length];
            var objects = new Dictionary<uint, (int, int)>(entries.Count);
            foreach ((uint hash, int offset) in entries)
            {
                int next = starts[Array.BinarySearch(starts, offset) + 1];
                objects[hash] = (8 + offset, 8 + next);
            }

            long q = p + (8 * count);
            for (int i = 0; i < 3; i++)
            {
                q += 4 + (4 * U32(data, q));
            }

            long references = U32(data, q);
            q += 4;
            if (q + (8 * references) > data.Length)
            {
                return null;
            }

            uint[] table = new uint[references];
            for (long k = 0; k < references; k++)
            {
                table[k] = U32(data, q + (8 * k));
            }

            return new AudioMetaFile(data, objects, table);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>The bytes of the object named <paramref name="hash"/>, or empty.</summary>
    public ReadOnlySpan<byte> Get(uint hash) =>
        _objects.TryGetValue(hash, out (int Start, int End) span) && span.End <= _data.Length && span.Start < span.End ? _data.AsSpan(span.Start, span.End - span.Start) : [];

    public bool Contains(uint hash) => _objects.ContainsKey(hash);

    /// <summary>The name hash at position <paramref name="reference"/> of the reference table, or null.</summary>
    public uint? HashAt(uint reference) => reference < _references.Length ? _references[reference] : null;

    /// <summary>The object a reference names, or empty.</summary>
    public ReadOnlySpan<byte> Follow(uint reference) => HashAt(reference) is { } hash ? Get(hash) : [];

    /// <summary>The file's bytes, for looking for strings.</summary>
    public ReadOnlySpan<byte> Bytes => _data;

    private static uint U32(byte[] data, long at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)at, 4));
}

/// <summary>
/// The audio config: the metadata files at the start of audio.rpf, before the first AWC
/// container. They are stored as zlib blocks of 64 KiB (a block that does not shrink is stored
/// as it is), so a file is put back together from its blocks and any raw blocks between them.
/// </summary>
public static class AudioConfig
{
    private const int Block = 0x10000;

    /// <summary>The metadata files, in archive order.</summary>
    public static List<AudioMetaFile> Read(IByteSource archive, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        long firstAwc = index.Entries.Where(e => e.Kind == FileKind.Audio).Select(e => e.Offset).DefaultIfEmpty(long.MaxValue).Min();
        EntryChunk[] chunks = [.. index.Entries
            .Where(e => e.Offset < firstAwc && e.Kind != FileKind.Audio && e.Kind != FileKind.Video)
            .SelectMany(e => e.Chunks)
            .Where(c => !c.Stored)
            .OrderBy(c => c.Offset)];
        var files = new List<AudioMetaFile>();
        var decoder = new EntryDecoder(archive);
        var parts = new MemoryStream();
        long previousEnd = 0;
        int previousLength = 0;
        foreach (EntryChunk chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> bytes;
            try
            {
                bytes = decoder.DecodeChunk(chunk);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (parts.Length > 0)
            {
                long raw = (previousEnd + 15) & ~15L;
                if (previousLength != Block)
                {
                    Flush();
                }
                else if (chunk.Offset - previousEnd > 16)
                {
                    if (chunk.Offset > raw && (chunk.Offset - raw) % Block == 0)
                    {
                        // Blocks stored as they are, between two compressed ones.
                        byte[] stored = new byte[chunk.Offset - raw];
                        archive.Read(raw, stored);
                        parts.Write(stored);
                    }
                    else
                    {
                        Flush();
                    }
                }
            }

            parts.Write(bytes);
            previousEnd = chunk.Offset + chunk.StoredSize;
            previousLength = bytes.Length;
        }

        Flush();
        return files;

        void Flush()
        {
            if (parts.Length > 0 && AudioMetaFile.TryRead(parts.ToArray()) is { } file)
            {
                files.Add(file);
            }

            parts.SetLength(0);
        }
    }
}
