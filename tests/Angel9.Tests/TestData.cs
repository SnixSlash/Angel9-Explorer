using System.IO.Compression;
using System.Text;

namespace Angel9.Tests;

internal sealed record SyntheticMember(long Offset, int Chunks, byte[] Payload);

internal sealed record SyntheticArchive(byte[] Bytes, IReadOnlyList<SyntheticMember> Members);

/// <summary>Builders for synthetic test data. No test uses real game files.</summary>
internal static class TestData
{
    public static byte[] Random(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Text-like data that compresses well and exercises long and short matches.</summary>
    public static byte[] Compressible(int length, int seed)
    {
        var random = new Random(seed);
        string[] words = ["vehicle", "texture", "0x50000000", "drawable", "<Item>", "</Item>", "\n", " ", "lod"];
        var builder = new StringBuilder(length + 16);
        while (builder.Length < length)
        {
            builder.Append(words[random.Next(words.Length)]);
            if (random.Next(8) == 0)
            {
                builder.Append(random.Next());
            }
        }

        return Encoding.ASCII.GetBytes(builder.ToString(0, length));
    }

    public static byte[] ZlibCompress(ReadOnlySpan<byte> data, CompressionLevel level = CompressionLevel.Optimal)
    {
        if (data.IsEmpty)
        {
            // The framework writes nothing at all for empty input; this is the valid empty stream.
            return [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];
        }

        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>A payload that looks like a decoded resource: eight zero bytes, then a system pointer.</summary>
    public static byte[] ResourceLike(int length, int seed)
    {
        byte[] data = Compressible(length, seed);
        data.AsSpan(0, 16).Clear();
        data[8] = 0x40;
        data[11] = 0x50; // 0x50000040
        return data;
    }

    /// <summary>
    /// Builds an archive the way other tools describe RPF9: a readable header, an
    /// unreadable index, then members. Each member is 16 zero bytes followed by its data
    /// split into 64 KiB pieces, each a zlib stream padded with zeros to 16 bytes.
    /// </summary>
    public static SyntheticArchive BuildArchive(params byte[][] payloads)
    {
        const int DataOffset = 0x1000;
        const int ChunkSize = 64 * 1024;

        using var stream = new MemoryStream();
        stream.Write("9FPR"u8);
        stream.Write(BitConverter.GetBytes((uint)DataOffset));
        stream.Write(new byte[0x40 - 8]);
        stream.Write(Random(DataOffset - 0x40, seed: 999)); // stands in for the encrypted index

        var members = new List<SyntheticMember>();
        foreach (byte[] payload in payloads)
        {
            stream.Write(new byte[16]);
            long offset = stream.Position;
            int chunks = 0;
            int position = 0;
            do
            {
                int size = Math.Min(ChunkSize, payload.Length - position);
                stream.Write(ZlibCompress(payload.AsSpan(position, size)));
                stream.Write(new byte[(int)((16 - stream.Position % 16) % 16)]);
                position += size;
                chunks++;
            }
            while (position < payload.Length);

            members.Add(new SyntheticMember(offset, chunks, payload));
        }

        return new SyntheticArchive(stream.ToArray(), members);
    }

    public static byte[] Concat(params byte[][] parts)
    {
        byte[] result = new byte[parts.Sum(part => part.Length)];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }
}
