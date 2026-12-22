using System.Buffers;
using System.Buffers.Binary;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Formats.Textures;
using Microsoft.Win32.SafeHandles;

namespace Angel9.Formats.Compare;

/// <summary>
/// Fingerprints of content that read as little of a file as they can. A zlib stream ends with the
/// Adler-32 of the bytes it decodes to, so a compressed entry is fingerprinted from its streams'
/// last four bytes and its decoded size: equal content gives equal fingerprints however it was
/// compressed, and a change anywhere in it changes the checksum (save a 1 in 2³² chance per
/// stream). Stored data has no checksum: its first and last 4 KB and its length are hashed, or all
/// of it with <see cref="FingerprintOptions.Deep"/>.
/// </summary>
public static class ContentFingerprint
{
    /// <summary>Bytes hashed at each end of stored data and pool chunks when not deep.</summary>
    public const int SampleBytes = 4096;

    private const int DeepBlock = 1 << 20;

    /// <summary>Fingerprints of every entry of an archive, in index order, read a few ranges at a time.</summary>
    public static ulong[] Archive(SafeFileHandle file, ArchiveIndex index, FingerprintOptions options, IProgress<int>? done = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ArchiveEntry> entries = index.Entries;
        var result = new ulong[entries.Count];
        int finished = 0;
        long lastReport = Environment.TickCount64;
        // Ranges of entries in file order, so each thread reads forwards.
        int threads = Math.Clamp(options.Threads, 1, 16);
        int slice = Math.Max(1, (entries.Count + (threads * 8) - 1) / (threads * 8));
        Parallel.For(0, (entries.Count + slice - 1) / slice, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken }, part =>
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(options.Deep ? DeepBlock : SampleBytes * 2);
            try
            {
                int end = Math.Min(entries.Count, (part + 1) * slice);
                for (int i = part * slice; i < end; i++)
                {
                    result[i] = Entry(file, entries[i], options.Deep, buffer);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            int count = Interlocked.Add(ref finished, Math.Min(entries.Count, (part + 1) * slice) - (part * slice));
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastReport) >= 100)
            {
                Interlocked.Exchange(ref lastReport, now);
                done?.Report(count);
            }
        });

        return result;
    }

    /// <summary>One entry's fingerprint: its decoded size, then each stream's Adler-32 or stored hash.</summary>
    public static ulong Entry(SafeFileHandle file, ArchiveEntry entry, bool deep, byte[] buffer)
    {
        int count = entry.Chunks.Length;
        Span<ulong> values = count < 128 ? stackalloc ulong[count + 1] : new ulong[count + 1];
        values[0] = (ulong)entry.DecodedSize;
        Span<byte> adler = stackalloc byte[4];
        for (int c = 0; c < count; c++)
        {
            EntryChunk chunk = entry.Chunks[c];
            if (chunk.Stored)
            {
                values[c + 1] = Stored(file, chunk.Offset, chunk.StoredSize, deep, buffer);
            }
            else
            {
                // The stream's last four bytes: Adler-32 of what it decodes to, big-endian.
                ReadExactly(file, adler, chunk.Offset + chunk.StoredSize - 4);
                values[c + 1] = BinaryPrimitives.ReadUInt32BigEndian(adler) | ((ulong)(uint)chunk.DecodedSize << 32);
            }
        }

        return XxHash64.HashValues(values);
    }

    /// <summary>A hash of stored bytes: the length and both ends, or (deep) every byte.</summary>
    public static ulong Stored(SafeFileHandle file, long offset, long length, bool deep, byte[] buffer)
    {
        if (deep || length <= SampleBytes * 2)
        {
            if (length <= buffer.Length)
            {
                ReadExactly(file, buffer.AsSpan(0, (int)length), offset);
                return XxHash64.Hash(buffer.AsSpan(0, (int)length), (ulong)length);
            }

            // Long data in blocks, each hashed, then the hashes hashed.
            var blocks = new List<ulong> { (ulong)length };
            for (long at = 0; at < length; at += buffer.Length)
            {
                int size = (int)Math.Min(buffer.Length, length - at);
                ReadExactly(file, buffer.AsSpan(0, size), offset + at);
                blocks.Add(XxHash64.Hash(buffer.AsSpan(0, size)));
            }

            return XxHash64.HashValues(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(blocks));
        }

        ReadExactly(file, buffer.AsSpan(0, SampleBytes), offset);
        ReadExactly(file, buffer.AsSpan(SampleBytes, SampleBytes), offset + length - SampleBytes);
        return XxHash64.Hash(buffer.AsSpan(0, SampleBytes * 2), (ulong)length);
    }

    /// <summary>
    /// Fingerprints of every texture of a pool: its record (size, format, levels, data length) and
    /// the stored chunks its data lies in, each hashed once.
    /// </summary>
    public static ulong[] Pool(SafeFileHandle file, TexturePool pool, FingerprintOptions options, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PoolChunk> chunks = pool.Chunks;
        long[] starts = [.. chunks.Select(c => c.VirtualOffset)];
        var chunkHashes = new ulong[chunks.Count];
        var hashed = new bool[chunks.Count];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(options.Deep ? DeepBlock : SampleBytes * 2);
        try
        {
            var result = new ulong[pool.Textures.Count];
            var values = new List<ulong>();
            for (int t = 0; t < pool.Textures.Count; t++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TextureInfo texture = pool.Textures[t];
                values.Clear();
                values.Add(((ulong)(uint)texture.Width << 32) | (uint)texture.Height);
                values.Add(((ulong)(uint)texture.Depth << 32) | ((ulong)(uint)texture.MipCount << 8) | (uint)texture.Shape);
                values.Add((ulong)(uint)texture.Format.Code);
                values.Add((ulong)texture.DataLength);
                long start = texture.DataOffset, end = texture.DataOffset + texture.DataLength;
                int first = Array.BinarySearch(starts, start);
                first = first >= 0 ? first : Math.Max(0, ~first - 1);
                for (int c = first; c < chunks.Count && chunks[c].VirtualOffset < end; c++)
                {
                    PoolChunk chunk = chunks[c];
                    if (chunk.VirtualOffset + chunk.VirtualLength <= start)
                    {
                        continue;
                    }

                    if (chunk.Codec == (int)PoolCodec.Stored)
                    {
                        // Stored as it is: the texture's own bytes in it.
                        long from = Math.Max(start, chunk.VirtualOffset), to = Math.Min(end, chunk.VirtualOffset + chunk.VirtualLength);
                        values.Add(Stored(file, chunk.FileOffset + (from - chunk.VirtualOffset), to - from, options.Deep, buffer));
                        continue;
                    }

                    // Compressed: the whole chunk, hashed once. A zlib chunk ends with the Adler-32 of
                    // all it holds, so its last 4 KB change whenever any of it does.
                    if (!hashed[c])
                    {
                        chunkHashes[c] = Stored(file, chunk.FileOffset, chunk.StoredLength, options.Deep, buffer) ^ ((ulong)chunk.Codec << 56);
                        hashed[c] = true;
                    }

                    values.Add(chunkHashes[c]);
                }

                result[t] = XxHash64.HashValues(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values));
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> destination, long offset)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = RandomAccess.Read(file, destination[total..], offset + total);
            if (read == 0)
            {
                throw new EndOfStreamException("The file ends before the data its index lists.");
            }

            total += read;
        }
    }
}
