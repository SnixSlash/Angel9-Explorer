using System.Buffers.Binary;
using System.Security.Cryptography;
using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <summary>
/// What identifies one version of an archive wherever it lies: its size, its modification time
/// and a fingerprint of a few sampled blocks (start, middle, end). A game folder that is moved or
/// copied keeps all three, so caches keyed by this survive the move; a changed archive does not.
/// </summary>
/// <param name="Fingerprint">The first 8 bytes of a SHA-256 over the sampled blocks and the length.</param>
public readonly record struct ArchiveIdentity(FileStamp Stamp, ulong Fingerprint)
{
    /// <summary>How much is read at each sampled place: one 4 KiB block, so three reads in all.</summary>
    public const int SampleSize = 4096;

    public long Length => Stamp.Length;

    public DateTime LastWriteTimeUtc => Stamp.LastWriteTimeUtc;

    /// <summary>The identity of <paramref name="source"/> as it is now, given its stamp.</summary>
    /// <exception cref="IOException">The bytes cannot be read.</exception>
    public static ArchiveIdentity Of(IByteSource source, FileStamp stamp) => new(stamp, FingerprintOf(source));

    /// <summary>
    /// A fingerprint of three 4 KiB blocks (the start, the middle and the end) and the length.
    /// Cheap on any disk: three reads, whatever the archive's size.
    /// </summary>
    public static ulong FingerprintOf(IByteSource source)
    {
        long length = source.Length;
        Span<byte> buffer = stackalloc byte[SampleSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, length);
        hash.AppendData(lengthBytes);
        foreach (long offset in SampleOffsets(length))
        {
            int read = source.Read(offset, buffer[..(int)Math.Min(SampleSize, length - offset)]);
            hash.AppendData(buffer[..read]);
        }

        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }

    /// <summary>Where the blocks are read: the start, the middle (on a block boundary) and the last block; fewer for a small file.</summary>
    public static IReadOnlyList<long> SampleOffsets(long length)
    {
        if (length <= 0)
        {
            return [];
        }

        long last = Math.Max(0, length - SampleSize);
        long middle = Math.Min(last, length / 2 / SampleSize * SampleSize);
        return new SortedSet<long> { 0, middle, last }.ToArray();
    }
}
