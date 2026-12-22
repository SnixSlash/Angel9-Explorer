using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Media;

namespace Angel9.App.ViewModels;

/// <summary>A track of a station in the radio list.</summary>
public sealed partial class RadioTrackRowViewModel(RadioTrack track) : ObservableObject
{
    public RadioTrack Track { get; } = track;

    public string Title => Track.Name.Title.Length > 0 ? Track.Name.Display : $"0x{Track.Stream:X8}";

    public string Category => Track.Category is "other" ? string.Empty : Track.Category.Replace('_', ' ');

    /// <summary>The songs of a DJ mix, one per line, with their times; empty for a plain track.</summary>
    public string MixTip => Track.Mix.Count == 0 ? string.Empty
        : string.Join(Environment.NewLine, Track.Mix.Select(m => $"{AudioStreamRowViewModel.FormatDuration(TimeSpan.FromSeconds(m.At))}  {m.Artist} – {m.Title}"));

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    public override string ToString() => $"{Title}, {Category}";
}

/// <summary>The radio: the game's stations and their tracks, played one after another.</summary>
public sealed partial class MediaPreviewViewModel
{
    private IByteSource? _radioArchive;
    private Dictionary<long, ArchiveEntry> _radioEntries = [];
    private RadioTrackRowViewModel? _radioPlaying;

    /// <summary>Shows the stations instead of the selected entry's streams.</summary>
    [ObservableProperty]
    public partial bool ShowRadio { get; set; }

    [ObservableProperty]
    public partial RadioStation? SelectedStation { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<RadioTrackRowViewModel> StationTracks { get; set; } = [];

    [ObservableProperty]
    public partial RadioTrackRowViewModel? SelectedTrack { get; set; }

    /// <summary>List only songs (music); otherwise adverts, idents, DJ lines and talk too.</summary>
    [ObservableProperty]
    public partial bool MusicOnly { get; set; } = true;

    /// <summary>What the radio is playing, for the line above the lists.</summary>
    [ObservableProperty]
    public partial string NowPlaying { get; set; } = "The game's radio stations: pick one, then double-click a track; it plays on to the next.";

    /// <summary>The player shows for a container's streams and for the radio.</summary>
    public bool ShowTransport => HasStreams || ShowRadio || IsVideo;

    /// <summary>The streams list shows unless the radio does.</summary>
    public bool ShowStreams => HasStreams && !ShowRadio;

    partial void OnShowRadioChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTransport));
        OnPropertyChanged(nameof(ShowStreams));
    }

    /// <summary>True when the open audio archive's stations are known.</summary>
    public bool HasRadio => _radioArchive is not null && _names is { Stations.Count: > 0 };

    public IReadOnlyList<RadioStation> Stations => _names?.Stations ?? [];

    /// <summary>Lets the radio play from <paramref name="archive"/>, whose stations <see cref="Names"/> lists.</summary>
    public void SetRadioArchive(IByteSource archive, ArchiveIndex index)
    {
        _radioArchive = archive;
        _radioEntries = index.Entries.Where(e => e.Kind == FileKind.Audio).ToDictionary(e => e.Offset);
        OnPropertyChanged(nameof(HasRadio));
        OnPropertyChanged(nameof(Stations));
        SelectedStation ??= Stations.FirstOrDefault();
    }

    /// <summary>Plays a track: its container is shown as if selected, and the radio moves on to the next track when it ends.</summary>
    public async Task PlayTrackAsync(RadioTrackRowViewModel row)
    {
        if (_radioArchive is not { } archive || !_radioEntries.TryGetValue(row.Track.Container, out ArchiveEntry? entry))
        {
            return;
        }

        await ShowAsync(archive, entry);
        AudioStreamRowViewModel? stream = Streams.FirstOrDefault(s => s.Stream.Id == row.Track.Stream && s.CanPlay)
            ?? Streams.FirstOrDefault(s => s.CanPlay && !s.IsChannel);
        if (stream is null)
        {
            NowPlaying = $"{row.Title} cannot be played: its stream is not in the container.";
            return;
        }

        // A song plays with its multi-channel parent when it has one, so every layer is heard.
        SelectedStream = stream.IsChannel && Streams.FirstOrDefault(s => s.Stream.IsMultiChannel && s.Stream.Data == stream.Stream.Substream?.Data) is { } parent && _awc?.ChannelsOf(parent.Stream).Count > 1
            ? parent
            : stream;
        if (_radioPlaying is not null)
        {
            _radioPlaying.IsPlaying = false;
        }

        _radioPlaying = row;
        row.IsPlaying = true;
        SelectedTrack = row;
        NowPlaying = $"{SelectedStation?.Name}: {row.Title}";
        await PlayPauseAsync();
    }

    /// <summary>Plays the track after the one playing (or the selected one), wrapping round.</summary>
    public async Task NextTrackAsync(int step = 1)
    {
        if (StationTracks.Count == 0)
        {
            return;
        }

        int at = _radioPlaying is { } playing ? IndexOf(playing) : SelectedTrack is { } selected ? IndexOf(selected) - step : -step;
        int next = ((at + step) % StationTracks.Count + StationTracks.Count) % StationTracks.Count;
        await PlayTrackAsync(StationTracks[next]);
    }

    private int IndexOf(RadioTrackRowViewModel row)
    {
        for (int i = 0; i < StationTracks.Count; i++)
        {
            if (StationTracks[i].Track == row.Track)
            {
                return i;
            }
        }

        return -1;
    }

    private void OnPlaybackEnded()
    {
        if (_radioPlaying is not null && ShowRadio)
        {
            _ = NextTrackAsync();
        }
    }

    partial void OnSelectedStationChanged(RadioStation? value) => ListTracks();

    partial void OnMusicOnlyChanged(bool value) => ListTracks();

    private void ListTracks()
    {
        RadioStation? station = SelectedStation;
        StationTracks = station is null ? []
            : [.. station.Tracks
                .Where(t => !MusicOnly || t.Category.StartsWith("music", StringComparison.Ordinal) && t.Category != "music_bed")
                .Select(t => new RadioTrackRowViewModel(t) { IsPlaying = _radioPlaying?.Track == t })];
        if (_radioPlaying is not null && StationTracks.FirstOrDefault(r => r.Track == _radioPlaying.Track) is { } still)
        {
            _radioPlaying = still;
        }
    }
}
