using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.Audio;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Imaging;
using Angel9.Formats.Media;
using Angel9.Formats.Media.Bink2;

namespace Angel9.App.ViewModels;

/// <summary>Bink 2 video in the Media tab: decoded by Angel9's own decoder, played with its sound.</summary>
public sealed partial class MediaPreviewViewModel
{
    private VideoSession? _session;

    /// <summary>True while a video is shown.</summary>
    [ObservableProperty]
    public partial bool IsVideo { get; private set; }

    [ObservableProperty]
    public partial int VideoWidth { get; private set; }

    [ObservableProperty]
    public partial int VideoHeight { get; private set; }

    /// <summary>"Frame 120 of 3,900".</summary>
    [ObservableProperty]
    public partial string FrameText { get; private set; } = string.Empty;

    /// <summary>The video being played, for the view to take its frames from.</summary>
    public VideoSession? Session => _session;

    /// <summary>Moves one frame on (or back) and pauses.</summary>
    public void StepFrame(int frames)
    {
        _session?.Step(frames);
        Tick();
    }

    /// <summary>Writes the frame shown as a PNG.</summary>
    public async Task<string?> ExportFrameAsync(string path)
    {
        if (_session is not { } video)
        {
            return null;
        }

        byte[] rgba = video.FrameRgba();
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            PngWriter.Write(output, rgba, video.Width, video.Height);
        });
        return path;
    }

    /// <summary>A file name for the frame shown.</summary>
    public string FrameFileName() => $"{SafePath.SanitizeSegment(EntryName)}_frame{_session?.Frame ?? 0:00000}.png";

    private async Task OpenVideoAsync(IByteSource bytes, ArchiveEntry entry, int version)
    {
        try
        {
            VideoSession session = await Task.Run(() => new VideoSession(Bink2Video.Open(bytes)));
            if (version != _version)
            {
                session.Dispose();
                return;
            }

            _session = session;
            VideoWidth = session.Width;
            VideoHeight = session.Height;
            Duration = session.Video.Duration.TotalSeconds;
            Position = 0;
            IsVideo = true;
            OnPropertyChanged(nameof(CanPlay));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(PlayTip));
            OnPropertyChanged(nameof(ShowTransport));
            Bink2Video video = session.Video;
            string sound = video.AudioTracks.Count == 0 ? "no sound"
                : string.Join(", ", video.AudioTracks.Select(t => t.IsDct ? $"{t.SampleRate / 1000.0:0.#} kHz, {(t.Channels == 2 ? "stereo" : $"{t.Channels} ch")}" : "a track in another codec"));
            Details = [.. Details, new("Keyframes", $"{video.KeyframeList.Length:N0}"), new("Alpha", video.HasAlpha ? "yes" : "no"), new("Sound", sound)];

            // The sound is decoded whole before it can play along; the video plays meanwhile.
            await Task.Run(() =>
            {
                try
                {
                    session.PrepareSound();
                }
                catch (InvalidDataException)
                {
                    // Plays without sound.
                }
            });
            if (version == _version && session.Sound is { } pcm)
            {
                using IPcmSource peaksSource = new ArrayPcmSource(((ArrayPcmSource)pcm).Samples, pcm.Channels, pcm.SampleRate);
                Peaks = await Task.Run(() => PcmSource.Peaks(peaksSource, WaveformPoints));
                PeaksProgress = 1;
                if (session.IsPlaying)
                {
                    // Start the sound where the picture is.
                    session.Seek(session.Frame);
                }
            }
        }
        catch (InvalidDataException ex)
        {
            if (version == _version)
            {
                Caption = $"{Caption} It could not be decoded: {ex.Message}";
            }
        }
    }

    private void TickVideo()
    {
        VideoSession video = _session!;
        IsPlaying = video.IsPlaying;
        int frame = video.Frame;
        Position = frame / video.Video.FramesPerSecond;
        FrameText = $"Frame {frame + 1:N0} of {video.Video.FrameCount:N0}";
        if (video.Error is { } error)
        {
            PlaybackMessage = $"Decoding stopped: {error}";
        }

        if (AudioPlayer.Shared is { } player && video.Sound is { } sound && player.Current == sound && player.IsPlaying)
        {
            (float left, float right) = player.Level;
            LevelLeft = Math.Max(left, LevelLeft * 0.85);
            LevelRight = Math.Max(right, LevelRight * 0.85);
        }
        else
        {
            LevelLeft = LevelRight = 0;
        }
    }

    private void CloseVideo()
    {
        _session?.Dispose();
        _session = null;
        IsVideo = false;
        FrameText = string.Empty;
    }
}
