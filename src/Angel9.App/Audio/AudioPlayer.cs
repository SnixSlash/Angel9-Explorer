using System.Diagnostics.CodeAnalysis;
using Angel9.Formats.Media;
using Silk.NET.OpenAL;

namespace Angel9.App.Audio;

/// <summary>
/// Plays one <see cref="IPcmSource"/> at a time through OpenAL Soft. A feeder thread keeps a few
/// short buffers queued, so playing starts within a buffer and seeking is quick. Sources with
/// more than two channels are mixed to stereo by a matrix the caller gives. Every method may be
/// called from any thread; <see cref="Ended"/> and <see cref="Failed"/> are raised on the feeder thread.
/// </summary>
public sealed unsafe class AudioPlayer : IDisposable
{
    private const int BufferFrames = 2048;
    private const int BufferCount = 4;

    private static readonly Lazy<(AudioPlayer? Player, string? Error)> SharedPlayer = new(Create);

    private readonly ALContext _alc;
    private readonly AL _al;
    private readonly Device* _device;
    private readonly Context* _context;
    private readonly uint _source;
    private readonly uint[] _buffers;
    private readonly Lock _gate = new();
    private readonly Queue<Queued> _queued = new();
    private readonly Stack<uint> _free = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _feeder;
    private short[] _pcm = new short[BufferFrames * 2];
    private float[] _read = new float[BufferFrames * 2];
    private IPcmSource? _current;
    private float[] _mix = [1, 1];
    private bool _playing;
    private bool _ended;
    private bool _disposed;
    private float _volume = 1;

    private AudioPlayer(ALContext alc, AL al, Device* device, Context* context)
    {
        _alc = alc;
        _al = al;
        _device = device;
        _context = context;
        _source = _al.GenSource();
        _buffers = _al.GenBuffers(BufferCount);
        foreach (uint buffer in _buffers)
        {
            _free.Push(buffer);
        }

        _feeder = new Thread(Feed) { IsBackground = true, Name = "Angel9 audio", Priority = ThreadPriority.AboveNormal };
        _feeder.Start();
    }

    /// <summary>Raised when the source has played to its end.</summary>
    public event Action? Ended;

    /// <summary>Raised when reading the source fails; playing stops.</summary>
    public event Action<string>? Failed;

    /// <summary>The player, or null if no audio device could be opened (see <see cref="Error"/>).</summary>
    public static AudioPlayer? Shared => SharedPlayer.Value.Player;

    /// <summary>Why <see cref="Shared"/> is null.</summary>
    public static string? Error => SharedPlayer.Value.Error;

    /// <summary>The source being played or paused, if any.</summary>
    public IPcmSource? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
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

    /// <summary>The frame of the source being heard now.</summary>
    public long Position
    {
        get
        {
            lock (_gate)
            {
                if (_current is null)
                {
                    return 0;
                }

                if (_queued.Count == 0)
                {
                    return _current.Position;
                }

                _al.GetSourceProperty(_source, GetSourceInteger.SampleOffset, out int offset);
                Queued front = _queued.Peek();
                return front.Start + Math.Min(offset, front.Frames);
            }
        }
    }

    /// <summary>The peak level (0–1) of what is being heard now, per output channel (left, right).</summary>
    public (float Left, float Right) Level
    {
        get
        {
            lock (_gate)
            {
                return _playing && _queued.Count > 0 ? (_queued.Peek().Left, _queued.Peek().Right) : (0, 0);
            }
        }
    }

    /// <summary>Output gain, 0–1.</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            lock (_gate)
            {
                _volume = Math.Clamp(value, 0, 1);
                _al.SetSourceProperty(_source, SourceFloat.Gain, _volume);
            }
        }
    }

    /// <summary>
    /// Plays <paramref name="source"/> from its position. <paramref name="mix"/> gives, per source
    /// channel, its gain into the left and right output (2 × channels values); null mixes mono to
    /// both sides and stereo as it is.
    /// </summary>
    public void Play(IPcmSource source, float[]? mix = null)
    {
        lock (_gate)
        {
            StopLocked();
            _current = source;
            _mix = mix ?? DefaultMix(source.Channels);
            if (_read.Length < BufferFrames * source.Channels)
            {
                _read = new float[BufferFrames * source.Channels];
            }

            _ended = false;
            // Queue two buffers now so sound starts at once; the feeder fills the rest.
            FillLocked(2);
            _al.SourcePlay(_source);
            _playing = true;
        }

        _wake.Set();
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_playing)
            {
                _al.SourcePause(_source);
                _playing = false;
            }
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_current is null || _playing)
            {
                return;
            }

            if (_ended)
            {
                SeekLocked(0);
            }

            if (_queued.Count == 0)
            {
                FillLocked(2);
            }

            _al.SourcePlay(_source);
            _playing = true;
        }

        _wake.Set();
    }

    /// <summary>Moves to <paramref name="frame"/> of the current source, playing on if it was.</summary>
    public void Seek(long frame)
    {
        lock (_gate)
        {
            SeekLocked(frame);
        }

        _wake.Set();
    }

    /// <summary>Stops and lets go of the current source (it is not disposed).</summary>
    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
            _current = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();
        }

        _wake.Set();
        _feeder.Join(500);
        _al.DeleteSource(_source);
        _al.DeleteBuffers(_buffers);
        _alc.MakeContextCurrent(null);
        _alc.DestroyContext(_context);
        _alc.CloseDevice(_device);
        _wake.Dispose();
    }

    /// <summary>Mono to both sides; stereo as it is; more channels as pairs, each pair left and right, quieter so stems add up without clipping.</summary>
    public static float[] DefaultMix(int channels)
    {
        float[] mix = new float[channels * 2];
        if (channels == 1)
        {
            mix[0] = mix[1] = 1;
            return mix;
        }

        float gain = channels <= 2 ? 1 : 1 / MathF.Sqrt(channels / 2f);
        for (int c = 0; c < channels; c++)
        {
            mix[(c * 2) + (c % 2)] = gain;
        }

        return mix;
    }

    private static (AudioPlayer?, string?) Create()
    {
        try
        {
            ALContext alc = ALContext.GetApi(soft: true);
            AL al = AL.GetApi(soft: true);
            Device* device = alc.OpenDevice(string.Empty);
            if (device == null)
            {
                return (null, "No audio output device could be opened.");
            }

            Context* context = alc.CreateContext(device, null);
            if (context == null || !alc.MakeContextCurrent(context))
            {
                alc.CloseDevice(device);
                return (null, "The audio output could not be set up.");
            }

            var player = new AudioPlayer(alc, al, device, context);
            // OpenAL Soft fails fast (0xC0000409) if the process ends with its device still open.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => player.Dispose();
            return (player, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException or FileNotFoundException)
        {
            return (null, $"OpenAL Soft could not be loaded: {ex.Message}");
        }
    }

    private void SeekLocked(long frame)
    {
        if (_current is null)
        {
            return;
        }

        bool playing = _playing;
        _al.SourceStop(_source);
        UnqueueAllLocked();
        _current.Seek(frame);
        _ended = false;
        if (playing)
        {
            FillLocked(2);
            _al.SourcePlay(_source);
        }
    }

    private void StopLocked()
    {
        _al.SourceStop(_source);
        UnqueueAllLocked();
        _playing = false;
    }

    private void UnqueueAllLocked()
    {
        _al.GetSourceProperty(_source, GetSourceInteger.BuffersQueued, out int queued);
        if (queued > 0)
        {
            uint[] done = new uint[queued];
            _al.SourceUnqueueBuffers(_source, done);
        }

        // Rebuild the free list from scratch: every buffer is free once the source holds none.
        _queued.Clear();
        _free.Clear();
        foreach (uint buffer in _buffers)
        {
            _free.Push(buffer);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "A failing source must stop playing, not end the feeder thread.")]
    private void Feed()
    {
        while (true)
        {
            _wake.WaitOne(10);
            Action? raise = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (_current is null || !_playing)
                {
                    continue;
                }

                _al.GetSourceProperty(_source, GetSourceInteger.BuffersProcessed, out int processed);
                if (processed > 0)
                {
                    uint[] done = new uint[processed];
                    _al.SourceUnqueueBuffers(_source, done);
                    foreach (uint buffer in done)
                    {
                        _free.Push(buffer);
                        if (_queued.Count > 0)
                        {
                            _queued.Dequeue();
                        }
                    }
                }

                try
                {
                    FillLocked(BufferCount);
                }
                catch (Exception ex)
                {
                    StopLocked();
                    string message = ex.Message;
                    raise = () => Failed?.Invoke(message);
                }

                _al.GetSourceProperty(_source, GetSourceInteger.SourceState, out int state);
                if (raise is null && (SourceState)state != SourceState.Playing)
                {
                    if (_queued.Count > 0)
                    {
                        // It ran dry (the decoder fell behind): carry on.
                        _al.SourcePlay(_source);
                    }
                    else if (_ended)
                    {
                        _playing = false;
                        raise = () => Ended?.Invoke();
                    }
                }
            }

            raise?.Invoke();
        }
    }

    /// <summary>Decodes into free buffers until <paramref name="target"/> are queued or the source ends.</summary>
    private void FillLocked(int target)
    {
        if (_current is not { } source)
        {
            return;
        }

        int channels = source.Channels;
        while (_queued.Count < target && _free.Count > 0 && !_ended)
        {
            long start = source.Position;
            int frames = 0;
            while (frames < BufferFrames)
            {
                int n = source.Read(_read.AsSpan(frames * channels, (BufferFrames - frames) * channels));
                if (n == 0)
                {
                    _ended = true;
                    break;
                }

                frames += n;
            }

            if (frames == 0)
            {
                break;
            }

            (float left, float right) = MixLocked(frames, channels);
            uint buffer = _free.Pop();
            fixed (short* data = _pcm)
            {
                _al.BufferData(buffer, BufferFormat.Stereo16, data, frames * 4, source.SampleRate);
            }

            _al.SourceQueueBuffers(_source, [buffer]);
            _queued.Enqueue(new Queued(start, frames, left, right));
        }
    }

    private (float Left, float Right) MixLocked(int frames, int channels)
    {
        if (_pcm.Length < frames * 2)
        {
            _pcm = new short[frames * 2];
        }

        float peakLeft = 0, peakRight = 0;
        for (int f = 0; f < frames; f++)
        {
            float left = 0, right = 0;
            int at = f * channels;
            for (int c = 0; c < channels; c++)
            {
                float sample = _read[at + c];
                left += sample * _mix[c * 2];
                right += sample * _mix[(c * 2) + 1];
            }

            peakLeft = MathF.Max(peakLeft, MathF.Abs(left));
            peakRight = MathF.Max(peakRight, MathF.Abs(right));
            _pcm[f * 2] = WavWriter.ToInt16(left);
            _pcm[(f * 2) + 1] = WavWriter.ToInt16(right);
        }

        return (Math.Min(1, peakLeft), Math.Min(1, peakRight));
    }

    private readonly record struct Queued(long Start, int Frames, float Left, float Right);
}
