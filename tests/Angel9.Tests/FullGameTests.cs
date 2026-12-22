using System.Buffers.Binary;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Export;
using Angel9.Formats.Imaging;
using Angel9.Formats.Media;
using Angel9.Formats.Textures;

namespace Angel9.Tests;

/// <summary>What the full install showed: arrays and cubes in pools, and Opus audio in AWC containers.</summary>
public sealed class FullGameTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-full-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Pool_arrays_are_read_level_by_level()
    {
        SyntheticTexture array = TextureTestData.Gradient("layers", 64, 64, 7) with { Depth = 3 };
        byte[] bytes = TextureTestData.BuildPool([new TextureTestData.PoolTexture(array, Page: 16, Mode: 2)]);
        TexturePool pool = TexturePool.Open(new MemoryByteSource(bytes));
        TextureInfo info = Assert.Single(pool.Textures);

        Assert.Null(info.Problem);
        Assert.Equal(3, info.Slices);
        for (int slice = 0; slice < 3; slice++)
        {
            byte[][] expected = TextureTestData.ArraySliceLevels(array, slice);
            for (int mip = 0; mip < 7; mip++)
            {
                Assert.Equal(expected[mip], pool.ReadLevel(info, mip, slice, TilingRules.Default));
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => pool.ReadLevel(info, 0, 3, TilingRules.Default));
    }

    [Fact]
    public void Blocks_past_the_page_maps_count_are_read_too()
    {
        // Big enough for several 64 KiB graphics blocks; the page map then claims one fewer, as
        // real dictionaries with a 32 MiB block do.
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary(
            [TextureTestData.Gradient("a", 128, 128, 1), TextureTestData.Gradient("b", 64, 64, 1)]);
        Assert.True(TextureTestData.Blocks(graphics.Length) >= 2);
        long pageMap = (long)(BitConverter.ToUInt64(system, 8) - Angel9.Formats.Resources.ResourceData.SystemBase);
        system[pageMap + 9]--;
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive([(system, graphics)]);
        var source = new MemoryByteSource(bytes);
        ArchiveIndex index = CarvingScanner.Scan(source);

        Angel9.Formats.Resources.ResourceData data = Angel9.Formats.Resources.ResourceAssembler.Assemble(source, index, index.Entries[0]);

        Assert.Equal(graphics, data.Graphics.ToArray());
        TextureDictionary dictionary = TextureDictionary.TryRead(data)!;
        Assert.All(dictionary.Textures, t => TextureExport.DecodeRgba(dictionary, t, 0, TilingRules.Default));
    }

    [Theory]
    [InlineData(16, 1, 0)]   // one level, no smaller copies
    [InlineData(64, 7, 1)]   // one 32×32 copy before the faces
    [InlineData(128, 8, 2)]  // 32×32 and 64×64 copies; the 64×64 one (16 KiB faces) is padded to 64 KiB
    [InlineData(128, 4, 2)]  // fewer levels than a full chain
    public void Pool_cubes_keep_their_full_faces_after_smaller_copies(int size, int mips, int streamed)
    {
        SyntheticTexture cube = TextureTestData.Gradient("sky", size, size, mips) with { Depth = 6, Dimension = 2 };
        byte[] bytes = TextureTestData.BuildPool([new TextureTestData.PoolTexture(cube, Page: 16, Mode: 2, Streamed: streamed)]);
        TexturePool pool = TexturePool.Open(new MemoryByteSource(bytes));
        TextureInfo info = Assert.Single(pool.Textures);

        Assert.Equal((TextureShape.Cube, streamed, 6), (info.Shape, info.StreamedMips, info.Slices));
        Assert.Null(info.Problem);
        Assert.Null(info.Note);
        for (int face = 0; face < 6; face++)
        {
            byte[][] expected = TextureTestData.ArraySliceLevels(cube, face);
            for (int mip = 0; mip < mips; mip++)
            {
                Assert.Equal(expected[mip], pool.ReadLevel(info, mip, face, TilingRules.Default));
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => pool.ReadLevel(info, 0, 6, TilingRules.Default));
    }

    [Fact]
    public void A_cube_too_small_for_its_copies_says_so()
    {
        SyntheticTexture cube = TextureTestData.Gradient("sky", 128, 128, 8) with { Depth = 6, Dimension = 2 };
        byte[] bytes = TextureTestData.BuildPool(
        [
            new TextureTestData.PoolTexture(cube, Page: 16, Mode: 2, Streamed: 2),
            new TextureTestData.PoolTexture(TextureTestData.Gradient("next", 16, 16, 1), Page: 16 + 40), // inside the cube's copies
        ]);

        TextureInfo info = TexturePool.Open(new MemoryByteSource(bytes)).Textures[0];

        Assert.StartsWith("Only 163.840 bytes until the next texture", info.Note?.Replace(",", ".", StringComparison.Ordinal));
    }

    [Fact]
    public void A_cube_exports_as_a_cross_png_or_a_dds_cube()
    {
        SyntheticTexture cube = TextureTestData.Gradient("sky", 64, 64, 7) with { Depth = 6, Dimension = 2 };
        byte[] bytes = TextureTestData.BuildPool([new TextureTestData.PoolTexture(cube, Page: 16, Mode: 2, Streamed: 1)]);
        TexturePool pool = TexturePool.Open(new MemoryByteSource(bytes));
        TextureInfo info = pool.Textures[0];

        (byte[] cross, int width, int height) = CubeFaces.DecodeCross(pool, info, 1, TilingRules.Default);
        Assert.Equal((128, 96), (width, height));
        for (int face = 0; face < 6; face++)
        {
            (int column, int row) = CubeFaces.CellOf(face);
            byte[] expected = TextureTestData.ArraySliceLevels(cube, face)[1];
            for (int y = 0; y < 32; y++)
            {
                Assert.Equal(expected.AsSpan(y * 32 * 4, 32 * 4), cross.AsSpan((((row * 32) + y) * width * 4) + (column * 32 * 4), 32 * 4));
            }
        }

        Assert.Equal(0, cross[3]); // the top-left cell has no face: transparent

        using var png = new MemoryStream();
        TextureExport.WritePng(png, pool, info, 0, TilingRules.Default);
        Assert.Equal((256u, 192u), (BinaryPrimitives.ReadUInt32BigEndian(png.ToArray().AsSpan(16)), BinaryPrimitives.ReadUInt32BigEndian(png.ToArray().AsSpan(20))));

        using var face2 = new MemoryStream();
        TextureExport.WritePng(face2, pool, info, 0, TilingRules.Default, slice: 2);
        Assert.Equal(64u, BinaryPrimitives.ReadUInt32BigEndian(face2.ToArray().AsSpan(16)));

        using var dds = new MemoryStream();
        TextureExport.WriteDds(dds, pool, info, TilingRules.Default);
        byte[] file = dds.ToArray();
        Assert.Equal(0xFE00u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(112)) & 0xFE00); // every face
        int faceBytes = Enumerable.Range(0, 7).Sum(m => Math.Max(1, 64 >> m) * Math.Max(1, 64 >> m) * 4);
        Assert.Equal(6 * faceBytes, file.Length - 148);
        Assert.Equal(TextureTestData.ArraySliceLevels(cube, 5)[0], file.AsSpan(148 + (5 * faceBytes), 64 * 64 * 4).ToArray());
    }

    [Fact]
    public void The_cross_puts_each_face_where_it_meets_its_neighbours()
    {
        Assert.Equal([(2, 1), (0, 1), (1, 0), (1, 2), (1, 1), (3, 1)], Enumerable.Range(0, 6).Select(CubeFaces.CellOf));
        Assert.Equal(4, CubeFaces.FaceAt(1, 1));
        Assert.Equal(-1, CubeFaces.FaceAt(0, 0));
        Assert.Equal("Face 1 (−X)", CubeFaces.SliceName(1, 6));
        Assert.Equal("Face 7 (cube 1, −X)", CubeFaces.SliceName(7, 12));
    }

    /// <summary>An Opus packet whose table-of-contents byte says one 20 ms frame (960 samples at 48 kHz).</summary>
    private static byte[] Packet(int length, int seed, bool stereo = false)
    {
        byte[] packet = TestData.Random(length, seed);
        packet[0] = (byte)((15 << 3) | (stereo ? 4 : 0));
        return packet;
    }

    /// <summary>Opus data the way AWC streams keep it: 2 KiB blocks of [u16 length][packet], zero-padded.</summary>
    internal static byte[] OpusBlocks(IReadOnlyList<byte[]> packets)
    {
        var data = new MemoryStream();
        int used = 0;
        foreach (byte[] packet in packets)
        {
            if (used + 2 + packet.Length > AwcContainer.OpusBlock)
            {
                data.Write(new byte[AwcContainer.OpusBlock - used]);
                used = 0;
            }

            data.Write(BitConverter.GetBytes((ushort)packet.Length));
            data.Write(packet);
            used += 2 + packet.Length;
        }

        data.Write(new byte[(AwcContainer.OpusBlock - used) % AwcContainer.OpusBlock]);
        return data.ToArray();
    }

    /// <summary>An AWC container whose streams each have a format chunk (0x76) and Opus data (0x55).</summary>
    internal static byte[] OpusAwc(params (uint Id, int Packets, int Rate, int Channels)[] streams)
    {
        byte[][] data = [.. streams.Select((s, i) => OpusBlocks([.. Enumerable.Range(0, s.Packets).Select(p => Packet(80 + (p % 50), (i * 1000) + p, s.Channels == 2))]))];
        int headerLength = 16 + (streams.Length * 4) + (streams.Length * 2 * 8);
        var file = new MemoryStream();
        file.Write(new byte[headerLength]);
        var chunks = new List<(byte Type, long Offset, int Size)>();
        for (int i = 0; i < streams.Length; i++)
        {
            byte[] format = new byte[32];
            uint samples = (uint)(streams[i].Packets * 960); // Opus counts samples at 48 kHz, whatever the stated rate
            BinaryPrimitives.WriteUInt32LittleEndian(format, samples);
            BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(4), -1);
            BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(8), (ushort)streams[i].Rate);
            BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(12), samples);
            BinaryPrimitives.WriteUInt32LittleEndian(format, samples * (uint)streams[i].Channels); // +0 counts all channels
            format[28] = 11;
            format[29] = (byte)streams[i].Channels;
            chunks.Add((AwcContainer.FormatChunk, file.Position, format.Length));
            file.Write(format);
            chunks.Add((AwcContainer.DataChunk, file.Position, data[i].Length));
            file.Write(data[i]);
        }

        byte[] bytes = file.ToArray();
        Span<byte> h = bytes;
        "ADAT"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], 0xFF00_0001);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)streams.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)headerLength);
        for (int i = 0; i < streams.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[(16 + (i * 4))..], streams[i].Id | (2u << 29));
        }

        int at = 16 + (streams.Length * 4);
        foreach ((byte type, long offset, int size) in chunks)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(h[at..], ((ulong)type << 56) | ((ulong)(uint)size << 28) | (ulong)offset);
            at += 8;
        }

        return bytes;
    }

    [Fact]
    public void Awc_streams_give_their_format_and_opus_packets()
    {
        byte[] awc = OpusAwc((0x0211D462, 40, 32000, 1), (0x06891DFC, 10, 48000, 2));

        AwcContainer container = AwcContainer.TryRead(awc)!;

        Assert.Equal([0x0211D462u, 0x06891DFCu], container.Streams.Select(s => s.Id));
        AwcFormat format = container.Streams[0].Format!.Value;
        Assert.Equal((32000, 11, 1, "Opus"), (format.SampleRate, format.Codec, format.Channels, format.CodecName));
        Assert.Equal(0.8, format.Duration.TotalSeconds, 3);
        AwcChunk data = container.Streams[0].Data!.Value;
        Assert.Equal(40, AwcContainer.OpusPackets(awc.AsSpan(data.Offset, data.Size)).Count);
        Assert.Equal(2, container.Streams[1].Format!.Value.Channels);

        // Data not laid out as 2 KiB blocks of packets.
        byte[] broken = (byte[])awc.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(broken.AsSpan(data.Offset), 4000);
        Assert.Throws<InvalidDataException>(() => AwcContainer.OpusPackets(broken.AsSpan(data.Offset, data.Size)));
        Assert.Null(AwcContainer.TryRead("KB2n0000000000000000"u8));
    }

    /// <summary>Reads an Ogg file's pages back: header type, granule position, CRC check, packets.</summary>
    private static List<(byte Type, ulong Granule, bool CrcOk, List<byte[]> Packets)> Pages(byte[] ogg)
    {
        var pages = new List<(byte, ulong, bool, List<byte[]>)>();
        for (int p = 0; p < ogg.Length;)
        {
            Assert.Equal("OggS"u8.ToArray(), ogg[p..(p + 4)]);
            int segments = ogg[p + 26];
            var packets = new List<byte[]>();
            int body = p + 27 + segments, length = 0;
            var current = new MemoryStream();
            for (int s = 0; s < segments; s++)
            {
                int lace = ogg[p + 27 + s];
                current.Write(ogg, body + length, lace);
                length += lace;
                if (lace < 255)
                {
                    packets.Add(current.ToArray());
                    current = new MemoryStream();
                }
            }

            byte[] page = ogg[p..(body + length)];
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(22));
            page[22] = page[23] = page[24] = page[25] = 0;
            pages.Add((ogg[p + 5], BinaryPrimitives.ReadUInt64LittleEndian(ogg.AsSpan(p + 6)), Crc(page) == stored, packets));
            p = body + length;
        }

        return pages;

        static uint Crc(byte[] data)
        {
            uint crc = 0;
            foreach (byte b in data)
            {
                uint v = ((crc >> 24) ^ b) << 24;
                for (int k = 0; k < 8; k++)
                {
                    v = (v & 0x8000_0000) != 0 ? (v << 1) ^ 0x04C1_1DB7 : v << 1;
                }

                crc = (crc << 8) ^ v;
            }

            return crc;
        }
    }

    [Fact]
    public void Ogg_opus_pages_hold_every_packet_with_valid_checksums()
    {
        // Large packets need several lacing values each, so pages must split before 255.
        byte[][] packets = [.. Enumerable.Range(0, 120).Select(i => Packet(i % 3 == 0 ? 1200 : 90, i))];
        using var output = new MemoryStream();

        OggOpusWriter.Write(output, packets, channels: 1, inputRate: 32000, serial: 7);

        var pages = Pages(output.ToArray());
        Assert.All(pages, page => Assert.True(page.CrcOk));
        Assert.Equal("OpusHead"u8.ToArray(), pages[0].Packets[0][..8]);
        Assert.Equal(1, pages[0].Packets[0][9]); // channels
        Assert.Equal(32000u, BinaryPrimitives.ReadUInt32LittleEndian(pages[0].Packets[0].AsSpan(12)));
        Assert.Equal("OpusTags"u8.ToArray(), pages[1].Packets[0][..8]);
        Assert.Equal(packets, pages.Skip(2).SelectMany(page => page.Packets));
        Assert.Equal((ulong)(OggOpusWriter.PreSkip + (120 * 960)), pages[^1].Granule);
        Assert.Equal(4, pages[^1].Type); // the last page is marked
        Assert.True(pages.Count > 4);
    }

    [Fact]
    public void Audio_exports_as_one_ogg_file_per_stream()
    {
        byte[] awc = OpusAwc((0x0211D462, 30, 32000, 1), (0x06891DFC, 12, 48000, 2));
        var source = new MemoryByteSource(TestData.Concat(new byte[16], awc, new byte[(16 - (awc.Length % 16)) % 16]));
        ArchiveIndex index = CarvingScanner.Scan(source);
        ArchiveEntry entry = Assert.Single(index.Entries);
        Assert.Equal(FileKind.Audio, entry.Kind);
        Assert.Equal("Ogg Opus, one file per stream", EntryExporter.Describe(entry, new ExportOptions()));

        ExportResult result = EntryExporter.Export(source, index, [entry], _directory, new ExportOptions());

        Assert.Equal(2, result.Files);
        string folder = Path.Combine(_directory, Path.GetFileNameWithoutExtension(entry.FileName));
        Assert.Equal(["0211D462.ogg", "06891DFC.ogg"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        var pages = Pages(File.ReadAllBytes(Path.Combine(folder, "06891DFC.ogg")));
        Assert.Equal(2, pages[0].Packets[0][9]); // stereo
        Assert.Equal((ulong)(OggOpusWriter.PreSkip + (12 * 960)), pages[^1].Granule);
    }

    [Fact]
    public async Task The_media_tab_lists_streams_and_writes_one_to_play()
    {
        byte[] awc = OpusAwc((0x0211D462, 30, 32000, 1), (0x06891DFC, 12, 48000, 2));
        byte[] video = MediaTests.Bink2(5_000, seed: 3);
        var source = new MemoryByteSource(TestData.Concat(new byte[16], awc, new byte[(16 - (awc.Length % 16)) % 16 + 16], video));
        ArchiveIndex index = CarvingScanner.Scan(source);
        var media = new MediaPreviewViewModel();

        await media.ShowAsync(source, index.Entries.Single(e => e.Kind == FileKind.Audio));

        Assert.Equal(["0x0211D462", "0x06891DFC"], media.Streams.Select(s => s.Id));
        Assert.Equal(("Opus", "32 kHz", "mono", "0:00.6"), (media.Streams[0].Codec, media.Streams[0].Rate, media.Streams[0].Channels, media.Streams[0].Duration));
        Assert.Contains("2 streams (Opus)", media.Caption);
        Assert.True(media.HasStreams);
        media.SelectedStream = media.Streams[1];
        string path = Path.Combine(_directory, "play.ogg");
        Assert.Equal(path, await media.ExportSelectedAsync(path, AudioFileFormat.Ogg));
        Assert.Equal((ulong)(OggOpusWriter.PreSkip + (12 * 960)), Pages(File.ReadAllBytes(path))[^1].Granule);
        Assert.EndsWith("_0x06891DFC", media.ExportName());

        await media.ShowAsync(source, index.Entries.Single(e => e.Kind == FileKind.Video));

        Assert.False(media.HasStreams);
        Assert.Contains("Bink 2 video, 1920×1080", media.Caption);
        Assert.Contains(media.Details, row => row.Label == "Frames" && row.Value == "115");
        Assert.Contains(media.Details, row => row.Label == "Frame rate" && row.Value.StartsWith("30 fps", StringComparison.Ordinal));
    }
}
