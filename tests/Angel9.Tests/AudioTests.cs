using System.Buffers.Binary;
using System.Text;
using Concentus;
using Concentus.Enums;
using Angel9.App.Audio;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Media;
using Angel9.Formats.Metadata;

namespace Angel9.Tests;

/// <summary>Decoding, seeking, export and naming of AWC audio, on synthetic containers holding real Opus.</summary>
public sealed class AudioTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "angel9-audio-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>Real Opus packets of 20 ms: a tone that rises in pitch, so every stretch differs.</summary>
    internal static List<byte[]> EncodeTone(int packets, int channels, float amplitude = 0.4f)
    {
        IOpusEncoder encoder = OpusCodecFactory.CreateEncoder(48000, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = 64000 * channels;
        var list = new List<byte[]>(packets);
        float[] pcm = new float[960 * channels];
        byte[] output = new byte[1275];
        double phase = 0;
        for (int p = 0; p < packets; p++)
        {
            for (int i = 0; i < 960; i++)
            {
                double frequency = 220 + (p * 4);
                phase += 2 * Math.PI * frequency / 48000;
                for (int c = 0; c < channels; c++)
                {
                    pcm[(i * channels) + c] = amplitude * (float)Math.Sin(phase + c);
                }
            }

            int length = encoder.Encode(pcm, 960, output, output.Length);
            list.Add(output[..length]);
        }

        return list;
    }

    /// <summary>A container with one plain Opus stream of <paramref name="packets"/>.</summary>
    internal static byte[] PlainAwc(uint id, IReadOnlyList<byte[]> packets, int channels)
    {
        byte[] data = FullGameTests.OpusBlocks(packets);
        byte[] format = new byte[32];
        uint samples = (uint)(packets.Count * 960);
        BinaryPrimitives.WriteUInt32LittleEndian(format, samples * (uint)channels);
        BinaryPrimitives.WriteInt32LittleEndian(format.AsSpan(4), -1);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(8), 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(12), samples);
        format[28] = AwcContainer.OpusCodec;
        format[29] = (byte)channels;
        return Container([(id, [(AwcContainer.FormatChunk, format), (AwcContainer.DataChunk, data)])]);
    }

    /// <summary>
    /// A multi-channel stream of one stereo row, its data cut into superblocks of
    /// <paramref name="superblockSize"/> with a directory each (as the game lays them out).
    /// </summary>
    internal static byte[] SuperblockAwc(uint rowId, IReadOnlyList<byte[]> packets, int superblockSize, out int superblocks)
    {
        // Blocks of packets, then superblocks of a 2 KiB directory and as many blocks as fit.
        var blocks = new List<(byte[] Bytes, uint Start)>();
        uint start = 0;
        var current = new List<byte[]>();
        int used = 0;
        void Close()
        {
            if (current.Count == 0)
            {
                return;
            }

            blocks.Add((FullGameTests.OpusBlocks(current), start));
            start += (uint)(current.Count * 960 * 2);
            current = [];
            used = 0;
        }

        foreach (byte[] packet in packets)
        {
            if (used + 2 + packet.Length > AwcContainer.OpusBlock)
            {
                Close();
            }

            current.Add(packet);
            used += 2 + packet.Length;
        }

        Close();
        int perSuperblock = (superblockSize / AwcContainer.OpusBlock) - 1;
        var data = new MemoryStream();
        superblocks = 0;
        for (int first = 0; first < blocks.Count; first += perSuperblock, superblocks++)
        {
            var group = blocks.Skip(first).Take(perSuperblock).ToList();
            byte[] directory = new byte[AwcContainer.OpusBlock];
            BinaryPrimitives.WriteUInt32LittleEndian(directory, 0xFFFF_FFFF);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(4), (uint)group.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(12), (uint)(group.Sum(b => AwcContainer.OpusPackets(b.Bytes).Count) * 960 * 2));
            for (int i = 0; i < group.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(24 + (i * 4)), group[i].Start);
            }

            data.Write(directory);
            foreach ((byte[] bytes, _) in group)
            {
                data.Write(bytes);
            }

            data.Write(new byte[(superblockSize - (int)(data.Length % superblockSize)) % superblockSize]);
        }

        byte[] table = new byte[12 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(table, (uint)superblocks);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), (uint)superblockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(12), rowId);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(16), (uint)(packets.Count * 960 * 2)); // samples of both channels
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(22), 48000);
        table[24] = AwcContainer.OpusCodec;
        table[25] = 2;
        return Container([(0, [(AwcContainer.StreamFormatChunk, table), (AwcContainer.DataChunk, data.ToArray())]), (rowId, [])]);
    }

    /// <summary>Lays out streams of typed chunks behind an ADAT header (flags with none of the optional tables).</summary>
    private static byte[] Container(IReadOnlyList<(uint Id, List<(byte Type, byte[] Bytes)> Chunks)> streams)
    {
        int headerLength = 16 + (streams.Count * 4) + (streams.Sum(s => s.Chunks.Count) * 8);
        var file = new MemoryStream();
        file.Write(new byte[headerLength]);
        var records = new List<ulong>();
        foreach ((_, List<(byte Type, byte[] Bytes)> chunks) in streams)
        {
            foreach ((byte type, byte[] bytes) in chunks)
            {
                file.Write(new byte[(16 - (int)(file.Length % 16)) % 16]);
                records.Add(((ulong)type << 56) | ((ulong)(uint)bytes.Length << 28) | (ulong)file.Position);
                file.Write(bytes);
            }
        }

        byte[] all = file.ToArray();
        Span<byte> h = all;
        "ADAT"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], 0xFF00_0001);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], (uint)streams.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)headerLength);
        for (int i = 0; i < streams.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[(16 + (i * 4))..], (streams[i].Id & 0x1FFF_FFFF) | ((uint)streams[i].Chunks.Count << 29));
        }

        int at = 16 + (streams.Count * 4);
        foreach (ulong record in records)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(h[at..], record);
            at += 8;
        }

        return all;
    }

    private static float[] ReadAll(IPcmSource source, long frames)
    {
        float[] all = new float[frames * source.Channels];
        long got = 0;
        while (got < frames)
        {
            int n = source.Read(all.AsSpan((int)(got * source.Channels)));
            if (n == 0)
            {
                break;
            }

            got += n;
        }

        Assert.Equal(frames, got);
        return all;
    }

    private static double RelativeError(ReadOnlySpan<float> got, ReadOnlySpan<float> expected)
    {
        double signal = 0, difference = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            signal += expected[i] * expected[i];
            difference += (got[i] - expected[i]) * (got[i] - expected[i]);
        }

        return Math.Sqrt(difference / Math.Max(signal, 1e-9));
    }

    [Fact]
    public void A_plain_opus_stream_decodes_to_its_length_and_seeks_to_the_same_samples()
    {
        byte[] awc = PlainAwc(0x0123_4567, EncodeTone(150, 1), channels: 1);
        var bytes = new MemoryByteSource(awc);
        AwcContainer container = AwcContainer.TryRead(bytes)!;
        AwcStream stream = container.Streams.Single();
        Assert.Null(AwcAudio.Unsupported(container, stream));

        using IPcmSource pcm = AwcAudio.Open(bytes, container, stream);
        Assert.Equal((1, 48000, 150L * 960), (pcm.Channels, pcm.SampleRate, pcm.Length));
        float[] all = ReadAll(pcm, pcm.Length);
        Assert.Equal(0, pcm.Read(new float[64]));
        double rms = Math.Sqrt(all.Skip(4800).Select(s => (double)s * s).Average());
        Assert.InRange(rms, 0.2, 0.35); // a sine of amplitude 0.4 has an RMS of 0.28

        // Seeking restarts the decoder 80 ms early, so the samples match decoding straight through.
        const int at = 77_777;
        pcm.Seek(at);
        Assert.Equal(at, pcm.Position);
        float[] sought = ReadAll(pcm, 4096);
        Assert.True(RelativeError(sought, all.AsSpan(at, 4096)) < 0.05);
    }

    [Fact]
    public void A_stereo_row_plays_straight_through_its_superblocks_and_seeks_into_a_later_one()
    {
        List<byte[]> packets = EncodeTone(300, 2);
        byte[] awc = SuperblockAwc(0x0ABC_DEF0, packets, superblockSize: 16 * AwcContainer.OpusBlock, out int superblocks);
        Assert.True(superblocks >= 3, $"{superblocks} superblocks");
        var bytes = new MemoryByteSource(awc);
        AwcContainer container = AwcContainer.TryRead(bytes)!;
        AwcStream parent = container.Streams.Single(s => s.IsMultiChannel);
        AwcStream row = Assert.Single(container.ChannelsOf(parent));

        // The row says stereo, and its samples (stated for both channels) count once per channel.
        Assert.Equal((2, 300u * 960), (row.Format!.Value.Channels, row.Format.Value.Samples));
        Assert.Equal(TimeSpan.FromSeconds(6), row.Format.Value.Duration);
        Assert.Equal(packets.Count, AwcContainer.Packets(awc, row)!.Count);

        using IPcmSource pcm = AwcAudio.Open(bytes, container, row);
        float[] all = ReadAll(pcm, pcm.Length);
        // Straight through: no jump where one superblock ends and the next begins.
        double largest = 0;
        for (int i = 2 * 1920; i < all.Length; i += 2)
        {
            largest = Math.Max(largest, Math.Abs(all[i] - all[i - 2]));
        }

        Assert.True(largest < 0.2, $"largest step {largest}");
        long at = pcm.Length * 3 / 4;
        pcm.Seek(at);
        float[] sought = ReadAll(pcm, 2048);
        // Exactly there: one or two frames either way matches worse. (The level differs a little
        // while the decoder settles after the 80 ms it starts early.)
        double[] errors = [.. Enumerable.Range(-2, 5).Select(lag => RelativeError(sought, all.AsSpan((int)((at + lag) * 2), 4096)))];
        Assert.Equal(errors.Min(), errors[2]);
        Assert.True(errors[2] < 0.15, $"seek error {errors[2]:P2}");

        // The parent plays its rows together: here one stereo row.
        using IPcmSource together = AwcAudio.Open(bytes, container, parent);
        Assert.Equal((2, pcm.Length), (together.Channels, together.Length));
    }

    [Fact]
    public void Wav_files_get_a_plain_header_up_to_two_channels_and_an_extensible_one_beyond()
    {
        byte[] stereo = WavWriter.Header(2, 48000, 400);
        Assert.Equal(44, stereo.Length);
        Assert.Equal((1, 2, 48000u, 4), (BinaryPrimitives.ReadUInt16LittleEndian(stereo.AsSpan(20)), BinaryPrimitives.ReadUInt16LittleEndian(stereo.AsSpan(22)), BinaryPrimitives.ReadUInt32LittleEndian(stereo.AsSpan(24)), (int)BinaryPrimitives.ReadUInt16LittleEndian(stereo.AsSpan(32))));
        Assert.Equal(436u, BinaryPrimitives.ReadUInt32LittleEndian(stereo.AsSpan(4)));
        byte[] six = WavWriter.Header(6, 48000, 1200);
        Assert.Equal(68, six.Length);
        Assert.Equal(0xFFFE, BinaryPrimitives.ReadUInt16LittleEndian(six.AsSpan(20)));
        Assert.Equal("data", Encoding.ASCII.GetString(six, 60, 4));
        Assert.Equal((short)32767, WavWriter.ToInt16(2f));
        Assert.Equal((short)-16384, WavWriter.ToInt16(-0.5f));
    }

    [Fact]
    public void Exporting_writes_wav_decoded_and_ogg_as_stored()
    {
        byte[] awc = PlainAwc(0x0222_3333, EncodeTone(50, 2), channels: 2);
        var bytes = new MemoryByteSource(awc);
        AwcContainer container = AwcContainer.TryRead(bytes)!;
        AwcStream stream = container.Streams.Single();
        Assert.Equal(AudioFileFormat.Ogg, AudioExport.Effective(container, stream, AudioFileFormat.Ogg));

        string wav = AudioExport.Write(bytes, container, stream, AudioFileFormat.Wav, extension => Path.Combine(_directory, "tone" + extension))!;
        byte[] file = File.ReadAllBytes(wav);
        Assert.EndsWith(".wav", wav);
        Assert.Equal(44 + (50 * 960 * 2 * 2), file.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(file, 0, 4));
        Assert.Contains(file.AsSpan(1000, 8000).ToArray(), b => b != 0);

        string ogg = AudioExport.Write(bytes, container, stream, AudioFileFormat.Ogg, extension => Path.Combine(_directory, "tone" + extension))!;
        Assert.Equal("OggS", Encoding.ASCII.GetString(File.ReadAllBytes(ogg), 0, 4));
    }

    [Fact]
    public void Xma2_streams_play_and_export_as_wav_or_as_stored()
    {
        // 60 frames of 512 samples, less the 576 the decoder delays by and some end padding.
        byte[] data = XmaTests.SyntheticStream(60, seed: 9);
        const uint Samples = (60 * 512) - 576 - 200;
        byte[] format = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(format, Samples);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(8), 32000);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(12), Samples);
        format[28] = AwcAudio.XmaCodec;
        format[29] = 1;
        byte[] awc = Container([(0x0333_4444, [(AwcContainer.FormatChunk, format), (AwcContainer.DataChunk, data)])]);
        var bytes = new MemoryByteSource(awc);
        AwcContainer container = AwcContainer.TryRead(bytes)!;
        AwcStream stream = container.Streams.Single();
        Assert.Null(AwcAudio.Unsupported(container, stream));
        Assert.Equal(AudioFileFormat.Wav, AudioExport.Effective(container, stream, AudioFileFormat.Wav));
        Assert.Equal(AudioFileFormat.Xma, AudioExport.Effective(container, stream, AudioFileFormat.Xma));
        Assert.Equal(AudioFileFormat.Xma, AudioExport.Effective(container, stream, AudioFileFormat.Ogg)); // entry export keeps it as stored

        using (IPcmSource pcm = AwcAudio.Open(bytes, container, stream))
        {
            Assert.Equal((1, 32000, (long)Samples), (pcm.Channels, pcm.SampleRate, pcm.Length));
            float[] all = ReadAll(pcm, pcm.Length);
            Assert.All(all, sample => Assert.True(float.IsFinite(sample)));
        }

        using var wav = new MemoryStream();
        AudioExport.Write(wav, bytes, container, stream, AudioFileFormat.Wav);
        Assert.Equal(44 + (Samples * 2), wav.Length);

        using var output = new MemoryStream();
        AudioExport.Write(output, bytes, container, stream, AudioFileFormat.Xma);
        byte[] file = output.ToArray();
        Assert.Equal(0x166, BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(20)));
        Assert.Equal(Samples, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(20 + 24)));
        Assert.Equal(4, file[20 + 49]);
        Assert.Equal(80 + (data.Length / XmaWriter.PacketSize * XmaWriter.PacketSize), file.Length);
    }

    [Fact]
    public void Markers_and_seek_tables_are_read_with_the_header()
    {
        byte[] markers = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(markers, Joaat.HashName("trackid"));
        BinaryPrimitives.WriteSingleLittleEndian(markers.AsSpan(4), 3402);
        BinaryPrimitives.WriteUInt32LittleEndian(markers.AsSpan(8), 48000);
        byte[] seek = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(seek.AsSpan(4), 13440);
        byte[] awc = Container([(0x0444_5555, [(AwcContainer.MarkersChunk, markers), (AwcContainer.SeekTableChunk, seek)])]);
        AwcContainer container = AwcContainer.TryRead(new MemoryByteSource(awc))!;
        AwcStream stream = container.Streams.Single();

        AwcMarker marker = container.Markers(stream)[0];
        Assert.Equal((Joaat.HashName("trackid"), 3402f, 48000u), (marker.Type, marker.FloatValue, marker.Sample));
        Assert.Equal([0u, 13440u], container.SeekTable(stream)!);
        // Reading only some kinds of small chunks leaves the others out.
        AwcContainer light = AwcContainer.TryRead(new MemoryByteSource(awc), [AwcContainer.StreamFormatChunk])!;
        Assert.Empty(light.Markers(light.Streams.Single()));
    }

    [Fact]
    public void A_superblock_directory_gives_each_channels_blocks_and_their_start_samples()
    {
        byte[] directory = new byte[AwcContainer.OpusBlock];
        for (int c = 0; c < 2; c++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(c * 24), 0xFFFF_FFFF);
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan((c * 24) + 4), (uint)(3 - c));
        }

        uint[] starts = [100, 200, 300, 400, 500];
        for (int i = 0; i < starts.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(48 + (i * 4)), starts[i]);
        }

        AwcSuperblock superblock = AwcSuperblock.TryRead(directory, 2)!;
        Assert.Equal((1, 4), superblock.Blocks(0));
        Assert.Equal((4, 6), superblock.Blocks(1));
        Assert.Equal([400u, 500u], superblock.BlockStarts(1));
        directory[24] = 0;
        Assert.Null(AwcSuperblock.TryRead(directory, 2));
    }

    [Fact]
    public void Audio_metadata_files_find_objects_by_name_and_follow_references()
    {
        // Objects: a title (type 12) and an artist (type 7); the reference table names the artist.
        byte[] artist = [7, 0, 0, 0, 0, .. "BURNA BOY\0"u8];
        byte[] title = new byte[16];
        title[0] = 12;
        var objects = new MemoryStream();
        objects.Write(BitConverter.GetBytes(AudioMetaFile.Magic));
        int titleAt = (int)objects.Position - 0;
        objects.Write(title);
        int artistAt = (int)objects.Position;
        objects.Write(artist);
        byte[] body = objects.ToArray();
        var file = new MemoryStream();
        file.Write(BitConverter.GetBytes(26u));
        file.Write(BitConverter.GetBytes((uint)body.Length));
        file.Write(body);
        file.Write(BitConverter.GetBytes(0u)); // two empty blocks
        file.Write(BitConverter.GetBytes(0u));
        file.Write(BitConverter.GetBytes(2u)); // the index
        foreach ((uint hash, int at) in new[] { (0x1111u, titleAt), (0x2222u, artistAt) })
        {
            file.Write(BitConverter.GetBytes(hash));
            file.Write(BitConverter.GetBytes((uint)at));
        }

        file.Write(new byte[12]); // three empty arrays
        file.Write(BitConverter.GetBytes(1u));
        file.Write(BitConverter.GetBytes(0x2222u));
        file.Write(BitConverter.GetBytes(4u));

        AudioMetaFile meta = AudioMetaFile.TryRead(file.ToArray())!;
        Assert.Equal(2, meta.Count);
        Assert.Equal(12, meta.Get(0x1111)[0]);
        Assert.Equal(artist.Length, meta.Get(0x2222).Length);
        Assert.Equal(0x2222u, meta.HashAt(0));
        Assert.Null(meta.HashAt(1));
        Assert.Equal(7, meta.Follow(0)[0]);
        Assert.Null(AudioMetaFile.TryRead(new byte[64]));
    }

    [Fact]
    public void Text_tables_map_label_hashes_to_strings_even_past_1280_bytes_of_strings()
    {
        // 120 strings of 15 bytes: rows past 0x500 bytes have pointers that look flat (0x5xx00002).
        string[] strings = [.. Enumerable.Range(0, 120).Select(i => $"str {i:000} abcdef")];
        var heap = new MemoryStream();
        var rows = new MemoryStream();
        foreach (string text in strings)
        {
            rows.Write(new byte[8]);
            rows.Write(BitConverter.GetBytes(((ulong)heap.Position << 20) | 2));
            heap.Write(Encoding.UTF8.GetBytes(text));
            heap.WriteByte(0);
        }

        // The keys: one group of 16 slots per 16 strings, slot i of group g holding string 16g + i.
        int groups = (strings.Length + 15) / 16;
        byte[] keys = new byte[groups * 272];
        for (int i = 0; i < strings.Length; i++)
        {
            uint key = Joaat.HashName($"label_{i}");
            int group = i / 16, slot = i % 16;
            keys[(group * 272) + slot] = (byte)(key & 0x7F);
            Span<byte> entry = keys.AsSpan((group * 272) + 16 + (slot * 16), 16);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, key);
            entry[8] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(entry[11..], (uint)i);
        }

        for (int i = strings.Length; i < groups * 16; i++)
        {
            keys[((i / 16) * 272) + (i % 16)] = 0x80;
        }

        var document = new MetaDocument("0DRP", [], [],
            [new MetaBlock(1, TextTable.RowsType, rows.ToArray()), new MetaBlock(2, MetaTypes.StringHeap, heap.ToArray()), new MetaBlock(3, TextTable.KeysType, keys)],
            rootBlock: 1);
        Assert.True(heap.Length > 0x700);

        Assert.Equal(strings, TextTable.TryRead(document));
        Dictionary<uint, string> keyed = TextTable.TryReadKeyed(document)!;
        Assert.Equal(strings.Length, keyed.Count);
        Assert.Equal(strings[100], keyed[Joaat.HashName("label_100")]);
    }

    [Fact]
    public void Song_names_come_from_numbered_labels_and_read_well()
    {
        var text = new Dictionary<uint, string>
        {
            [Joaat.HashName("3402s")] = "~fo|FontName=$font7~Adventure of a Lifetime~fo~",
            [Joaat.HashName("3402a")] = "COLDPLAY",
            [Joaat.HashName("6110s")] = "Handcuffs",
        };

        Dictionary<int, (string Artist, string Title)> songs = AudioNames.Songs(text);
        Assert.Equal(("Coldplay", "Adventure of a Lifetime"), songs[3402]);
        Assert.Equal((string.Empty, "Handcuffs"), songs[6110]);
        Assert.Equal("Ariana Grande ft. Zedd", AudioNames.Readable("ARIANA GRANDE FT. ZEDD"));
        Assert.Equal("DJ Khaled", AudioNames.Readable("DJ KHALED"));
        Assert.Equal("Already mixed Case", AudioNames.Readable("Already mixed Case"));
        Assert.Equal("Dont Chart", AudioNames.Pretty("DONT_CHART"));
        Assert.Equal("Flash FM, ident", new AudioName(string.Empty, Station: "Flash FM", Category: "ident").Display);
        Assert.Equal("Coldplay – Yellow", new AudioName("Yellow", "Coldplay").Display);
    }

    [Fact]
    public void Names_round_trip_through_the_cache_file()
    {
        var names = new AudioNames
        {
            Streams = { [0x0041_DE25] = new AudioName("Handcuffs", "Aminé", "Flash FM", "music", "song table") },
            Containers = { [0x1981_3C000] = "Aminé – Handcuffs" },
            Stations = [new RadioStation(1, "Flash FM", [new RadioTrack(0x0041_DE25, 0x1981_3C000, "music", new AudioName("Handcuffs", "Aminé"), 0, [])])],
        };
        string path = Path.Combine(_directory, "names.json");
        names.Save(path);

        AudioNames loaded = AudioNames.Load(path)!;
        Assert.Equal("Aminé – Handcuffs", loaded.Find(0x0041_DE25)!.Display);
        Assert.Equal("Aminé – Handcuffs", loaded.Containers[0x1981_3C000]);
        Assert.Equal("Flash FM", loaded.Stations.Single().Name);
        File.WriteAllText(path, "{}");
        Assert.Null(AudioNames.Load(path));
    }

    [Fact]
    public void Several_channels_mix_to_stereo_in_pairs()
    {
        Assert.Equal([1f, 1f], AudioPlayer.DefaultMix(1));
        Assert.Equal([1f, 0f, 0f, 1f], AudioPlayer.DefaultMix(2));
        float[] four = AudioPlayer.DefaultMix(4);
        Assert.Equal(four[0], four[3], 3);
        Assert.Equal(0f, four[1]);
        Assert.True(four[0] < 1);
    }

    [Fact]
    public async Task The_media_tab_names_rows_exports_wav_and_offers_the_radio()
    {
        byte[] awc = PlainAwc(0x0555_6666, EncodeTone(40, 1), channels: 1);
        var source = new MemoryByteSource(TestData.Concat(new byte[16], awc, new byte[(16 - (awc.Length % 16)) % 16]));
        ArchiveIndex index = CarvingScanner.Scan(source);
        ArchiveEntry entry = index.Entries.Single(e => e.Kind == FileKind.Audio);
        var media = new MediaPreviewViewModel();
        await media.ShowAsync(source, entry);
        Assert.Equal("0x05556666", media.SelectedStream!.Name);
        Assert.True(media.CanExportWav);
        Assert.False(media.CanExportXma);

        media.Names = new AudioNames
        {
            Streams = { [0x0555_6666] = new AudioName("Test Song", "Test Artist", "Test FM", "music") },
            Stations = [new RadioStation(7, "Test FM", [new RadioTrack(0x0555_6666, entry.Offset, "music", new AudioName("Test Song", "Test Artist"), 0, [])])],
        };
        Assert.Equal(("Test Artist – Test Song", "Test FM"), (media.SelectedStream!.Name, media.SelectedStream.Detail));
        Assert.Equal("Test Artist – Test Song_0x05556666", media.ExportName());

        string path = (await media.ExportSelectedAsync(Path.Combine(_directory, "song.wav"), AudioFileFormat.Wav))!;
        Assert.Equal(44 + (40 * 960 * 2), new FileInfo(path).Length);

        Assert.False(media.HasRadio);
        media.SetRadioArchive(source, index);
        Assert.True(media.HasRadio);
        Assert.Equal("Test FM", media.SelectedStation!.Name);
        Assert.Equal("Test Artist – Test Song", media.StationTracks.Single().Title);
    }
}
