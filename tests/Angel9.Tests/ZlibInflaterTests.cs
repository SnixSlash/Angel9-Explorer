using System.IO.Compression;
using Angel9.Core.Compression;
using Angel9.Core.IO;

namespace Angel9.Tests;

public class ZlibInflaterTests
{
    private static (InflateResult Result, byte[] Decoded, long EndPosition) Inflate(
        byte[] source, long offset = 0, long limit = long.MaxValue, int readerBuffer = 4096)
    {
        var reader = new ByteReader(new MemoryByteSource(source), readerBuffer);
        reader.Seek(offset);
        using var decoded = new MemoryStream();
        InflateResult result = new ZlibInflater().Inflate(reader, data => decoded.Write(data), limit);
        return (result, decoded.ToArray(), reader.Position);
    }

    public static TheoryData<string, CompressionLevel> Cases()
    {
        var cases = new TheoryData<string, CompressionLevel>();
        string[] payloads = ["one-byte", "short-text", "zeros", "text", "random", "mixed"];
        foreach (string payload in payloads)
        {
            foreach (CompressionLevel level in Enum.GetValues<CompressionLevel>())
            {
                cases.Add(payload, level);
            }
        }

        return cases;
    }

    private static byte[] Payload(string name) => name switch
    {
        "one-byte" => [0x42],
        "short-text" => "hello hello hello"u8.ToArray(),
        "zeros" => new byte[1 << 20],
        "text" => TestData.Compressible(700_000, seed: 1),
        "random" => TestData.Random(200_000, seed: 2),
        "mixed" => TestData.Concat(
            TestData.Compressible(90_000, seed: 3), TestData.Random(70_000, seed: 4), new byte[50_000],
            TestData.Compressible(120_000, seed: 5)),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    // The framework's compressor is the oracle: whatever it writes, we must read back
    // exactly, and report exactly how long the stream was.
    [Theory]
    [MemberData(nameof(Cases))]
    public void Decodes_what_the_framework_compressor_writes(string payloadName, CompressionLevel level)
    {
        byte[] payload = Payload(payloadName);
        byte[] stream = TestData.ZlibCompress(payload, level);
        byte[] prefix = TestData.Random(37, seed: 6);
        byte[] source = TestData.Concat(prefix, stream, TestData.Random(64, seed: 7));

        (InflateResult result, byte[] decoded, long end) = Inflate(source, offset: prefix.Length);

        Assert.Equal(InflateStatus.Ok, result.Status);
        Assert.Equal(stream.Length, result.StoredSize);
        Assert.Equal(payload.Length, result.DecodedSize);
        Assert.Equal(prefix.Length + stream.Length, end);
        Assert.Equal(payload, decoded);
    }

    // The framework's compressor writes nothing at all for empty input, so this one is by hand:
    // header, a fixed-Huffman block holding only end-of-block, and the checksum of no data.
    [Fact]
    public void Empty_stream_decodes()
    {
        byte[] source = [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01, 0xAA, 0xBB];

        (InflateResult result, byte[] decoded, long end) = Inflate(source);

        Assert.Equal(new InflateResult(InflateStatus.Ok, 8, 0), result);
        Assert.Empty(decoded);
        Assert.Equal(8, end);
    }

    [Fact]
    public void Stream_ending_exactly_at_the_end_of_the_source_decodes()
    {
        byte[] payload = TestData.Compressible(10_000, seed: 8);
        byte[] stream = TestData.ZlibCompress(payload);

        (InflateResult result, byte[] decoded, _) = Inflate(stream);

        Assert.Equal(new InflateResult(InflateStatus.Ok, stream.Length, payload.Length), result);
        Assert.Equal(payload, decoded);
    }

    [Fact]
    public void Validates_without_a_sink()
    {
        byte[] stream = TestData.ZlibCompress(TestData.Compressible(100_000, seed: 9));
        var reader = new ByteReader(new MemoryByteSource(stream));

        InflateResult result = new ZlibInflater().Inflate(reader);

        Assert.Equal(new InflateResult(InflateStatus.Ok, stream.Length, 100_000), result);
    }

    [Fact]
    public void One_inflater_can_be_reused()
    {
        byte[] first = TestData.ZlibCompress(TestData.Compressible(80_000, seed: 10));
        byte[] second = TestData.ZlibCompress(TestData.Random(5_000, seed: 11), CompressionLevel.NoCompression);
        var reader = new ByteReader(new MemoryByteSource(TestData.Concat(first, second)));
        var inflater = new ZlibInflater();

        Assert.Equal(new InflateResult(InflateStatus.Ok, first.Length, 80_000), inflater.Inflate(reader));
        Assert.Equal(new InflateResult(InflateStatus.Ok, second.Length, 5_000), inflater.Inflate(reader));
        Assert.Equal(first.Length + second.Length, reader.Position);
    }

    [Fact]
    public void Wrong_checksum_is_reported()
    {
        byte[] stream = TestData.ZlibCompress(TestData.Compressible(10_000, seed: 12));
        stream[^1] ^= 0x01;

        Assert.Equal(InflateStatus.ChecksumMismatch, Inflate(stream).Result.Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(-1)]
    [InlineData(-5)]
    public void Truncated_stream_is_reported(int cut)
    {
        byte[] stream = TestData.ZlibCompress(TestData.Compressible(10_000, seed: 13));
        byte[] truncated = cut > 0 ? stream[..cut] : stream[..^(-cut)];

        Assert.Equal(InflateStatus.Truncated, Inflate(truncated).Result.Status);
    }

    [Theory]
    [InlineData(0x78, 0x9D)] // bad check bits
    [InlineData(0x78, 0xBB)] // preset dictionary
    [InlineData(0x79, 0x9C)] // not deflate
    [InlineData(0x00, 0x00)]
    public void Invalid_header_is_reported(byte cmf, byte flg)
    {
        byte[] source = [cmf, flg, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];

        Assert.Equal(InflateStatus.InvalidHeader, Inflate(source).Result.Status);
    }

    [Fact]
    public void Reserved_block_type_is_invalid()
    {
        byte[] source = [0x78, 0x9C, 0b0000_0111, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        Assert.Equal(InflateStatus.InvalidData, Inflate(source).Result.Status);
    }

    [Fact]
    public void Stored_block_with_mismatched_length_is_invalid()
    {
        byte[] source = [0x78, 0x01, 0x01, 0x05, 0x00, 0x00, 0x00, 1, 2, 3, 4, 5, 0, 0, 0, 0, 0, 0, 0, 0];

        Assert.Equal(InflateStatus.InvalidData, Inflate(source).Result.Status);
    }

    [Fact]
    public void Match_reaching_before_the_start_is_invalid()
    {
        // Fixed-Huffman block whose first symbol is a match (length 3, distance 1): there
        // is nothing to copy from yet. Bits: final=1, type=01, length code 257 (0000001),
        // distance code 0 (00000).
        byte[] source = [0x78, 0x9C, 0b0000_0011, 0b0000_0010, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        Assert.Equal(InflateStatus.InvalidData, Inflate(source).Result.Status);
    }

    [Fact]
    public void Random_data_never_decodes()
    {
        var inflater = new ZlibInflater();
        for (int seed = 0; seed < 200; seed++)
        {
            byte[] source = TestData.Random(4096, seed);
            source[0] = 0x78;
            source[1] = 0x9C;
            var reader = new ByteReader(new MemoryByteSource(source));

            Assert.NotEqual(InflateStatus.Ok, inflater.Inflate(reader).Status);
        }
    }

    [Fact]
    public void Output_limit_stops_decoding()
    {
        byte[] stream = TestData.ZlibCompress(new byte[10 << 20]);

        (InflateResult result, byte[] decoded, _) = Inflate(stream, limit: 100_000);

        Assert.Equal(InflateStatus.OutputLimitExceeded, result.Status);
        Assert.True(decoded.Length <= 100_000);
    }

    [Fact]
    public void Output_limit_equal_to_the_size_is_allowed()
    {
        byte[] stream = TestData.ZlibCompress(TestData.Compressible(100_000, seed: 14));

        Assert.Equal(InflateStatus.Ok, Inflate(stream, limit: 100_000).Result.Status);
        Assert.Equal(InflateStatus.OutputLimitExceeded, Inflate(stream, limit: 99_999).Result.Status);
    }

    [Fact]
    public void Adler32_matches_reference_vector()
    {
        Assert.Equal(0x11E60398u, Adler32.Compute("Wikipedia"u8));
        Assert.Equal(1u, Adler32.Compute([]));
    }

    [Fact]
    public void Adler32_is_the_same_in_one_piece_or_several()
    {
        byte[] data = TestData.Random(50_000, seed: 15);
        uint split = Adler32.Update(Adler32.Update(Adler32.Seed, data.AsSpan(0, 12_345)), data.AsSpan(12_345));

        Assert.Equal(Adler32.Compute(data), split);
    }
}
