using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.Audio;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Media;

namespace Angel9.App.ViewModels;

/// <summary>One stream of an AWC container in the Media tab.</summary>
public sealed class AudioStreamRowViewModel(AwcContainer container, AwcStream stream)
{
    public AwcStream Stream { get; } = stream;

    public string Id => $"0x{Stream.Id:X8}";

    /// <summary>What the stream is called: its id until a name is known.</summary>
    public string Name { get; set; } = $"0x{stream.Id:X8}";

    /// <summary>Who or what it belongs to (a station, a show), if known.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>True for a channel of a multi-channel sound, shown under it.</summary>
    public bool IsChannel => Stream.Substream is not null;

    public string Codec => Stream.IsMultiChannel
        ? (container.ChannelsOf(Stream).Count is var rows && rows == 1 ? "Streamed, 1 row" : $"Streamed, {rows} rows mixed")
        : Stream.Format?.CodecName ?? "no format chunk";

    public string Rate => Stream.Format is { SampleRate: > 0 } format ? $"{format.SampleRate / 1000.0:0.#} kHz" : string.Empty;

    public string Channels => (Stream.IsMultiChannel ? container.ChannelsOf(Stream).Sum(c => c.Format?.Channels ?? 1) : Stream.Format?.Channels) switch
    {
        1 => "mono",
        2 => "stereo",
        int n and > 0 => $"{n} ch",
        _ => string.Empty,
    };

    public TimeSpan Length => Stream.IsMultiChannel
        ? container.ChannelsOf(Stream).Select(c => c.Format?.Duration ?? TimeSpan.Zero).DefaultIfEmpty().Max()
        : Stream.Format?.Duration ?? TimeSpan.Zero;

    public string Duration => Length > TimeSpan.Zero ? FormatDuration(Length) : string.Empty;

    /// <summary>Why it cannot be played here, or null if it can.</summary>
    public string? Unsupported { get; } = AwcAudio.Unsupported(container, stream);

    public bool CanPlay => Unsupported is null;

    public bool CanExport => CanPlay || Stream.Format is { Codec: 5 };

    internal static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}:{duration:mm\\:ss}" : duration.ToString(@"m\:ss\.f");

    // Screen readers announce list items by this.
    public override string ToString() => $"{Name}, {Codec}, {Rate}, {Channels}, {Duration}";
}

/// <summary>The Media tab: what an audio container or a video holds, playing its sounds, and writing them out.</summary>
public sealed partial class MediaPreviewViewModel : ObservableObject
{
    /// <summary>Points in the waveform.</summary>
    public const int WaveformPoints = 1200;

    private IByteSource? _bytes;
    private AwcContainer? _awc;
    private int _version;
    private CancellationTokenSource? _waveform;
    private IPcmSource? _playing;
    private AudioStreamRowViewModel? _playingRow;
    private bool _opening;
    private volatile bool _endedPending;
    private volatile string? _failure;

    [ObservableProperty]
    public partial string Caption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<AudioStreamRowViewModel> Streams { get; set; } = [];

    [ObservableProperty]
    public partial AudioStreamRowViewModel? SelectedStream { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> Details { get; set; } = [];

    /// <summary>The loudest sample of each stretch of the selected stream, 0–1, for the waveform; empty until computed.</summary>
    [ObservableProperty]
    public partial float[] Peaks { get; set; } = [];

    /// <summary>How far computing the waveform has got, 0–1.</summary>
    [ObservableProperty]
    public partial double PeaksProgress { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    /// <summary>Where playing is, in seconds.</summary>
    [ObservableProperty]
    public partial double Position { get; set; }

    /// <summary>The selected stream's length in seconds.</summary>
    [ObservableProperty]
    public partial double Duration { get; set; }

    [ObservableProperty]
    public partial double LevelLeft { get; set; }

    [ObservableProperty]
    public partial double LevelRight { get; set; }

    /// <summary>Output volume, 0–1.</summary>
    [ObservableProperty]
    public partial double Volume { get; set; } = 1;

    /// <summary>A problem with playing, shown under the transport.</summary>
    [ObservableProperty]
    public partial string PlaybackMessage { get; set; } = string.Empty;

    /// <summary>The entry being shown, for naming exported files.</summary>
    public string EntryName { get; private set; } = string.Empty;

    public bool HasStreams => Streams.Count > 0;

    public string PositionText => $"{AudioStreamRowViewModel.FormatDuration(TimeSpan.FromSeconds(Position))} / {AudioStreamRowViewModel.FormatDuration(TimeSpan.FromSeconds(Duration))}";

    /// <summary>True if the selected stream can be played: it decodes and there is an audio device.</summary>
    public bool CanPlay => _session is not null || SelectedStream is { CanPlay: true } && AudioPlayer.Error is null;

    public bool CanExport => _session is not null || SelectedStream is { CanExport: true };

    public bool CanExportWav => ExportFormat(AudioFileFormat.Wav) == AudioFileFormat.Wav;

    public bool CanExportOgg => ExportFormat(AudioFileFormat.Ogg) == AudioFileFormat.Ogg;

    public bool CanExportXma => ExportFormat(AudioFileFormat.Xma) == AudioFileFormat.Xma;

    /// <summary>What the Play button would do, or why it cannot.</summary>
    public string PlayTip => SelectedStream switch
    {
        _ when _session is not null => "Play or pause the video (Space). Left and Right seek 5 seconds; comma and full stop step a frame.",
        null => "Select a stream to play.",
        { Unsupported: { } reason } => reason,
        _ when AudioPlayer.Error is { } error => error,
        _ => "Play or pause the selected stream (Space). Left and Right seek 5 seconds.",
    };

    public void ShowMessage(string caption)
    {
        Reset();
        Caption = caption;
    }

    /// <summary>Reads what <paramref name="entry"/> holds: a Bink 2 video's header, or an AWC container's streams.</summary>
    public async Task ShowAsync(IByteSource archive, ArchiveEntry entry)
    {
        Reset();
        int version = _version;
        EntryName = Path.GetFileNameWithoutExtension(entry.FileName);
        Caption = $"Reading {entry.DisplayName}…";
        try
        {
            IByteSource bytes = StoredMedia.Bytes(archive, entry);
            if (entry.Kind == FileKind.Video)
            {
                byte[] head = new byte[64];
                int read = await Task.Run(() => bytes.Read(0, head));
                if (version != _version)
                {
                    return;
                }

                if (BinkInfo.TryRead(head.AsSpan(0, read)) is not { } bink)
                {
                    Caption = $"{entry.DisplayName} does not start like a Bink 2 video.";
                    return;
                }

                Caption = $"{entry.DisplayName}: Bink 2 video, {bink.Width}×{bink.Height}, {AudioStreamRowViewModel.FormatDuration(bink.Duration)}.";
                Details =
                [
                    new("Format", $"Bink 2 (revision {bink.Revision})"),
                    new("Size", $"{bink.Width}×{bink.Height}"),
                    new("Frames", $"{bink.Frames:N0}"),
                    new("Frame rate", $"{bink.FramesPerSecond:0.###} fps ({bink.RateNumerator}/{bink.RateDenominator})"),
                    new("Duration", AudioStreamRowViewModel.FormatDuration(bink.Duration)),
                    new("File size", Format.SizeWithBytes(bink.FileSize)),
                ];
                await OpenVideoAsync(bytes, entry, version);
                return;
            }

            // Only the header and the small chunks are read; audio data is read as it plays.
            AwcContainer? awc = await Task.Run(() => AwcContainer.TryRead(bytes));
            if (version != _version)
            {
                return;
            }

            if (awc is null)
            {
                Caption = $"{entry.DisplayName} is not an AWC audio container.";
                return;
            }

            _bytes = bytes;
            _awc = awc;
            Streams = MakeRows(awc);
            SelectedStream = Streams.FirstOrDefault(row => row.CanPlay && !row.IsChannel) ?? Streams.FirstOrDefault();
            Caption = Describe(entry, awc);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (version == _version)
            {
                Caption = $"Could not read {entry.DisplayName}: {ex.Message}";
            }
        }
    }

    /// <summary>Plays the selected stream, or pauses or resumes it.</summary>
    public async Task PlayPauseAsync()
    {
        if (_session is { } video)
        {
            if (video.IsPlaying)
            {
                video.Pause();
            }
            else
            {
                video.Play();
            }

            Tick();
            return;
        }

        if (AudioPlayer.Shared is not { } player)
        {
            PlaybackMessage = AudioPlayer.Error ?? "No audio output.";
            return;
        }

        if (_playing is not null && _playingRow == SelectedStream)
        {
            if (player.IsPlaying)
            {
                player.Pause();
            }
            else
            {
                player.Resume();
            }

            Tick();
            return;
        }

        if (_opening || SelectedStream is not { CanPlay: true } row || _bytes is not { } bytes || _awc is not { } awc)
        {
            return;
        }

        StopPlayback();
        int version = _version;
        _opening = true;
        try
        {
            IPcmSource source = await Task.Run(() => AwcAudio.Open(bytes, awc, row.Stream));
            if (version != _version || row != SelectedStream)
            {
                source.Dispose();
                return;
            }

            _playing = source;
            _playingRow = row;
            Duration = source.Time(source.Length).TotalSeconds;
            long start = Position > 0 && Position < Duration - 0.05 ? (long)(Position * source.SampleRate) : 0;
            source.Seek(start);
            player.Volume = (float)Volume;
            player.Ended -= OnEnded;
            player.Ended += OnEnded;
            player.Failed -= OnFailed;
            player.Failed += OnFailed;
            player.Play(source, Mix(awc, row.Stream, source.Channels));
            PlaybackMessage = string.Empty;
            Tick();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            PlaybackMessage = $"Could not play {row.Name}: {ex.Message}";
        }
        finally
        {
            _opening = false;
        }
    }

    /// <summary>Stops playing and goes back to the start.</summary>
    public void Stop()
    {
        if (_session is { } video)
        {
            video.Pause();
            video.Seek(0);
            Position = 0;
            return;
        }

        StopPlayback();
        Position = 0;
    }

    /// <summary>Moves to <paramref name="seconds"/> into the selected stream.</summary>
    public void SeekTo(double seconds)
    {
        Position = Math.Clamp(seconds, 0, Duration);
        if (_session is { } video)
        {
            video.Seek((int)Math.Round(Position * video.Video.FramesPerSecond));
            return;
        }

        if (_playing is { } source && AudioPlayer.Shared is { } player && player.Current == source)
        {
            player.Seek((long)(Position * source.SampleRate));
            Tick();
        }
    }

    public void SeekBy(double seconds) => SeekTo(Position + seconds);

    /// <summary>Brings position, level and state up to date; the view calls this a few dozen times a second while playing.</summary>
    public void Tick()
    {
        if (_session is not null)
        {
            TickVideo();
            return;
        }

        TakeEvents();
        if (_playing is not { } source || AudioPlayer.Shared is not { } player || player.Current != source)
        {
            IsPlaying = false;
            LevelLeft = LevelRight = 0;
            return;
        }

        IsPlaying = player.IsPlaying;
        Position = source.Time(player.Position).TotalSeconds;
        (float left, float right) = player.Level;
        // Meters fall back slowly, as meters do, but rise at once.
        LevelLeft = Math.Max(left, LevelLeft * 0.85);
        LevelRight = Math.Max(right, LevelRight * 0.85);
    }

    /// <summary>What the selected stream would be written as when <paramref name="wanted"/> is asked for, or null if it cannot be.</summary>
    public AudioFileFormat? ExportFormat(AudioFileFormat wanted) =>
        SelectedStream is { } row && _awc is { } awc ? AudioExport.Effective(awc, row.Stream, wanted) : null;

    /// <summary>A file name for the selected stream, without extension.</summary>
    public string ExportName() => SelectedStream is { } row
        ? SafePath.SanitizeSegment(row.Name == row.Id ? $"{EntryName}_{row.Id}" : $"{row.Name}_{row.Id}")
        : SafePath.SanitizeSegment(EntryName);

    /// <summary>Writes the selected stream. Returns the path written, or null when there is nothing to write.</summary>
    /// <exception cref="InvalidDataException">The stream's data is not laid out as expected.</exception>
    public async Task<string?> ExportSelectedAsync(string path, AudioFileFormat wanted)
    {
        if (SelectedStream is not { } row || _bytes is not { } bytes || _awc is not { } awc || AudioExport.Effective(awc, row.Stream, wanted) is not { } format)
        {
            return null;
        }

        string file = Path.ChangeExtension(path, AudioExport.Extension(format));
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);
            AudioExport.Write(output, bytes, awc, row.Stream, format);
        });
        return file;
    }

    partial void OnStreamsChanged(IReadOnlyList<AudioStreamRowViewModel> value)
    {
        OnPropertyChanged(nameof(HasStreams));
        OnPropertyChanged(nameof(ShowTransport));
        OnPropertyChanged(nameof(ShowStreams));
    }

    partial void OnSelectedStreamChanged(AudioStreamRowViewModel? value)
    {
        if (_playingRow != value)
        {
            StopPlayback();
            Position = 0;
        }

        Duration = value?.Length.TotalSeconds ?? 0;
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanExportWav));
        OnPropertyChanged(nameof(CanExportOgg));
        OnPropertyChanged(nameof(CanExportXma));
        OnPropertyChanged(nameof(PlayTip));
        _ = ComputeWaveformAsync(value);
    }

    partial void OnPositionChanged(double value) => OnPropertyChanged(nameof(PositionText));

    partial void OnDurationChanged(double value) => OnPropertyChanged(nameof(PositionText));

    partial void OnVolumeChanged(double value)
    {
        if (AudioPlayer.Shared is { } player)
        {
            player.Volume = (float)value;
        }
    }

    /// <summary>Names for streams, once built; setting it names the rows shown, keeping the selection and what plays.</summary>
    public AudioNames? Names
    {
        get => _names;
        set
        {
            _names = value;
            OnPropertyChanged(nameof(HasRadio));
            OnPropertyChanged(nameof(Stations));
            if (_awc is not { } awc || Streams.Count == 0)
            {
                return;
            }

            AudioStreamRowViewModel? selected = SelectedStream;
            IReadOnlyList<AudioStreamRowViewModel> rows = MakeRows(awc);
            AudioStreamRowViewModel? same = rows.FirstOrDefault(r => r.Stream == selected?.Stream);
            if (_playingRow is not null && _playingRow == selected)
            {
                _playingRow = same;
            }

            Streams = rows;
            SelectedStream = same ?? rows.FirstOrDefault();
        }
    }

    private AudioNames? _names;

    /// <summary>The rows of a container, named when names are known; a multi-channel sound takes its channels' names.</summary>
    private IReadOnlyList<AudioStreamRowViewModel> MakeRows(AwcContainer awc)
    {
        AudioStreamRowViewModel[] rows = [.. Order(awc).Select(stream => new AudioStreamRowViewModel(awc, stream))];
        if (_names is not { } names)
        {
            return rows;
        }

        foreach (AudioStreamRowViewModel row in rows)
        {
            AudioName? name = row.Stream.IsMultiChannel
                ? awc.ChannelsOf(row.Stream).Select(c => names.Find(c.Id)).FirstOrDefault(n => n is not null)
                : names.Find(row.Stream.Id);
            if (name is null)
            {
                continue;
            }

            row.Name = name.Display.Length > 0 ? name.Display : row.Id;
            row.Detail = name.Title.Length > 0
                ? string.Join(" · ", new[] { name.Station, name.Category is "other" or "music" ? null : name.Category }.Where(s => !string.IsNullOrEmpty(s)))
                : string.Empty;
        }

        return rows;
    }

    /// <summary>Multi-channel sounds first, each followed by its channel rows; then the rest in stored order.</summary>
    private static IEnumerable<AwcStream> Order(AwcContainer awc)
    {
        var shown = new HashSet<AwcStream>();
        foreach (AwcStream parent in awc.Streams.Where(s => s.IsMultiChannel))
        {
            shown.Add(parent);
            yield return parent;
            foreach (AwcStream channel in awc.ChannelsOf(parent))
            {
                shown.Add(channel);
                yield return channel;
            }
        }

        foreach (AwcStream stream in awc.Streams.Where(s => !shown.Contains(s)))
        {
            yield return stream;
        }
    }

    private static string Describe(ArchiveEntry entry, AwcContainer awc)
    {
        // Channels of one multi-channel stream play together, so they count once.
        double seconds = awc.Streams.Where(s => s.Substream is null && !s.IsMultiChannel).Sum(s => s.Format?.Duration.TotalSeconds ?? 0)
            + awc.Streams.Where(s => s.IsMultiChannel).Sum(s => awc.ChannelsOf(s).Select(c => c.Format?.Duration.TotalSeconds ?? 0).DefaultIfEmpty().Max());
        int channels = awc.Streams.Count(s => s.Substream is not null);
        string codecs = string.Join(", ", awc.Streams.Where(s => s.Format is not null).Select(s => s.Format!.Value.CodecName).Distinct());
        string layout = channels > 0 ? $", {channels} of them channels of a multi-channel sound" : string.Empty;
        return $"{entry.DisplayName}: AWC audio, {awc.Streams.Count:N0} streams ({codecs}{layout}), {AudioStreamRowViewModel.FormatDuration(TimeSpan.FromSeconds(seconds))} in all.";
    }

    /// <summary>
    /// How a multi-channel sound's channels reach the two speakers: each stereo row left and
    /// right, each mono row in the middle, quieter as rows add up.
    /// </summary>
    private static float[]? Mix(AwcContainer awc, AwcStream stream, int channels)
    {
        if (!stream.IsMultiChannel)
        {
            return null;
        }

        IReadOnlyList<AwcStream> rows = awc.ChannelsOf(stream);
        float gain = 1 / MathF.Sqrt(Math.Max(1, rows.Count));
        float[] mix = new float[channels * 2];
        int channel = 0;
        foreach (AwcStream row in rows)
        {
            if (row.Format?.Channels == 2 && channel + 1 < channels)
            {
                mix[channel * 2] = gain;
                mix[((channel + 1) * 2) + 1] = gain;
                channel += 2;
            }
            else if (channel < channels)
            {
                mix[channel * 2] = mix[(channel * 2) + 1] = gain * 0.7071f;
                channel++;
            }
        }

        return mix;
    }

    private async Task ComputeWaveformAsync(AudioStreamRowViewModel? row)
    {
        _waveform?.Cancel();
        _waveform = null;
        Peaks = [];
        PeaksProgress = 0;
        if (row is not { CanPlay: true } || _bytes is not { } bytes || _awc is not { } awc)
        {
            return;
        }

        var cancel = new CancellationTokenSource();
        _waveform = cancel;
        var progress = new Progress<float[]>(peaks =>
        {
            if (!cancel.IsCancellationRequested)
            {
                Peaks = peaks;
                PeaksProgress = Math.Min(0.99, PeaksProgress + 0.125);
            }
        });
        try
        {
            float[] peaks = await Task.Run(() =>
            {
                using IPcmSource source = AwcAudio.Open(bytes, awc, row.Stream);
                return PcmSource.Peaks(source, WaveformPoints, progress, cancel.Token);
            }, cancel.Token);
            if (!cancel.IsCancellationRequested)
            {
                Peaks = peaks;
                PeaksProgress = 1;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (!cancel.IsCancellationRequested)
            {
                PlaybackMessage = $"Could not draw the waveform: {ex.Message}";
            }
        }
    }

    // Raised on the feeder thread; Tick picks them up on the UI thread.
    private void OnEnded() => _endedPending = true;

    private void OnFailed(string message) => _failure = message;

    private void TakeEvents()
    {
        if (_failure is { } failure)
        {
            _failure = null;
            PlaybackMessage = $"Playing stopped: {failure}";
        }

        if (_endedPending)
        {
            _endedPending = false;
            Position = Duration;
            OnPlaybackEnded();
        }
    }

    private void StopPlayback()
    {
        if (_playing is { } source)
        {
            if (AudioPlayer.Shared is { } player && player.Current == source)
            {
                player.Stop();
            }

            source.Dispose();
        }

        _playing = null;
        _playingRow = null;
        IsPlaying = false;
        LevelLeft = LevelRight = 0;
    }

    private void Reset()
    {
        _version++;
        CloseVideo();
        StopPlayback();
        _waveform?.Cancel();
        _waveform = null;
        _bytes = null;
        _awc = null;
        EntryName = string.Empty;
        Caption = string.Empty;
        Streams = [];
        SelectedStream = null;
        Details = [];
        Peaks = [];
        Position = 0;
        Duration = 0;
        PlaybackMessage = string.Empty;
    }

    /// <summary>Stops anything playing; called when the file closes.</summary>
    public void Close() => Reset();
}
