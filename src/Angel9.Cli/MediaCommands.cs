using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Media;
using Angel9.Formats.Naming;

/// <summary>
/// <c>angel9 audio</c>: the AWC containers of audio.rpf: figures, a decoding check over the
/// archive, and export as WAV, Ogg Opus or XMA.
/// </summary>
internal static class MediaCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    public static IEnumerable<Command> Build(CancellationToken cancellationToken)
    {
        var audio = new Command("audio", "AWC audio containers (audio.rpf): figures, a decoding check, and export.");
        audio.Subcommands.Add(BuildStats(cancellationToken));
        audio.Subcommands.Add(BuildCheck(cancellationToken));
        audio.Subcommands.Add(BuildExport(cancellationToken));
        audio.Subcommands.Add(BuildNames(cancellationToken));
        audio.Subcommands.Add(XmaCommands.BuildCheck(cancellationToken));
        yield return audio;
    }

    private static Argument<FileInfo> ArchiveArgument() => new Argument<FileInfo>("archive") { Description = "The archive holding AWC containers (audio.rpf)." }.AcceptExistingOnly();

    private static Command BuildStats(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var command = new Command("stats", "Read every AWC container's header and count codecs, channels, rates, chunk types and markers.") { archive };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            ArchiveEntry[] entries = [.. index.Entries.Where(e => e.Kind == FileKind.Audio)];
            var clock = Stopwatch.StartNew();
            var stats = new AudioStats();
            Parallel.ForEach(entries, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, entry =>
            {
                if (AwcContainer.TryRead(StoredMedia.Bytes(source, entry)) is { } awc)
                {
                    stats.Add(awc);
                }
                else
                {
                    stats.Fail("the header does not read");
                }
            });
            stats.Print(entries.Length, clock.Elapsed);
            return stats.Failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildCheck(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var music = new Option<bool>("--music") { Description = "Check only the channels of multi-channel (streamed) sounds: music, podcasts, ambience." };
        var sample = new Option<int>("--sample") { Description = "Check only this many streams, spread over the archive (0: all).", DefaultValueFactory = _ => 2000 };
        var command = new Command("check", "Decode streams in full, compare their length with the stated one, and check that seeking gives what decoding straight through gives.") { archive, music, sample };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            var streams = new List<(ArchiveEntry Entry, uint Id)>();
            var containers = new ConcurrentDictionary<long, AwcContainer>();
            Parallel.ForEach(index.Entries.Where(e => e.Kind == FileKind.Audio), entry =>
            {
                if (AwcContainer.TryRead(StoredMedia.Bytes(source, entry)) is { } awc)
                {
                    containers[entry.Offset] = awc;
                }
            });
            foreach (ArchiveEntry entry in index.Entries.Where(e => containers.ContainsKey(e.Offset)))
            {
                AwcContainer awc = containers[entry.Offset];
                foreach (AwcStream stream in awc.Streams)
                {
                    bool channel = stream.Substream is not null;
                    if ((parseResult.GetValue(music) ? channel : !stream.IsMultiChannel) && AwcAudio.Unsupported(awc, stream) is null)
                    {
                        streams.Add((entry, stream.Id));
                    }
                }
            }

            int wanted = parseResult.GetValue(sample);
            (ArchiveEntry Entry, uint Id)[] picked = wanted > 0 && wanted < streams.Count
                ? [.. Enumerable.Range(0, wanted).Select(i => streams[(int)((long)i * streams.Count / wanted)])]
                : [.. streams];
            Console.WriteLine($"{streams.Count:N0} decodable streams; checking {picked.Length:N0}…");
            var clock = Stopwatch.StartNew();
            var check = new DecodeCheck();
            int done = 0;
            var progress = new ConsoleProgress<int>(n => $"Checked {n:N0} of {picked.Length:N0}");
            Parallel.ForEach(picked, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, item =>
            {
                AwcContainer awc = containers[item.Entry.Offset];
                AwcStream stream = awc.Streams.First(s => s.Id == item.Id && (s.Substream is not null || !s.IsMultiChannel));
                try
                {
                    check.Run(StoredMedia.Bytes(source, item.Entry), awc, stream, item.Entry.Offset);
                }
                catch (InvalidDataException ex)
                {
                    check.Fail(ex.Message, item.Entry.Offset, item.Id);
                }

                int n = Interlocked.Increment(ref done);
                if (n % 100 == 0)
                {
                    progress.Report(n);
                }
            });
            progress.Clear();
            check.Print(clock.Elapsed);
            return check.Failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildExport(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var offset = new Option<string>("--offset") { Description = "The container's offset in the archive (hex with 0x, or decimal), as `angel9 list` shows it.", Required = true };
        var id = new Option<string?>("--stream") { Description = "Only the stream with this id (8 hex digits); otherwise every stream." };
        var format = new Option<string>("--format") { Description = "wav (decoded), ogg (Opus packets as they are) or xma (XMA2 as it is). Streams that cannot be written that way are written the way they can.", DefaultValueFactory = _ => "wav" };
        var output = new Option<DirectoryInfo>("--out", "-o") { Description = "The folder to write to.", Required = true };
        var command = new Command("export", "Write a container's streams as WAV, Ogg Opus or XMA files named by stream id.") { archive, offset, id, format, output };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            long at = ParseNumber(parseResult.GetValue(offset)!);
            ArchiveEntry entry = index.Entries.FirstOrDefault(e => e.Offset == at && e.Kind == FileKind.Audio)
                ?? throw new InvalidDataException($"No AWC container starts at 0x{at:X}.");
            IByteSource bytes = StoredMedia.Bytes(source, entry);
            AwcContainer awc = AwcContainer.TryRead(bytes) ?? throw new InvalidDataException("The container's header does not read.");
            uint? only = parseResult.GetValue(id) is { } text ? uint.Parse(text.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;
            AudioFileFormat wantedFormat = parseResult.GetValue(format)?.ToLowerInvariant() switch
            {
                "ogg" or "opus" => AudioFileFormat.Ogg,
                "xma" => AudioFileFormat.Xma,
                _ => AudioFileFormat.Wav,
            };
            string folder = parseResult.GetValue(output)!.FullName;
            Directory.CreateDirectory(folder);
            int written = 0, failed = 0;
            foreach (AwcStream stream in awc.Streams.Where(s => only is null || s.Id == only))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (AudioExport.Write(bytes, awc, stream, wantedFormat, extension => Path.Combine(folder, $"{stream.Id:X8}{extension}")) is { } path)
                    {
                        Console.WriteLine(path);
                        written++;
                    }
                }
                catch (InvalidDataException ex)
                {
                    Console.Error.WriteLine($"{stream.Id:X8}: {ex.Message}");
                    failed++;
                }
            }

            Console.WriteLine($"{written:N0} files written, {failed:N0} failed.");
            return failed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildNames(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = ArchiveArgument();
        var list = new Option<bool>("--list") { Description = "Print every named stream (id, name, station, where the name came from)." };
        var stations = new Option<bool>("--stations") { Description = "Print the radio stations and their tracks." };
        var command = new Command("names", "Name the streams and containers from the audio config and data.rpf's text tables (data.rpf next to the archive), and say how many get a name.") { archive, list, stations };
        command.SetAction(parseResult => Guard(() =>
        {
            string path = parseResult.GetValue(archive)!.FullName;
            using var audio = new FileByteSource(path);
            ArchiveIndex audioIndex = Load(audio, cancellationToken);
            string dataPath = Path.Combine(Path.GetDirectoryName(path)!, "data.rpf");
            using FileByteSource? data = File.Exists(dataPath) ? new FileByteSource(dataPath) : null;
            ArchiveIndex? dataIndex = data is null ? null : Load(data, cancellationToken);
            if (data is null)
            {
                Console.Error.WriteLine("data.rpf is not next to the archive: stations and songs stay unnamed.");
            }

            var clock = Stopwatch.StartNew();
            var progress = new ConsoleProgress<string>(text => text);
            AudioNames names = AudioNames.Build(audio, audioIndex, data, dataIndex, progress, cancellationToken);
            progress.Clear();
            AudioNameStats stats = names.Stats!;
            Console.WriteLine($"Built in {clock.Elapsed.TotalSeconds:F1} s from {stats.TextTables:N0} text tables ({stats.Songs:N0} songs in the song table) and the audio config.");
            Console.WriteLine($"Channel rows of multi-channel streams (music, podcasts, ambience): {stats.RowsNamed:N0} of {stats.Rows:N0} rows named ({100.0 * stats.RowsNamed / Math.Max(1, stats.Rows):F1}%); {stats.ChannelRowsNamed:N0} of {stats.ChannelRows:N0} distinct ids. Rows with a title (not only a station and kind): {stats.RowsTitled:N0}.");
            Console.WriteLine($"All distinct stream ids: {stats.Named:N0} of {stats.Streams:N0} named. Containers labelled: {stats.ContainersNamed:N0} of {stats.Containers:N0}. Streams with TRACKID markers: {stats.TrackIdStreams:N0}. Stations: {stats.Stations}.");
            foreach (IGrouping<string, AudioName> source in names.Streams.Values.GroupBy(n => n.Source).OrderByDescending(g => g.Count()))
            {
                Console.WriteLine($"  from the {source.Key}: {source.Count():N0}");
            }

            if (parseResult.GetValue(stations))
            {
                foreach (RadioStation station in names.Stations)
                {
                    Console.WriteLine($"{station.Name}: {station.Tracks.Count} tracks");
                    foreach (RadioTrack track in station.Tracks)
                    {
                        Console.WriteLine($"  {track.Category,-16} {track.Stream:X8} @0x{track.Container:X}  {track.Name.Display}{(track.Mix.Count > 0 ? $" ({track.Mix.Count} songs)" : string.Empty)}");
                    }
                }
            }

            if (parseResult.GetValue(list))
            {
                foreach ((uint id, AudioName name) in names.Streams.OrderBy(p => p.Value.Station).ThenBy(p => p.Value.Display))
                {
                    Console.WriteLine($"{id:X8}\t{name.Display}\t{name.Station}\t{name.Category}\t{name.Source}");
                }
            }

            return ExitOk;
        }));
        return command;
    }

    private static long ParseNumber(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : long.Parse(text, CultureInfo.InvariantCulture);

    private static ArchiveIndex Load(FileByteSource source, CancellationToken cancellationToken)
    {
        var scanning = new ConsoleProgress<CarveProgress>(p => $"Scanning: {(p.Length == 0 ? 100 : 100 * p.Position / p.Length)}%");
        ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), progress: scanning, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
        scanning.Clear();
        return index;
    }

    private static void Count<TKey>(IDictionary<TKey, int> counts, TKey key)
        where TKey : notnull => counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;

    private static void Print<TKey>(string title, IDictionary<TKey, int> counts, int top = 24)
        where TKey : notnull
    {
        Console.WriteLine($"{title}:");
        foreach ((TKey key, int count) in counts.OrderByDescending(p => p.Value).Take(top))
        {
            Console.WriteLine($"  {key,-40} {count,10:N0}");
        }

        if (counts.Count > top)
        {
            Console.WriteLine($"  … {counts.Count - top:N0} more");
        }
    }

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

    /// <summary>Figures over many containers, gathered from several threads.</summary>
    private sealed class AudioStats
    {
        private static readonly uint TrackId = Joaat.HashName("trackid");

        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _codecs = [];
        private readonly Dictionary<string, int> _channelCodecs = [];
        private readonly Dictionary<string, int> _chunkTypes = [];
        private readonly Dictionary<string, int> _flags = [];
        private readonly Dictionary<string, int> _events = [];
        private readonly Dictionary<string, int> _channels = [];
        private readonly Dictionary<string, int> _failures = [];
        private readonly HashSet<uint> _ids = [];
        private long _streams;
        private long _multiChannelContainers;
        private long _channelRows;
        private long _trackIdStreams;
        private long _mixStreams;

        public int Failed { get; private set; }

        public void Add(AwcContainer awc)
        {
            lock (_gate)
            {
                Count(_flags, $"0x{awc.Flags:X8}");
                bool multi = false;
                foreach (AwcStream stream in awc.Streams)
                {
                    _streams++;
                    _ids.Add(stream.Id);
                    foreach (AwcChunk chunk in stream.Chunks)
                    {
                        Count(_chunkTypes, $"0x{chunk.Type:X2}");
                    }

                    if (stream.Substream is not null)
                    {
                        _channelRows++;
                        Count(_channelCodecs, $"{stream.Format?.CodecName ?? "none"}, {stream.Format?.Channels} ch");
                    }
                    else if (stream.Format is { } format)
                    {
                        Count(_codecs, format.CodecName);
                        Count(_channels, format.Channels.ToString(CultureInfo.InvariantCulture));
                    }

                    if (stream.IsMultiChannel)
                    {
                        multi = true;
                        Count(_channels, $"multi-channel, {awc.ChannelsOf(stream).Count} rows");
                    }

                    IReadOnlyList<AwcMarker> markers = awc.Markers(stream);
                    foreach (AwcMarker marker in markers)
                    {
                        Count(_events, $"0x{marker.Type:X8}");
                    }

                    var tracks = markers.Where(m => m.Type == TrackId).Select(m => m.FloatValue).Distinct().ToList();
                    _trackIdStreams += tracks.Count > 0 ? 1 : 0;
                    _mixStreams += tracks.Count > 1 ? 1 : 0;
                }

                _multiChannelContainers += multi ? 1 : 0;
            }
        }

        public void Fail(string message)
        {
            lock (_gate)
            {
                Failed++;
                Count(_failures, message);
            }
        }

        public void Print(int containers, TimeSpan elapsed)
        {
            Console.WriteLine($"{containers:N0} containers in {elapsed.TotalSeconds:F1} s; {_streams:N0} stream rows, {_ids.Count:N0} distinct ids; "
                + $"{_multiChannelContainers:N0} containers hold a multi-channel stream, with {_channelRows:N0} channel rows; {Failed:N0} failed.");
            Console.WriteLine($"Streams with a TRACKID marker: {_trackIdStreams:N0}; with two or more track numbers (mixes): {_mixStreams:N0}.");
            MediaCommands.Print("Flags", _flags);
            MediaCommands.Print("Codecs of streams", _codecs);
            MediaCommands.Print("Codecs of channel rows of multi-channel streams", _channelCodecs);
            MediaCommands.Print("Channels", _channels);
            MediaCommands.Print("Chunk types", _chunkTypes);
            MediaCommands.Print($"Marker types in 0xBD chunks (trackid is 0x{TrackId:X8})", _events);
            if (_failures.Count > 0)
            {
                MediaCommands.Print("Failures", _failures);
            }
        }
    }

    /// <summary>Decodes streams in full and checks lengths and seeking.</summary>
    private sealed class DecodeCheck
    {
        private const int Probe = 4096;

        private readonly Lock _gate = new();
        private readonly Dictionary<string, int> _failures = [];
        private readonly Dictionary<string, int> _lengths = [];
        private readonly List<double> _seekErrors = [];
        private int _ok;
        private double _seconds;
        private double _decodeSeconds;
        private long _seekWorst;
        private double _seekWorstError;

        public int Failed { get; private set; }

        public void Run(IByteSource bytes, AwcContainer awc, AwcStream stream, long containerOffset)
        {
            var clock = Stopwatch.StartNew();
            using IPcmSource pcm = AwcAudio.Open(bytes, awc, stream);
            int channels = pcm.Channels;
            long length = pcm.Length;
            // Frames to compare after seeking, taken while decoding straight through.
            long[] points = length > Probe * 4 ? [length / 7, length / 2, length - (Probe * 2)] : [];
            float[][] expected = [.. points.Select(_ => new float[Probe * channels])];
            float[] buffer = new float[8192 * channels];
            long position = 0;
            bool bad = false;
            while (true)
            {
                int frames = pcm.Read(buffer);
                if (frames == 0)
                {
                    break;
                }

                for (int i = 0; i < frames * channels; i++)
                {
                    bad |= !float.IsFinite(buffer[i]);
                }

                for (int p = 0; p < points.Length; p++)
                {
                    long from = Math.Max(points[p], position), to = Math.Min(points[p] + Probe, position + frames);
                    if (from < to)
                    {
                        buffer.AsSpan((int)(from - position) * channels, (int)(to - from) * channels).CopyTo(expected[p].AsSpan((int)(from - points[p]) * channels));
                    }
                }

                position += frames;
            }

            double decodeSeconds = clock.Elapsed.TotalSeconds;
            var errors = new List<double>();
            for (int p = 0; p < points.Length; p++)
            {
                pcm.Seek(points[p]);
                float[] got = new float[Probe * channels];
                int read = 0;
                while (read < Probe)
                {
                    int n = pcm.Read(got.AsSpan(read * channels));
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }

                double signal = 0, difference = 0;
                for (int i = 0; i < got.Length; i++)
                {
                    signal += expected[p][i] * expected[p][i];
                    difference += (got[i] - expected[p][i]) * (got[i] - expected[p][i]);
                }

                // Relative to the signal, but never to less than -40 dB, so near-silence does not inflate it.
                errors.Add(Math.Sqrt(difference / Math.Max(signal, 1e-4 * got.Length)));
            }

            lock (_gate)
            {
                if (bad)
                {
                    Failed++;
                    Count(_failures, "samples that are not finite");
                    return;
                }

                _ok++;
                _seconds += pcm.Time(position).TotalSeconds;
                _decodeSeconds += decodeSeconds;
                long missing = length - position;
                Count(_lengths, missing == 0 ? "decodes to its stated length" : missing > 0 ? $"ends early by up to {Bucket(missing)} frames" : "longer");
                foreach (double error in errors)
                {
                    _seekErrors.Add(error);
                    if (error > _seekWorstError)
                    {
                        _seekWorstError = error;
                        _seekWorst = containerOffset;
                    }
                }
            }
        }

        public void Fail(string message, long offset, uint id)
        {
            lock (_gate)
            {
                Failed++;
                Count(_failures, $"{message} (e.g. 0x{offset:X} {id:X8})");
            }
        }

        public void Print(TimeSpan elapsed)
        {
            Console.WriteLine($"{_ok:N0} streams decoded ({_seconds / 3600:N1} hours of audio) in {elapsed.TotalSeconds:F1} s; "
                + $"{(_decodeSeconds > 0 ? _seconds / _decodeSeconds : 0):N0}× real time per thread; {Failed:N0} failed.");
            MediaCommands.Print("Lengths", _lengths);
            if (_seekErrors.Count > 0)
            {
                _seekErrors.Sort();
                Console.WriteLine($"Seeks: {_seekErrors.Count:N0}; error against decoding straight through (RMS of the difference over RMS of the signal, at least -40 dB, over {Probe} frames): "
                    + $"median {_seekErrors[_seekErrors.Count / 2]:P2}, 99th percentile {_seekErrors[(int)(_seekErrors.Count * 0.99)]:P2}, worst {_seekErrors[^1]:P2} (container 0x{_seekWorst:X}).");
            }

            if (_failures.Count > 0)
            {
                MediaCommands.Print("Failures", _failures);
            }
        }

        private static string Bucket(long frames) => frames switch
        {
            <= 960 => "960",
            <= 4800 => "4,800",
            <= 48000 => "48,000",
            _ => "more than 48,000",
        };
    }
}
