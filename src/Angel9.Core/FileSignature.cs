using System.Buffers.Binary;
using Angel9.Core.Archives;
using Angel9.Core.Compression;

namespace Angel9.Core;

/// <summary>Identifies data by its leading bytes.</summary>
public static class FileSignature
{
    /// <summary>The most leading bytes <see cref="Detect"/> looks at.</summary>
    public const int HeadLength = 16;

    public static FileKind Detect(ReadOnlySpan<byte> head)
    {
        if (Rpf9Header.HasMagic(head))
        {
            return FileKind.Archive;
        }

        // "TADA" is the big-endian spelling of the same audio container.
        if (head.StartsWith("ADAT"u8) || head.StartsWith("TADA"u8))
        {
            return FileKind.Audio;
        }

        if (head.StartsWith("RDS5"u8))
        {
            return FileKind.TexturePool;
        }

        if (head.StartsWith("PSIN"u8))
        {
            return FileKind.Psin;
        }

        if (head.StartsWith("RBF0"u8))
        {
            return FileKind.Rbf;
        }

        // Real files often start with a UTF-8 byte order mark.
        if (head.StartsWith("<?xml"u8) || head.StartsWith("﻿<?xml"u8))
        {
            return FileKind.Xml;
        }

        // Bink 2 is "KB2" followed by a lower-case revision letter.
        if (head.Length >= 4 && head.StartsWith("KB2"u8) && head[3] is >= (byte)'a' and <= (byte)'z')
        {
            return FileKind.Video;
        }

        if (IsResourceRoot(head))
        {
            return FileKind.Resource;
        }

        return IsZlibHeader(head) ? FileKind.ZlibStream : FileKind.Unknown;
    }

    /// <summary>
    /// Reported, unverified: a decoded resource starts with eight zero bytes followed by a
    /// pointer into the system segment (virtual base 0x50000000).
    /// </summary>
    public static bool IsResourceRoot(ReadOnlySpan<byte> head) =>
        head.Length >= 16
        && BinaryPrimitives.ReadUInt64LittleEndian(head) == 0
        && BinaryPrimitives.ReadUInt64LittleEndian(head[8..]) is >= 0x5000_0000 and < 0x5800_0000;

    /// <summary>
    /// True for a deflate stream with a 32 KiB window and no preset dictionary
    /// (78 01, 78 5E, 78 9C or 78 DA). Two bytes is a weak signal, so treat it as a hint.
    /// </summary>
    public static bool IsZlibHeader(ReadOnlySpan<byte> head) =>
        head.Length >= 2 && head[0] == 0x78 && Zlib.IsValidHeader(head[0], head[1]);
}
