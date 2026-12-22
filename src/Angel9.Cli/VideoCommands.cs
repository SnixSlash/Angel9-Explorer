using System.Buffers.Binary;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Imaging;
using Angel9.Formats.Media;
using Angel9.Formats.Media.Bink2;
using Angel9.Formats.Naming;

/// <summary><c>angel9 video</c>: the Bink 2 videos of movies.rpf.</summary>
internal static class VideoCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    public static Command Build(CancellationToken cancellationToken)
    {
        var video = new Command("video", "Bink 2 videos (movies.rpf): figures over the archive, decoding checks, frames and audio.");
        video.Subcommands.Add(BuildStats(cancellationToken));
        video.Subcommands.Add(BuildFrames(cancellationToken));
        video.Subcommands.Add(BuildCheck(cancellationToken));
        video.Subcommands.Add(BuildAudio(cancellationToken));
        return video;
    }

    private static Command BuildStats(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = new Argument<FileInfo>("archive") { Description = "The archive holding Bink 2 videos (movies.rpf)." }.AcceptExistingOnly();
        var command = new Command("stats", "Read every Bink 2 header and count revisions, sizes, frame rates, flags and audio tracks.") { archive };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            ArchiveEntry[] entries = [.. index.Entries.Where(e => e.Kind == FileKind.Video)];
            var revisions = new SortedDictionary<string, int>();
            var sizes = new SortedDictionary<string, int>();
            var rates = new SortedDictionary<string, int>();
            var flags = new SortedDictionary<string, int>();
            var tracks = new SortedDictionary<string, int>();
            long frames = 0;
            double seconds = 0;
            byte[] head = new byte[64];
            foreach (ArchiveEntry entry in entries)
            {
                int read = source.Read(entry.Offset, head);
                if (BinkInfo.TryRead(head.AsSpan(0, read)) is not { } bink)
                {
                    Count(revisions, "unreadable");
                    continue;
                }

                Count(revisions, bink.Revision.ToString());
                Count(sizes, $"{bink.Width}x{bink.Height}");
                Count(rates, $"{bink.RateNumerator}/{bink.RateDenominator}");
                Count(flags, $"0x{BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(36)):X8}");
                Count(tracks, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(40)).ToString());
                frames += bink.Frames;
                seconds += bink.Duration.TotalSeconds;
            }

            Console.WriteLine($"{entries.Length:N0} videos, {frames:N0} frames, {TimeSpan.FromSeconds(seconds):h\\:mm\\:ss} in all.");
            Print("Revisions", revisions);
            Print("Sizes", sizes);
            Print("Frame rates", rates);
            Print("Video flags (+0x24; 0x00100000 is an alpha plane)", flags);
            Print("Audio tracks (+0x28)", tracks);
            return ExitOk;
        }));
        return command;
    }

    private static Command BuildFrames(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = new Argument<FileInfo>("archive") { Description = "The archive holding the video (movies.rpf)." }.AcceptExistingOnly();
        var offset = new Option<string>("--offset") { Description = "The video's offset in the archive (hex with 0x, or decimal), as `angel9 list` shows it.", Required = true };
        var at = new Option<int>("--at") { Description = "The first frame to write.", DefaultValueFactory = _ => 0 };
        var count = new Option<int>("--count") { Description = "How many frames to write.", DefaultValueFactory = _ => 1 };
        var step = new Option<int>("--step") { Description = "Frames between two written ones.", DefaultValueFactory = _ => 1 };
        var output = new Option<DirectoryInfo>("--out", "-o") { Description = "The folder to write PNG files to.", Required = true };
        var command = new Command("frames", "Decode frames of one video and write them as PNG files (frame_00042.png).") { archive, offset, at, count, step, output };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            Bink2Video video = OpenVideo(source, index, ParseNumber(parseResult.GetValue(offset)!));
            Describe(video);
            DirectoryInfo folder = parseResult.GetValue(output)!;
            folder.Create();
            var decoder = new Bink2Decoder(video);
            int first = parseResult.GetValue(at), frames = parseResult.GetValue(count), every = Math.Max(1, parseResult.GetValue(step));
            byte[] bgra = new byte[video.Width * video.Height * 4];
            for (int i = 0; i < frames; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int frame = first + (i * every);
                if (frame >= video.FrameCount)
                {
                    break;
                }

                var clock = Stopwatch.StartNew();
                decoder.Seek(frame);
                decoder.DecodeNext();
                decoder.CopyToBgra(bgra, video.Width * 4);
                double ms = clock.Elapsed.TotalMilliseconds;
                SwapRedBlue(bgra);
                string path = Path.Combine(folder.FullName, $"frame_{frame:D5}.png");
                using (FileStream file = File.Create(path))
                {
                    PngWriter.Write(file, bgra, video.Width, video.Height);
                }

                Console.WriteLine($"  {frame,6} {(video.IsKeyframe(frame) ? "key" : "   ")} {ms,8:F1} ms  slack [{string.Join(' ', decoder.LastSliceSlack.ToArray())}]  {path}");
            }

            return ExitOk;
        }));
        return command;
    }

    private static Command BuildCheck(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = new Argument<FileInfo>("archive") { Description = "The archive holding Bink 2 videos (movies.rpf)." }.AcceptExistingOnly();
        var sample = new Option<int>("--sample") { Description = "Check only this many videos, spread over the archive (0: all).", DefaultValueFactory = _ => 0 };
        var frames = new Option<int>("--frames") { Description = "Decode this many frames of each video from the start (0: all of them).", DefaultValueFactory = _ => 60 };
        var seeks = new Option<int>("--seeks") { Description = "Then seek to this many frames spread over the video and decode each.", DefaultValueFactory = _ => 3 };
        var audio = new Option<bool>("--audio") { Description = "Also decode every audio track and check its packets and length.", DefaultValueFactory = _ => true };
        var only = new Option<string[]>("--offset") { Description = "Check only the videos at these offsets (hex with 0x, or decimal).", AllowMultipleArgumentsPerToken = true };
        var command = new Command("check", "Decode Bink 2 videos and report failures, slices that end out of step, timings per resolution, seek times, keyframe spacing and audio.") { archive, sample, frames, seeks, audio, only };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            ArchiveEntry[] entries = [.. index.Entries.Where(e => e.Kind == FileKind.Video).OrderBy(e => e.Offset)];
            if (parseResult.GetValue(only) is { Length: > 0 } offsets)
            {
                HashSet<long> wantedOffsets = [.. offsets.Select(ParseNumber)];
                entries = [.. entries.Where(e => wantedOffsets.Contains(e.Offset))];
            }

            int wanted = parseResult.GetValue(sample);
            if (wanted > 0 && wanted < entries.Length)
            {
                entries = [.. Enumerable.Range(0, wanted).Select(i => entries[(int)((long)i * entries.Length / wanted)])];
            }

            int perVideo = parseResult.GetValue(frames), seekCount = parseResult.GetValue(seeks);
            bool checkAudio = parseResult.GetValue(audio);
            int tracks = 0, tracksFailed = 0, tracksOff = 0, tracksLength = 0;
            var versions = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var times = new SortedDictionary<string, List<double>>(StringComparer.Ordinal);
            var seekTimes = new List<(double Ms, int Frames, string Size)>();
            var spacing = new List<int>();
            int ok = 0, failed = 0, unsupported = 0, singleKeyframe = 0;
            long decodedFrames = 0, outOfStep = 0, slices = 0, steadyFrames = 0, steadyBytes = 0;
            var total = Stopwatch.StartNew();
            foreach (ArchiveEntry entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Bink2Video video;
                try
                {
                    video = Bink2Video.Open(new SliceByteSource(source, entry.Offset, entry.DecodedSize));
                }
                catch (InvalidDataException ex)
                {
                    failed++;
                    Console.WriteLine($"0x{entry.Offset:X}: {ex.Message}");
                    continue;
                }

                ReadOnlySpan<int> keys = video.KeyframeList;
                for (int k = 1; k < keys.Length; k++)
                {
                    spacing.Add(keys[k] - keys[k - 1]);
                }

                if (keys.Length <= 1)
                {
                    singleKeyframe++;
                }

                for (int t = 0; checkAudio && t < video.AudioTracks.Count; t++)
                {
                    tracks++;
                    try
                    {
                        Bink2AudioResult result = Bink2Audio.Decode(video, t);
                        Count(versions, $"KB2{video.Revision} flags 0x{video.AudioTracks[t].Flags:X4}: version {result.Version}");
                        double seconds = result.Samples.Length / (double)result.Channels / result.SampleRate;
                        if (result.PacketsOffSize > 0)
                        {
                            tracksOff++;
                            Console.WriteLine($"0x{entry.Offset:X} audio {t}: {result.PacketsOffSize} of {result.Packets} packets off their stated size.");
                        }

                        if (Math.Abs(seconds - video.Duration.TotalSeconds) > 0.1)
                        {
                            tracksLength++;
                            Console.WriteLine($"0x{entry.Offset:X} audio {t}: {seconds:F2} s against {video.Duration.TotalSeconds:F2} s of video.");
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        tracksFailed++;
                        Console.WriteLine($"0x{entry.Offset:X} audio {t}: {ex.Message}");
                    }
                }

                string size = $"{video.Width}x{video.Height}";
                List<double> list = times.TryGetValue(size, out List<double>? found) ? found : times[size] = [];
                Bink2Decoder decoder;
                try
                {
                    decoder = new Bink2Decoder(video);
                }
                catch (NotSupportedException ex)
                {
                    unsupported++;
                    Console.WriteLine($"0x{entry.Offset:X}: {ex.Message}");
                    continue;
                }

                byte[] bgra = new byte[video.Width * video.Height * 4];
                int frame = -1;
                try
                {
                    int count = perVideo <= 0 ? video.FrameCount : Math.Min(perVideo, video.FrameCount);
                    for (frame = 0; frame < count; frame++)
                    {
                        long allocated = GC.GetTotalAllocatedBytes(precise: true);
                        long start = Stopwatch.GetTimestamp();
                        decoder.DecodeNext();
                        decoder.CopyToBgra(bgra, video.Width * 4);
                        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long after = GC.GetTotalAllocatedBytes(precise: true);
                        list.Add(ms);
                        if (frame >= 10)
                        {
                            // After the first frames, which fill buffers made on first use.
                            steadyBytes += after - allocated;
                            steadyFrames++;
                        }

                        decodedFrames++;
                        foreach (int slack in decoder.LastSliceSlack)
                        {
                            slices++;
                            if (slack is < 0 or > 3)
                            {
                                outOfStep++;
                            }
                        }
                    }

                    for (int s = 0; s < seekCount; s++)
                    {
                        frame = (int)((long)video.FrameCount * (s + 1) / (seekCount + 1));
                        int from = video.KeyframeAtOrBefore(frame);
                        var clock = Stopwatch.StartNew();
                        decoder.Seek(frame);
                        decoder.DecodeNext();
                        decoder.CopyToBgra(bgra, video.Width * 4);
                        seekTimes.Add((clock.Elapsed.TotalMilliseconds, frame - from + 1, size));
                    }

                    ok++;
                }
                catch (InvalidDataException ex)
                {
                    failed++;
                    Console.WriteLine($"0x{entry.Offset:X} {size} {video.Revision} frame {frame}: {ex.Message}");
                }
            }

            Console.WriteLine($"{entries.Length:N0} videos: {ok:N0} decoded, {failed:N0} failed, {unsupported:N0} unsupported; {decodedFrames:N0} frames in {total.Elapsed.TotalSeconds:F0} s.");
            Console.WriteLine($"Slices out of step (did not end 0-3 bytes before their stated end): {outOfStep:N0} of {slices:N0}.");
            if (steadyFrames > 0)
            {
                Console.WriteLine($"Allocated per frame after the first 10 of each video (all threads): {steadyBytes / (double)steadyFrames:F1} bytes on average over {steadyFrames:N0} frames.");
            }

            Console.WriteLine("Per frame, decode and BGRA (ms): size, frames, median, p95, max");
            foreach ((string size, List<double> list) in times.OrderByDescending(p => p.Value.Count))
            {
                if (list.Count == 0)
                {
                    continue;
                }

                list.Sort();
                Console.WriteLine($"  {size,-12} {list.Count,8:N0} {Percentile(list, 0.5),8:F2} {Percentile(list, 0.95),8:F2} {list[^1],8:F2}");
            }

            if (seekTimes.Count > 0)
            {
                List<double> ms = [.. seekTimes.Select(t => t.Ms).Order()];
                (double Ms, int Frames, string Size) worst = seekTimes.MaxBy(t => t.Ms);
                Console.WriteLine($"Seeks: {seekTimes.Count:N0}, median {Percentile(ms, 0.5):F1} ms, p95 {Percentile(ms, 0.95):F1} ms, worst {worst.Ms:F1} ms ({worst.Frames:N0} frames from the keyframe, {worst.Size}).");
            }

            if (spacing.Count > 0)
            {
                spacing.Sort();
                Console.WriteLine($"Keyframe spacing (frames): min {spacing[0]}, median {spacing[spacing.Count / 2]}, p95 {spacing[(int)(spacing.Count * 0.95)]}, max {spacing[^1]}; {singleKeyframe:N0} videos have one keyframe only.");
            }
            else
            {
                Console.WriteLine($"Keyframe spacing: every video checked has one keyframe only ({singleKeyframe:N0}).");
            }

            if (checkAudio)
            {
                Console.WriteLine($"Audio: {tracks:N0} tracks, {tracksFailed:N0} failed, {tracksOff:N0} with packets off their stated size, {tracksLength:N0} longer or shorter than the video by over 0.1 s.");
                Print("Audio tracks by revision, flags and Bink Audio version", versions);
            }

            return failed == 0 && tracksFailed == 0 ? ExitOk : ExitPartial;
        }));
        return command;
    }

    private static Command BuildAudio(CancellationToken cancellationToken)
    {
        Argument<FileInfo> archive = new Argument<FileInfo>("archive") { Description = "The archive holding the video (movies.rpf)." }.AcceptExistingOnly();
        var offset = new Option<string>("--offset") { Description = "The video's offset in the archive (hex with 0x, or decimal).", Required = true };
        var track = new Option<int>("--track") { Description = "Which audio track (0 first).", DefaultValueFactory = _ => 0 };
        var output = new Option<FileInfo>("--out", "-o") { Description = "The WAV file to write.", Required = true };
        var command = new Command("audio", "Decode an audio track of one video to a 16-bit WAV file.") { archive, offset, track, output };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(archive)!.FullName);
            ArchiveIndex index = Load(source, cancellationToken);
            Bink2Video video = OpenVideo(source, index, ParseNumber(parseResult.GetValue(offset)!));
            Describe(video);
            int t = parseResult.GetValue(track);
            if (t < 0 || t >= video.AudioTracks.Count)
            {
                Console.Error.WriteLine($"The video has {video.AudioTracks.Count} audio tracks.");
                return ExitError;
            }

            var clock = Stopwatch.StartNew();
            Bink2AudioResult result = Bink2Audio.Decode(video, t);
            double ms = clock.Elapsed.TotalMilliseconds;
            (short[] pcm, int channels, int rate) = (result.Samples, result.Channels, result.SampleRate);
            FileInfo file = parseResult.GetValue(output)!;
            file.Directory?.Create();
            using (FileStream stream = File.Create(file.FullName))
            {
                stream.Write(WavWriter.Header(channels, rate, (uint)(pcm.Length * 2)));
                byte[] bytes = new byte[pcm.Length * 2];
                for (int i = 0; i < pcm.Length; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2 * i), pcm[i]);
                }

                stream.Write(bytes);
            }

            double seconds = pcm.Length / (double)channels / rate;
            int peak = 0;
            double sum = 0;
            foreach (short v in pcm)
            {
                peak = Math.Max(peak, Math.Abs((int)v));
                sum += v * (double)v;
            }

            double rms = pcm.Length > 0 ? Math.Sqrt(sum / pcm.Length) : 0;
            Console.WriteLine($"Track {t}: {channels} ch, {rate} Hz, {seconds:F2} s (video {video.Duration.TotalSeconds:F2} s), peak {peak}, rms {rms:F0} ({20 * Math.Log10(Math.Max(rms, 1) / 32768):F1} dBFS), decoded in {ms:F0} ms.");
            Console.WriteLine($"Bink Audio version {result.Version}; {result.Packets - result.PacketsOffSize:N0} of {result.Packets:N0} packets decode to the size they state.");
            Console.WriteLine($"Wrote {file.FullName}");
            return ExitOk;
        }));
        return command;
    }

    /// <summary>Opens the video at <paramref name="offset"/>: the index gives its size, else its own header does.</summary>
    private static Bink2Video OpenVideo(FileByteSource source, ArchiveIndex index, long offset)
    {
        ArchiveEntry? entry = index.Entries.FirstOrDefault(e => e.Offset == offset && e.Kind == FileKind.Video);
        long length;
        if (entry is not null)
        {
            length = entry.DecodedSize;
        }
        else
        {
            byte[] head = new byte[8];
            if (source.Read(offset, head) != 8 || !head.AsSpan().StartsWith("KB2"u8))
            {
                throw new InvalidDataException($"No Bink 2 video at 0x{offset:X}.");
            }

            length = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)) + 8L;
        }

        return Bink2Video.Open(new SliceByteSource(source, offset, length));
    }

    private static void Describe(Bink2Video video)
    {
        int[] keys = video.KeyframeList.ToArray();
        string tracks = video.AudioTracks.Count == 0 ? "no audio"
            : string.Join(", ", video.AudioTracks.Select(t => $"{t.SampleRate} Hz {t.Channels} ch flags 0x{t.Flags:X4}{(t.IsDct ? string.Empty : " (RDFT)")}"));
        Console.WriteLine($"KB2{video.Revision} {video.Width}x{video.Height}, {video.FrameCount} frames at {video.FramesPerSecond:F2} fps, flags 0x{video.VideoFlags:X8}{(video.HasAlpha ? " (alpha)" : string.Empty)}, "
            + $"{keys.Length} keyframes [{string.Join(' ', keys.Take(12))}{(keys.Length > 12 ? " ..." : string.Empty)}], {tracks}.");
    }

    private static void SwapRedBlue(byte[] pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
    }

    private static double Percentile(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * p))];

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

    private static void Count(IDictionary<string, int> counts, string key) => counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;

    private static void Print(string title, IDictionary<string, int> counts, int top = 24)
    {
        Console.WriteLine($"{title}:");
        foreach ((string key, int count) in counts.OrderByDescending(p => p.Value).Take(top))
        {
            Console.WriteLine($"  {key,-40} {count,10:N0}");
        }
    }

    private static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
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
}
