// The binary FBX layout as Blender's developers documented it (code.blender.org, "FBX binary
// file format specification", 2013) and as Blender's exporter writes it (GPL: facts only, no
// code taken). The fixed file id, creation time and footer bytes are the values that exporter
// uses so that Autodesk's reader accepts the file.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Angel9.Formats.Models.Fbx;

/// <summary>Writes and reads binary FBX (7.4 and 7.5).</summary>
public static class FbxBinary
{
    public const int Version74 = 7400;
    public const int Version75 = 7500;

    /// <summary>"Kaydara FBX Binary  ", a zero, then 0x1A 0x00.</summary>
    private static ReadOnlySpan<byte> HeadMagic => "Kaydara FBX Binary  \0\u001A\0"u8;

    /// <summary>What CreationTime must say for <see cref="FileId"/> to be accepted.</summary>
    public const string CreationTime = "1970-01-01 10:00:00:000";

    /// <summary>The FileId record's 16 bytes.</summary>
    public static ReadOnlySpan<byte> FileId => [0x28, 0xB3, 0x2A, 0xEB, 0xB6, 0x24, 0xCC, 0xC2, 0xBF, 0xC8, 0xB0, 0x2A, 0xA9, 0x2B, 0xFC, 0xF1];

    private static ReadOnlySpan<byte> FootId => [0xFA, 0xBC, 0xAB, 0x09, 0xD0, 0xC8, 0xD4, 0x66, 0xB1, 0x76, 0xFB, 0x83, 0x1C, 0xF7, 0x26, 0x7E];

    /// <summary>The last 16 bytes of every binary FBX file.</summary>
    public static ReadOnlySpan<byte> FootMagic => [0xF8, 0x5A, 0x8C, 0x6A, 0xDE, 0xF5, 0xD9, 0x7E, 0xEC, 0xE9, 0x0C, 0xE3, 0x75, 0x8F, 0x29, 0x0B];

    /// <summary>Arrays larger than this many bytes are stored zlib-compressed.</summary>
    private const int CompressAbove = 128;

    /// <summary>
    /// Writes <paramref name="nodes"/> as a binary FBX file. The stream must be seekable, since
    /// each record starts with the offset of its end.
    /// </summary>
    /// <exception cref="InvalidDataException">An FBX 7.4 file would pass 4 GB; write 7.5.</exception>
    public static void Write(Stream output, IReadOnlyList<FbxNode> nodes, int version = Version74)
    {
        if (!output.CanSeek)
        {
            throw new ArgumentException("FBX is written to a seekable stream.", nameof(output));
        }

        if (version is not (Version74 or Version75))
        {
            throw new ArgumentOutOfRangeException(nameof(version), version, "Only FBX 7.4 and 7.5 are written.");
        }

        long start = output.Position;
        var writer = new Writer(output, start, version >= Version75);
        output.Write(HeadMagic);
        writer.U32((uint)version);
        foreach (FbxNode node in nodes)
        {
            writer.Node(node);
        }

        writer.NullRecord();

        output.Write(FootId);
        output.Write(stackalloc byte[4]);
        long offset = output.Position - start;
        int pad = (int)(((offset + 15) & ~15L) - offset);
        output.Write(stackalloc byte[pad == 0 ? 16 : pad]);
        writer.U32((uint)version);
        output.Write(stackalloc byte[120]);
        output.Write(FootMagic);
    }

    /// <summary>Reads a binary FBX file.</summary>
    /// <exception cref="InvalidDataException">It is not binary FBX, or it is damaged.</exception>
    public static FbxDocument Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 27 || !data[..23].SequenceEqual(HeadMagic))
        {
            throw new InvalidDataException("This is not a binary FBX file.");
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(data[23..]);
        bool wide = version >= Version75;
        int at = 27;
        var nodes = new List<FbxNode>();
        while (true)
        {
            FbxNode? node = ReadNode(data, ref at, wide);
            if (node is null)
            {
                break;
            }

            nodes.Add(node);
        }

        return new FbxDocument(version, nodes);
    }

    /// <summary>True if <paramref name="data"/> ends the way a binary FBX file of its version must.</summary>
    public static bool HasValidFooter(ReadOnlySpan<byte> data) =>
        data.Length >= 27 + 16 && data[^16..].SequenceEqual(FootMagic)
        && BinaryPrimitives.ReadInt32LittleEndian(data[(data.Length - 16 - 120 - 4)..]) == BinaryPrimitives.ReadInt32LittleEndian(data[23..]);

    private static FbxNode? ReadNode(ReadOnlySpan<byte> data, ref int at, bool wide)
    {
        int headerSize = wide ? 25 : 13;
        Need(data, at, headerSize);
        long end = wide ? BinaryPrimitives.ReadInt64LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
        long count = wide ? BinaryPrimitives.ReadInt64LittleEndian(data[(at + 8)..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]);
        long listLength = wide ? BinaryPrimitives.ReadInt64LittleEndian(data[(at + 16)..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 8)..]);
        int nameLength = data[at + headerSize - 1];
        if (end == 0)
        {
            at += headerSize; // the null record that ends a list
            return null;
        }

        if (end > data.Length || end <= at || count < 0 || listLength < 0 || count > listLength)
        {
            throw new InvalidDataException($"The FBX record at {at} is damaged.");
        }

        at += headerSize;
        Need(data, at, nameLength);
        var node = new FbxNode(Encoding.UTF8.GetString(data.Slice(at, nameLength)));
        at += nameLength;
        int propertiesEnd = checked(at + (int)listLength);
        for (long i = 0; i < count; i++)
        {
            node.Properties.Add(ReadProperty(data, ref at));
        }

        if (at != propertiesEnd)
        {
            throw new InvalidDataException($"{node.Name}'s values do not fill the length its record gives.");
        }

        while (at < end)
        {
            FbxNode? child = ReadNode(data, ref at, wide);
            if (child is null)
            {
                break;
            }

            node.Children.Add(child);
        }

        if (at != end)
        {
            throw new InvalidDataException($"{node.Name} does not end where its record says.");
        }

        return node;
    }

    private static object ReadProperty(ReadOnlySpan<byte> data, ref int at)
    {
        Need(data, at, 1);
        char type = (char)data[at++];
        switch (type)
        {
            case 'C':
                Need(data, at, 1);
                return data[at++] != 0;
            case 'Y':
                Need(data, at, 2);
                at += 2;
                return BinaryPrimitives.ReadInt16LittleEndian(data[(at - 2)..]);
            case 'I':
                Need(data, at, 4);
                at += 4;
                return BinaryPrimitives.ReadInt32LittleEndian(data[(at - 4)..]);
            case 'F':
                Need(data, at, 4);
                at += 4;
                return BinaryPrimitives.ReadSingleLittleEndian(data[(at - 4)..]);
            case 'D':
                Need(data, at, 8);
                at += 8;
                return BinaryPrimitives.ReadDoubleLittleEndian(data[(at - 8)..]);
            case 'L':
                Need(data, at, 8);
                at += 8;
                return BinaryPrimitives.ReadInt64LittleEndian(data[(at - 8)..]);
            case 'S':
            case 'R':
            {
                Need(data, at, 4);
                int length = BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
                at += 4;
                Need(data, at, length);
                ReadOnlySpan<byte> bytes = data.Slice(at, length);
                at += length;
                return type == 'S' ? Encoding.UTF8.GetString(bytes) : bytes.ToArray();
            }

            case 'b':
            case 'i':
            case 'l':
            case 'f':
            case 'd':
            {
                Need(data, at, 12);
                int count = BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
                int encoding = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 4)..]);
                int length = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 8)..]);
                at += 12;
                Need(data, at, length);
                int size = type switch { 'b' => 1, 'i' or 'f' => 4, _ => 8 };
                byte[] raw = encoding switch
                {
                    0 => data.Slice(at, length).ToArray(),
                    1 => Inflate(data.Slice(at, length), checked(count * size)),
                    _ => throw new InvalidDataException($"Unknown FBX array encoding {encoding}."),
                };
                at += length;
                if (raw.Length != count * size)
                {
                    throw new InvalidDataException("An FBX array is shorter than its count.");
                }

                return type switch
                {
                    'b' => raw.Select(b => b != 0).ToArray(),
                    'i' => Convert<int>(raw),
                    'l' => Convert<long>(raw),
                    'f' => Convert<float>(raw),
                    _ => Convert<double>(raw),
                };
            }

            default:
                throw new InvalidDataException($"Unknown FBX value type '{type}'.");
        }
    }

    private static T[] Convert<T>(byte[] raw)
        where T : unmanaged
    {
        // Little-endian on every platform .NET runs on that we build for.
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(raw).ToArray();
    }

    private static byte[] Inflate(ReadOnlySpan<byte> compressed, int expected)
    {
        using var input = new MemoryStream(compressed.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        byte[] result = new byte[expected];
        zlib.ReadExactly(result);
        return result;
    }

    private static void Need(ReadOnlySpan<byte> data, int at, long count)
    {
        if (at < 0 || count < 0 || at + count > data.Length)
        {
            throw new InvalidDataException("The FBX file ends early.");
        }
    }

    private sealed class Writer(Stream output, long start, bool wide)
    {
        private readonly byte[] _scratch = new byte[8];

        public void U32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_scratch, value);
            output.Write(_scratch, 0, 4);
        }

        private void Offset(long value)
        {
            if (wide)
            {
                BinaryPrimitives.WriteInt64LittleEndian(_scratch, value);
                output.Write(_scratch, 0, 8);
            }
            else
            {
                if (value > uint.MaxValue)
                {
                    throw new InvalidDataException("The model is too large for FBX 7.4 (4 GB); write FBX 7.5.");
                }

                U32((uint)value);
            }
        }

        public void NullRecord() => output.Write(stackalloc byte[wide ? 25 : 13]);

        public void Node(FbxNode node)
        {
            byte[] name = Encoding.UTF8.GetBytes(node.Name);
            if (name.Length > 255)
            {
                throw new ArgumentException($"FBX record names are at most 255 bytes: {node.Name}", nameof(node));
            }

            long header = output.Position;
            Offset(0); // end offset, patched below
            Offset(node.Properties.Count);
            Offset(0); // length of the values, patched below
            output.WriteByte((byte)name.Length);
            output.Write(name);
            long propertiesStart = output.Position;
            foreach (object property in node.Properties)
            {
                Property(property);
            }

            long propertiesLength = output.Position - propertiesStart;
            foreach (FbxNode child in node.Children)
            {
                Node(child);
            }

            // Records with children end with a null record, and so do records with neither
            // values nor children; Autodesk's reader also expects one after these two.
            if (node.Children.Count > 0 || node.Properties.Count == 0 || node.Name is "AnimationStack" or "AnimationLayer")
            {
                NullRecord();
            }

            long end = output.Position;
            output.Position = header;
            Offset(end - start);
            Offset(node.Properties.Count);
            Offset(propertiesLength);
            output.Position = end;
        }

        private void Property(object value)
        {
            switch (value)
            {
                case bool b:
                    output.WriteByte((byte)'C');
                    output.WriteByte(b ? (byte)1 : (byte)0);
                    break;
                case short s:
                    output.WriteByte((byte)'Y');
                    BinaryPrimitives.WriteInt16LittleEndian(_scratch, s);
                    output.Write(_scratch, 0, 2);
                    break;
                case int i:
                    output.WriteByte((byte)'I');
                    BinaryPrimitives.WriteInt32LittleEndian(_scratch, i);
                    output.Write(_scratch, 0, 4);
                    break;
                case float f:
                    output.WriteByte((byte)'F');
                    BinaryPrimitives.WriteSingleLittleEndian(_scratch, f);
                    output.Write(_scratch, 0, 4);
                    break;
                case double d:
                    output.WriteByte((byte)'D');
                    BinaryPrimitives.WriteDoubleLittleEndian(_scratch, d);
                    output.Write(_scratch, 0, 8);
                    break;
                case long l:
                    output.WriteByte((byte)'L');
                    BinaryPrimitives.WriteInt64LittleEndian(_scratch, l);
                    output.Write(_scratch, 0, 8);
                    break;
                case string text:
                    Bytes('S', Encoding.UTF8.GetBytes(text));
                    break;
                case byte[] raw:
                    Bytes('R', raw);
                    break;
                case bool[] flags:
                    Array('b', [.. flags.Select(f => f ? (byte)1 : (byte)0)], flags.Length);
                    break;
                case int[] ints:
                    Array('i', System.Runtime.InteropServices.MemoryMarshal.AsBytes(ints.AsSpan()), ints.Length);
                    break;
                case long[] longs:
                    Array('l', System.Runtime.InteropServices.MemoryMarshal.AsBytes(longs.AsSpan()), longs.Length);
                    break;
                case float[] floats:
                    Array('f', System.Runtime.InteropServices.MemoryMarshal.AsBytes(floats.AsSpan()), floats.Length);
                    break;
                case double[] doubles:
                    Array('d', System.Runtime.InteropServices.MemoryMarshal.AsBytes(doubles.AsSpan()), doubles.Length);
                    break;
                default:
                    throw new ArgumentException($"FBX cannot hold a {value.GetType().Name}.", nameof(value));
            }
        }

        private void Bytes(char type, ReadOnlySpan<byte> bytes)
        {
            output.WriteByte((byte)type);
            U32((uint)bytes.Length);
            output.Write(bytes);
        }

        private void Array(char type, ReadOnlySpan<byte> raw, int count)
        {
            output.WriteByte((byte)type);
            U32((uint)count);
            if (raw.Length > CompressAbove)
            {
                using var compressed = new MemoryStream();
                using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zlib.Write(raw);
                }

                U32(1);
                U32((uint)compressed.Length);
                output.Write(compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            }
            else
            {
                U32(0);
                U32((uint)raw.Length);
                output.Write(raw);
            }
        }
    }
}
