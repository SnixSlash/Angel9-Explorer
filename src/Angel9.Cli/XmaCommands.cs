using System.CommandLine;
using System.Diagnostics;
using System.Numerics;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Media;
using Angel9.Formats.Media.Xma;
using Angel9.Formats.Naming;

/// <summary>
/// <c>angel9 audio xma</c>: decodes the XMA2 streams of audio.rpf and checks what can be checked
/// without a reference decoder: that every frame's coding ends where its length says, that packet
/// headers and seek tables agree with the frames, that the output looks like speech, and that
/// seeking gives what decoding straight through gives.
/// </summary>
internal static class XmaCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;
    private const int XmaCodec = 5;

    public static Command BuildCheck(CancellationToken cancellationToken)
    {
        var archive = new Argument<FileInfo>("archive") { Description = "The archive holding AWC containers (audio.rpf)." }.AcceptExistingOnly();
        var sample = new Option<int>("--sample") { Description = "Check only this many XMA2 streams, spread over the archive (0: all).", DefaultValueFactory = _ => 0 };
        var wav = new Option<DirectoryInfo?>("--wav") { Description = "Also write some decoded streams as WAV files to this folder." };
        var count = new Option<int>("--count") { Description = "How many streams --wav writes, spread over those checked.", DefaultValueFactory = _ => 6 };
        var command = new Command("xma", "Decode the XMA2 streams and check frame bits, packet headers, seek tables, sample counts, output levels and seeking.") { archive, sample, wav, count };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            var scanning = new ConsoleProgress<CarveProgress>(p => $"Scanning: {(p.Length == 0 ? 100 : 100 * p.Position / p.Length)}%");
            ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), progress: scanning, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
            scanning.Clear();

            var streams = new List<Item>();
            foreach (ArchiveEntry entry in index.Entries.Where(e => e.Kind == FileKind.Audio))
            {
                if (AwcContainer.TryRead(StoredMedia.Bytes(source, entry)) is not { } awc)
                {
                    continue;
                }

                foreach (AwcStream stream in awc.Streams)
                {
                    if (stream.Format is { Codec: XmaCodec } format && stream.Data is { } data)
                    {
                        streams.Add(new Item(entry, stream.Id, format, data, awc.SeekTable(stream)));
                    }
                }
            }

            int wanted = parseResult.GetValue(sample);
            Item[] picked = wanted > 0 && wanted < streams.Count
                ? [.. Enumerable.Range(0, wanted).Select(i => streams[(int)((long)i * streams.Count / wanted)])]
                : [.. streams];
            Console.WriteLine($"{streams.Count:N0} XMA2 streams in {streams.Select(s => s.Entry.Offset).Distinct().Count():N0} containers; checking {picked.Length:N0}…");

            var check = new XmaCheck();
            int done = 0;
            var progress = new ConsoleProgress<int>(n => $"Checked {n:N0} of {picked.Length:N0}");
            var clock = Stopwatch.StartNew();
            Parallel.ForEach(picked, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Min(12, Environment.ProcessorCount) }, item =>
            {
                try
                {
                    check.Run(StoredMedia.Bytes(source, item.Entry), item);
                }
                catch (InvalidDataException ex)
                {
                    check.Fail($"0x{item.Entry.Offset:X} {item.Id:X8}: {ex.Message}");
                }

                int n = Interlocked.Increment(ref done);
                if (n % 50 == 0)
                {
                    progress.Report(n);
                }
            });
            progress.Clear();
            check.Print(clock.Elapsed);

            if (parseResult.GetValue(wav) is { } folder)
            {
                WriteWavs(source, picked, folder, Math.Max(1, parseResult.GetValue(count)));
            }

            return check.Failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static void WriteWavs(FileByteSource source, Item[] items, DirectoryInfo folder, int count)
    {
        folder.Create();
        count = Math.Min(count, items.Length);
        Console.WriteLine();
        Console.WriteLine($"WAV files in {folder.FullName}:");
        for (int i = 0; i < count; i++)
        {
            Item item = items[(int)((long)i * items.Length / count)];
            IByteSource container = StoredMedia.Bytes(source, item.Entry);
            using IPcmSource pcm = Open(container, item);
            string path = Path.Combine(folder.FullName, $"{item.Entry.Offset:X}_{item.Id:X8}.wav");
            using (FileStream file = File.Create(path))
            {
                WavWriter.Write(file, pcm);
            }

            float[] samples = DecodeAll(pcm);
            Levels levels = Levels.Measure(samples, pcm.SampleRate, 0);
            Console.WriteLine($"  {Path.GetFileName(path)}: {pcm.Length / (double)pcm.SampleRate:F2} s at {pcm.SampleRate:N0} Hz, peak {Db(levels.Peak):F1} dBFS, RMS {Db(levels.Rms):F1} dBFS, "
                + $"{levels.LowShare:P1} of energy below 4 kHz, {levels.Silence:P0} silent (20 ms windows under -60 dBFS)");
        }
    }

    private static IPcmSource Open(IByteSource container, Item item) =>
        Xma2Audio.Open(new SliceByteSource(container, item.Data.Offset, item.Data.Size), Math.Max(1, item.Format.Channels), item.Format.SampleRate, item.Format.Samples, item.SeekTable);

    private static float[] DecodeAll(IPcmSource pcm)
    {
        float[] samples = new float[pcm.Length * pcm.Channels];
        pcm.Seek(0);
        int at = 0;
        while (at < samples.Length)
        {
            int read = pcm.Read(samples.AsSpan(at));
            if (read == 0)
            {
                break;
            }

            at += read * pcm.Channels;
        }

        return samples;
    }

    private static double Db(double value) => value > 0 ? 20 * Math.Log10(value) : -200;

    private static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Stopped.");
            return ExitPartial;
        }
    }

    private sealed record Item(ArchiveEntry Entry, uint Id, AwcFormat Format, AwcChunk Data, uint[]? SeekTable);

    /// <summary>Levels of one decoded stream: peak and RMS, the share of energy below 4 kHz, the share of silent windows, and how the signal moves at frame joins.</summary>
    private sealed record Levels(double Peak, double Rms, double LowShare, double HighShare, double Silence, int NonFinite, int Clipped,
        double JumpAtJoin, double JumpAtBlock, double JumpElsewhere, double BendAtJoin, double BendAtBlock, double BendElsewhere)
    {
        /// <param name="samples">Mono samples (the first channel is used for more).</param>
        /// <param name="offset">Decoded samples before output sample 0, so frame joins can be found.</param>
        public static Levels Measure(float[] samples, int rate, int offset)
        {
            int nonFinite = 0, clipped = 0;
            double peak = 0, sum = 0;
            foreach (float s in samples)
            {
                if (!float.IsFinite(s))
                {
                    nonFinite++;
                    continue;
                }

                peak = Math.Max(peak, Math.Abs(s));
                sum += (double)s * s;
                if (Math.Abs(s) > 1)
                {
                    clipped++;
                }
            }

            double rms = samples.Length > 0 ? Math.Sqrt(sum / samples.Length) : 0;

            // Steps and bends (first and second differences) where frames' outputs meet, where
            // frames' blocks meet (256 later), and elsewhere: a wrong overlap shows at the joins.
            double[] jump = new double[3], bend = new double[3];
            long[] counted = new long[3];
            for (int n = 2; n < samples.Length; n++)
            {
                int phase = (n + offset) % Xma2Audio.FrameSamples;
                int kind = phase == 0 ? 0 : phase == Xma2Audio.FrameSamples / 2 ? 1 : 2;
                jump[kind] += Math.Abs(samples[n] - samples[n - 1]);
                bend[kind] += Math.Abs(samples[n] - (2 * samples[n - 1]) + samples[n - 2]);
                counted[kind]++;
            }

            for (int k = 0; k < 3; k++)
            {
                jump[k] /= Math.Max(1, counted[k]);
                bend[k] /= Math.Max(1, counted[k]);
            }

            // Spectrum over 1024-sample Hann windows.
            const int size = 1024;
            double low = 0, high = 0, all = 0;
            var spectrum = new Complex[size];
            for (int at = 0; at + size <= samples.Length; at += size)
            {
                for (int i = 0; i < size; i++)
                {
                    double w = 0.5 - (0.5 * Math.Cos(2 * Math.PI * i / size));
                    spectrum[i] = new Complex(samples[at + i] * w, 0);
                }

                Fft(spectrum);
                for (int k = 1; k < size / 2; k++)
                {
                    double power = spectrum[k].Magnitude * spectrum[k].Magnitude;
                    double hz = k * (double)rate / size;
                    all += power;
                    if (hz < 4000)
                    {
                        low += power;
                    }
                    else if (hz >= 8000)
                    {
                        high += power;
                    }
                }
            }

            // Silence: 20 ms windows under -60 dBFS.
            int window = Math.Max(1, rate / 50);
            int windows = 0, silent = 0;
            for (int at = 0; at + window <= samples.Length; at += window)
            {
                double e = 0;
                for (int i = 0; i < window; i++)
                {
                    e += (double)samples[at + i] * samples[at + i];
                }

                windows++;
                if (Math.Sqrt(e / window) < 0.001)
                {
                    silent++;
                }
            }

            return new Levels(peak, rms, all > 0 ? low / all : 0, all > 0 ? high / all : 0, windows > 0 ? silent / (double)windows : 0, nonFinite, clipped,
                jump[0], jump[1], jump[2], bend[0], bend[1], bend[2]);
        }

        private static void Fft(Complex[] x)
        {
            int n = x.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                {
                    j ^= bit;
                }

                j ^= bit;
                if (i < j)
                {
                    (x[i], x[j]) = (x[j], x[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / len);
                for (int i = 0; i < n; i += len)
                {
                    Complex w = Complex.One;
                    for (int k = 0; k < len / 2; k++)
                    {
                        Complex a = x[i + k], b = x[i + k + (len / 2)] * w;
                        x[i + k] = a + b;
                        x[i + k + (len / 2)] = a - b;
                        w *= step;
                    }
                }
            }
        }
    }

    /// <summary>Figures over many streams, gathered from several threads.</summary>
    private sealed class XmaCheck
    {
        private static readonly double[] SeekPoints = [0.0, 0.137, 0.5, 0.731, 0.999];

        private readonly Lock _gate = new();
        private readonly List<string> _failures = [];
        private readonly SortedDictionary<int, int> _spare = [];
        private readonly SortedDictionary<int, int> _metadata = [];
        private readonly SortedDictionary<long, int> _extra = [];        // frames × 512 − stated samples
        private readonly SortedDictionary<string, int> _skips = [];      // start/end skip patterns
        private readonly SortedDictionary<long, int> _skipBalance = [];  // frames × 512 − start − end − stated
        private readonly SortedDictionary<long, int> _tableEnd = [];     // seek table end − stated samples
        private readonly SortedDictionary<int, int> _tableSizes = [];    // entries − packets
        private readonly SortedDictionary<long, int> _startSkips = [];   // first start skip (0: none)
        private readonly SortedDictionary<long, int> _endSkips = [];     // last end skip (0: none)
        private readonly List<Levels> _levels = [];
        private readonly List<string> _oddRates = [];
        private long _streams, _packets, _frames, _subframes, _lengthMismatches, _frameErrors, _overflows, _lastInPacket, _oddPadding, _spanning;
        private long _countMismatches, _offsetMismatches, _skipping, _afterEnd, _tables, _tableMismatches;
        private long _short, _padded, _seeks, _seekExact;
        private double _seekMax, _seekSquares;
        private long _seekSamples;
        private double _audioSeconds, _decodeSeconds;

        public int Failed => _failures.Count;

        public void Fail(string message)
        {
            lock (_gate)
            {
                _failures.Add(message);
            }
        }

        public void Run(IByteSource container, Item item)
        {
            var data = new SliceByteSource(container, item.Data.Offset, item.Data.Size);
            int channels = Math.Max(1, item.Format.Channels);
            int rate = item.Format.SampleRate;
            XmaInspection inspection = Xma2Audio.Inspect(data, channels, rate, item.SeekTable);
            string? odd = null;
            if (rate != 32000)
            {
                XmaInspection other = Xma2Audio.Inspect(data, channels, rate, item.SeekTable, bandRate: 32000);
                odd = $"0x{item.Entry.Offset:X} {item.Id:X8} at {rate:N0} Hz: {inspection.LengthMismatches + inspection.FrameErrors} bad frames of {inspection.Frames} with 44.1 kHz bands, "
                    + $"{other.LengthMismatches + other.FrameErrors} with 32 kHz bands";
            }

            // Decode straight through, timed, then measure the output.
            var timer = Stopwatch.StartNew();
            using IPcmSource pcm = Open(container, item);
            float[] samples = DecodeAll(pcm);
            timer.Stop();
            float[] mono = channels == 1 ? samples : [.. Enumerable.Range(0, (int)pcm.Length).Select(i => samples[i * channels])];
            Levels levels = Levels.Measure(mono, rate, Xma2Audio.Delay);

            // Seek to a few places and compare with the straight decode.
            int seeks = 0, exact = 0;
            double max = 0, squares = 0;
            long compared = 0;
            float[] buffer = new float[4096 * channels];
            foreach (double point in SeekPoints)
            {
                long target = Math.Min(pcm.Length - 1, (long)(point * pcm.Length));
                if (target < 0)
                {
                    continue;
                }

                pcm.Seek(target);
                int read = pcm.Read(buffer);
                double worst = 0;
                for (int i = 0; i < read * channels; i++)
                {
                    double d = Math.Abs(buffer[i] - samples[(target * channels) + i]);
                    worst = Math.Max(worst, d);
                    squares += d * d;
                }

                compared += read * channels;
                max = Math.Max(max, worst);
                seeks++;
                if (worst == 0)
                {
                    exact++;
                }
            }

            string skipPattern = $"start skip in {Where(inspection.StartSkips, inspection.Frames)}, end skip in {Where(inspection.EndSkips, inspection.Frames)}";
            int start = inspection.StartSkips.Count > 0 ? inspection.StartSkips[0].Samples : 0;
            int end = inspection.EndSkips.Count > 0 ? inspection.EndSkips[^1].Samples : 0;
            long stated = item.Format.Samples;
            long decodable = ((inspection.Frames + 1L) * Xma2Audio.FrameSamples) - Xma2Audio.Delay;
            lock (_gate)
            {
                _streams++;
                _packets += inspection.Packets;
                _frames += inspection.Frames;
                _subframes += inspection.Subframes;
                _lengthMismatches += inspection.LengthMismatches;
                _frameErrors += inspection.FrameErrors;
                if (inspection.FirstError is { } error)
                {
                    _failures.Add($"0x{item.Entry.Offset:X} {item.Id:X8}: {error}");
                }

                _overflows += inspection.Overflows;
                _lastInPacket += inspection.LastInPacket;
                _oddPadding += inspection.OddPadding;
                _spanning += inspection.SpanningFrames;
                _countMismatches += inspection.FrameCountMismatches;
                _offsetMismatches += inspection.OffsetMismatches;
                _skipping += inspection.SkippingPackets;
                _afterEnd += inspection.PacketsAfterEnd;
                foreach ((int spare, int n) in inspection.Spare)
                {
                    _spare[spare] = _spare.GetValueOrDefault(spare) + n;
                }

                foreach ((int value, int n) in inspection.Metadata)
                {
                    _metadata[value] = _metadata.GetValueOrDefault(value) + n;
                }

                if (inspection.SeekTableChecked)
                {
                    _tables++;
                    _tableMismatches += inspection.SeekTableMismatches;
                    int extraEntries = inspection.SeekTableEntries - inspection.Packets;
                    _tableSizes[extraEntries] = _tableSizes.GetValueOrDefault(extraEntries) + 1;
                    if (inspection.SeekTableEnd is { } tableEnd)
                    {
                        Bump(_tableEnd, tableEnd - stated);
                    }
                }

                long extra = ((long)inspection.Frames * Xma2Audio.FrameSamples) - stated;
                Bump(_extra, extra);
                Bump(_skipBalance, extra - start - end);
                _skips[skipPattern] = _skips.GetValueOrDefault(skipPattern) + 1;
                Bump(_startSkips, start);
                Bump(_endSkips, end);
                if (decodable < stated)
                {
                    _short++;
                    _padded += stated - decodable;
                }
                _levels.Add(levels);
                if (odd is not null)
                {
                    _oddRates.Add(odd);
                }

                _seeks += seeks;
                _seekExact += exact;
                _seekMax = Math.Max(_seekMax, max);
                _seekSquares += squares;
                _seekSamples += compared;
                _audioSeconds += pcm.Length / (double)rate;
                _decodeSeconds += timer.Elapsed.TotalSeconds;
            }

        }

        /// <summary>Which frames carry a skip field: first, last, or others.</summary>
        private static string Where(List<(int Frame, int Samples)> skips, int frames) =>
            skips.Count == 0 ? "no frame" : string.Join("+", skips.Select(s => s.Frame == 0 ? "first" : s.Frame == frames - 1 ? "last" : "middle"));

        private static void Bump(SortedDictionary<long, int> counts, long key) => counts[key] = counts.GetValueOrDefault(key) + 1;

        public void Print(TimeSpan elapsed)
        {
            Console.WriteLine($"Checked {_streams:N0} streams in {elapsed.TotalSeconds:F1} s: {_packets:N0} packets, {_frames:N0} frames, {_subframes:N0} subframes, {_audioSeconds / 60:F1} minutes of audio.");
            Console.WriteLine();
            Console.WriteLine("1. Bits per frame");
            Console.WriteLine($"   frames whose coding does not end 2 bits before their stated length: {_lengthMismatches:N0} of {_frames:N0}; frames rejected: {_frameErrors:N0}; coefficient runs past a block: {_overflows:N0}");
            Console.WriteLine($"   bits left after the last subframe: {string.Join(", ", _spare.Select(p => $"{p.Key}: {p.Value:N0}"))}");
            Console.WriteLine();
            Console.WriteLine("2. Packets");
            Console.WriteLine($"   header frame count ≠ frames starting in the packet: {_countMismatches:N0}; first-frame offset ≠ where the first frame starts: {_offsetMismatches:N0}");
            Console.WriteLine($"   frames continuing into the next packet: {_spanning:N0}; packets with a skip count: {_skipping:N0}; packets after the last frame: {_afterEnd:N0}");
            Console.WriteLine($"   metadata field: {string.Join(", ", _metadata.Select(p => $"{p.Key}: {p.Value:N0}"))}");
            Console.WriteLine($"   frames whose trailer bit says none follows in their packet: {_lastInPacket:N0} (packets: {_packets:N0}); packets not padded with ones after it: {_oddPadding:N0}");
            Console.WriteLine();
            Console.WriteLine("3. Sample counts");
            Console.WriteLine($"   frames × 512 − stated samples: {Histogram(_extra)}");
            Console.WriteLine($"   … − first frame's start skip − last end skip: {Histogram(_skipBalance)}");
            Console.WriteLine($"   skip fields: {string.Join("; ", _skips.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key}: {p.Value:N0}"))}");
            Console.WriteLine($"   start skip values: {Histogram(_startSkips)}");
            Console.WriteLine($"   end skip values: {Histogram(_endSkips)}");
            Console.WriteLine($"   streams whose frames (+ the flushed tail, − {Xma2Audio.Delay} delay) fall short of the stated count: {_short:N0}, by {_padded:N0} samples in all (padded with silence)");
            Console.WriteLine();
            Console.WriteLine("4. Seek tables");
            Console.WriteLine($"   {_tables:N0} streams have one; packets whose entry ≠ 512 × their first frame's index: {_tableMismatches:N0}");
            Console.WriteLine($"   entries − packets: {string.Join(", ", _tableSizes.Select(p => $"{p.Key}: {p.Value:N0} streams"))}; end entry − stated samples: {Histogram(_tableEnd)}");
            Console.WriteLine();
            Console.WriteLine("5. Output");
            Levels[] all = [.. _levels];
            Console.WriteLine($"   non-finite samples: {all.Sum(l => l.NonFinite):N0}; samples beyond ±1: {all.Sum(l => l.Clipped):N0} (in {all.Count(l => l.Clipped > 0):N0} streams)");
            Console.WriteLine($"   peak dBFS:            {Spread(all.Select(l => Db(l.Peak)))}");
            Console.WriteLine($"   RMS dBFS:             {Spread(all.Select(l => Db(l.Rms)))}");
            Console.WriteLine($"   energy below 4 kHz:   {Spread(all.Select(l => 100 * l.LowShare), "%")}");
            Console.WriteLine($"   energy above 8 kHz:   {Spread(all.Select(l => 100 * l.HighShare), "%")}");
            Console.WriteLine($"   silent 20 ms windows: {Spread(all.Select(l => 100 * l.Silence), "%")}");
            Console.WriteLine($"   step at frame-output joins ÷ step elsewhere: {Spread(all.Where(l => l.JumpElsewhere > 0).Select(l => l.JumpAtJoin / l.JumpElsewhere), string.Empty, "F3")}");
            Console.WriteLine($"   step at frame starts (256 later) ÷ elsewhere: {Spread(all.Where(l => l.JumpElsewhere > 0).Select(l => l.JumpAtBlock / l.JumpElsewhere), string.Empty, "F3")}");
            Console.WriteLine($"   bend at frame-output joins ÷ elsewhere:       {Spread(all.Where(l => l.BendElsewhere > 0).Select(l => l.BendAtJoin / l.BendElsewhere), string.Empty, "F3")}");
            Console.WriteLine($"   bend at frame starts ÷ elsewhere:             {Spread(all.Where(l => l.BendElsewhere > 0).Select(l => l.BendAtBlock / l.BendElsewhere), string.Empty, "F3")}");
            Console.WriteLine();
            Console.WriteLine("6. Seeking");
            Console.WriteLine($"   {_seeks:N0} seeks, 4,096 samples compared after each: {_seekExact:N0} identical to decoding straight through; max difference {_seekMax:G3}, RMS {Math.Sqrt(_seekSquares / Math.Max(1, _seekSamples)):G3}");
            Console.WriteLine();
            Console.WriteLine("7. Speed");
            Console.WriteLine($"   {_audioSeconds:N0} s of audio decoded in {_decodeSeconds:N1} s of thread time: {_audioSeconds / Math.Max(1e-9, _decodeSeconds):N0}× real time per thread");
            if (_oddRates.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("Streams not at 32,000 Hz:");
                foreach (string line in _oddRates.Order())
                {
                    Console.WriteLine($"   {line}");
                }
            }

            if (_failures.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"{_failures.Count:N0} problems; the first ones:");
                foreach (string failure in _failures.Take(20))
                {
                    Console.WriteLine($"   {failure}");
                }
            }
        }

        private static string Histogram(SortedDictionary<long, int> counts) =>
            counts.Count == 0 ? "none" : counts.Count <= 12
                ? string.Join(", ", counts.Select(p => $"{p.Key:N0}: {p.Value:N0}"))
                : $"{counts.Count:N0} values from {counts.Keys.First():N0} to {counts.Keys.Last():N0}; commonest " + string.Join(", ", counts.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key:N0}: {p.Value:N0}"));

        private static string Spread(IEnumerable<double> values, string unit = "", string format = "F1")
        {
            double[] v = [.. values.Order()];
            if (v.Length == 0)
            {
                return "none";
            }

            string At(double q) => v[(int)Math.Round(q * (v.Length - 1))].ToString(format, System.Globalization.CultureInfo.InvariantCulture) + unit;
            return $"min {At(0)}, 5% {At(0.05)}, median {At(0.5)}, 95% {At(0.95)}, max {At(1)}";
        }
    }
}
