using System.Diagnostics;
using Angel9.App.Audio;
using Angel9.Formats.Media;
using Angel9.Formats.Media.Bink2;

namespace Angel9.App.ViewModels;

/// <summary>Interleaved samples held in memory, as an <see cref="IPcmSource"/>.</summary>
public sealed class ArrayPcmSource(float[] samples, int channels, int sampleRate) : IPcmSource
{
    public int Channels { get; } = Math.Max(1, channels);

    public float[] Samples => samples;

    public int SampleRate { get; } = sampleRate;

    public long Length => samples.Length / Channels;

    public long Position { get; private set; }

    public int Read(Span<float> destination)
    {
        int frames = (int)Math.Min(destination.Length / Channels, Length - Position);
        samples.AsSpan((int)(Position * Channels), frames * Channels).CopyTo(destination);
        Position += frames;
        return frames;
    }

    public void Seek(long frame) => Position = Math.Clamp(frame, 0, Length);

    public void Dispose()
    {
    }
}

/// <summary>
/// Plays a Bink 2 video: a thread of its own decodes frames in order and keeps to the clock of
/// the video's first audio track as the player plays it (or to a stopwatch when it has none),
/// skipping the colour conversion of frames that come too late. The newest frame waits in a
/// buffer for the view to copy (<see cref="TakeFrame"/>). Seeking decodes from the keyframe
/// before the target.
/// </summary>
public sealed class VideoSession : IDisposable
{
    private readonly Bink2Video _video;
    private readonly Bink2Decoder _decoder;
    private readonly Thread _thread;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly int _stride;
    private byte[] _front;
    private byte[] _back;
    private int _frontFrame = -1;
    private int _frontVersion;
    private int _seekTo = -1;
    private int _step;
    private bool _playing;
    private bool _disposed;
    private readonly Stopwatch _clock = new();
    private double _clockStart;
    private IPcmSource? _sound;

    public VideoSession(Bink2Video video)
    {
        _video = video;
        _decoder = new Bink2Decoder(video);
        _stride = video.Width * 4;
        _front = new byte[_stride * video.Height];
        _back = new byte[_stride * video.Height];
        _thread = new Thread(Run) { IsBackground = true, Name = "Angel9 video" };
        _thread.Start();
        Seek(0);
    }

    public Bink2Video Video => _video;

    public int Width => _video.Width;

    public int Height => _video.Height;

    /// <summary>The sound played with the video, once decoded; null if it has none (or none decodable).</summary>
    public IPcmSource? Sound
    {
        get
        {
            lock (_gate)
            {
                return _sound;
            }
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
            {
                return _playing;
            }
        }
    }

    /// <summary>The frame shown last.</summary>
    public int Frame
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(0, _frontFrame);
            }
        }
    }

    /// <summary>Why decoding stopped, if it did.</summary>
    public string? Error { get; private set; }

    /// <summary>Decodes the first audio track (Bink Audio DCT) for playing along. Slow for long videos: call it off the UI thread.</summary>
    public void PrepareSound()
    {
        if (_video.AudioTracks.Count == 0 || !_video.AudioTracks[0].IsDct)
        {
            return;
        }

        float[] samples = Bink2Audio.DecodeTrack(_video, 0, out int channels, out int rate);
        lock (_gate)
        {
            _sound = new ArrayPcmSource(samples, channels, rate);
        }
    }

    /// <summary>Copies the newest frame into <paramref name="destination"/> (BGRA, rows of width × 4) if it is newer than <paramref name="version"/>.</summary>
    public bool TakeFrame(Span<byte> destination, ref int version)
    {
        lock (_gate)
        {
            if (_frontVersion == version || _frontFrame < 0)
            {
                return false;
            }

            _front.AsSpan().CopyTo(destination);
            version = _frontVersion;
            return true;
        }
    }

    /// <summary>A copy of the frame shown last, as RGBA, for saving.</summary>
    public byte[] FrameRgba()
    {
        byte[] rgba;
        lock (_gate)
        {
            rgba = (byte[])_front.Clone();
        }

        for (int i = 0; i < rgba.Length; i += 4)
        {
            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
        }

        return rgba;
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_playing)
            {
                return;
            }

            if (_frontFrame >= _video.FrameCount - 1)
            {
                _seekTo = 0;
            }

            _playing = true;
            _clockStart = (_seekTo >= 0 ? _seekTo : _frontFrame + 1) / _video.FramesPerSecond;
            _clock.Restart();
            if (_sound is { } sound && AudioPlayer.Shared is { } player)
            {
                sound.Seek((long)(_clockStart * sound.SampleRate));
                player.Play(sound);
            }
        }

        _wake.Set();
    }

    public void Pause()
    {
        lock (_gate)
        {
            _playing = false;
            _clock.Stop();
            if (_sound is { } sound && AudioPlayer.Shared is { } player && player.Current == sound)
            {
                player.Pause();
            }
        }
    }

    /// <summary>Shows <paramref name="frame"/>, playing on from there if playing.</summary>
    public void Seek(int frame)
    {
        lock (_gate)
        {
            _seekTo = Math.Clamp(frame, 0, _video.FrameCount - 1);
            _step = 0;
            _clockStart = _seekTo / _video.FramesPerSecond;
            _clock.Restart();
            if (_playing && _sound is { } sound && AudioPlayer.Shared is { } player && player.Current == sound)
            {
                player.Seek((long)(_clockStart * sound.SampleRate));
            }
        }

        _wake.Set();
    }

    /// <summary>Pauses and moves one frame on (or back, which decodes from the keyframe before it).</summary>
    public void Step(int frames)
    {
        Pause();
        lock (_gate)
        {
            int target = Math.Clamp(Math.Max(0, _frontFrame) + frames, 0, _video.FrameCount - 1);
            if (frames == 1 && _decoder.NextFrame == target)
            {
                _step = 1;
            }
            else
            {
                _seekTo = target;
            }
        }

        _wake.Set();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_sound is { } sound && AudioPlayer.Shared is { } player && player.Current == sound)
            {
                player.Stop();
            }
        }

        _wake.Set();
        _thread.Join(1000);
        _wake.Dispose();
    }

    /// <summary>The frame the clock says should show now.</summary>
    private int ClockFrameLocked()
    {
        double seconds = _sound is { } sound && AudioPlayer.Shared is { } player && player.Current == sound && player.IsPlaying
            ? player.Position / (double)sound.SampleRate
            : _clockStart + _clock.Elapsed.TotalSeconds;
        return (int)Math.Floor(seconds * _video.FramesPerSecond);
    }

    private void Run()
    {
        while (true)
        {
            int seek, due;
            bool step, playing;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                seek = _seekTo;
                _seekTo = -1;
                step = _step != 0;
                _step = 0;
                playing = _playing;
                due = playing ? ClockFrameLocked() : -1;
            }

            try
            {
                if (seek >= 0)
                {
                    _decoder.Seek(seek);
                    while (_decoder.NextFrame <= seek)
                    {
                        _decoder.DecodeNext();
                    }

                    Publish();
                    continue;
                }

                if (step && _decoder.NextFrame < _video.FrameCount)
                {
                    _decoder.DecodeNext();
                    Publish();
                    continue;
                }

                if (playing && _decoder.NextFrame < _video.FrameCount && due >= _decoder.NextFrame)
                {
                    // Behind: decode the frames that are already late without showing them.
                    while (_decoder.NextFrame < Math.Min(due, _video.FrameCount - 1))
                    {
                        _decoder.DecodeNext();
                    }

                    _decoder.DecodeNext();
                    Publish();

                    continue;
                }

                if (playing && _decoder.NextFrame >= _video.FrameCount)
                {
                    lock (_gate)
                    {
                        _playing = false;
                        _clock.Stop();
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                Error = ex.Message;
                lock (_gate)
                {
                    _playing = false;
                }
            }

            // Wait for the next frame's time, or for a command.
            int wait = 50;
            if (playing)
            {
                double next = _decoder.NextFrame / _video.FramesPerSecond;
                double now;
                lock (_gate)
                {
                    now = ClockFrameLocked() / _video.FramesPerSecond;
                }

                wait = (int)Math.Clamp((next - now) * 1000, 1, 50);
            }

            _wake.WaitOne(wait);
        }
    }

    private void Publish()
    {
        _decoder.CopyToBgra(_back, _stride);
        lock (_gate)
        {
            (_front, _back) = (_back, _front);
            _frontFrame = _decoder.DecodedFrame;
            _frontVersion++;
        }
    }
}
