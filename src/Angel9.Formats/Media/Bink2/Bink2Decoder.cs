// Written for Angel9 from bink2-decoder's description of the format (docs/SPEC.md and
// docs/TABLES.md, Apache-2.0, see THIRD-PARTY-NOTICES.md); its tables are carried over as data.

using System.Buffers.Binary;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// Decodes the frames of one Bink 2 video, integer variant (revisions g and later; the game uses
/// n and j). Stateful: P frames build on the frame before, so it keeps the last frame as the
/// reference. Not thread-safe itself; the slices of a frame, the loop filter and the colour
/// conversion run on the thread pool.
/// </summary>
/// <remarks>
/// Per frame: the slices are decoded in parallel (2 to 8 per frame, as the video flags say),
/// then the in-loop filter runs over the planes in bands, then the margins of the planes are
/// refilled so the frame can serve as the next reference. Buffers are made once, so decoding
/// allocates nothing per frame once it runs.
/// </remarks>
public sealed class Bink2Decoder
{
    /// <summary>
    /// Frame flag: this frame codes no alpha plane; the plane is filled with the value in bits
    /// 24–31 of the frame flags. Found on the game's files, where bink2-decoder's description
    /// stops: with it, every slice of such frames ends where the slice table says, and the
    /// frames after them build clean masks on the filled plane (0xFF on clips that open on a
    /// white flash, 0 on clips that fade in from nothing, 0 on the last frame of fade-outs).
    /// </summary>
    public const int NoAlphaFlag = 0x80000;

    private readonly Bink2Video _video;
    private readonly int _codedWidth;
    private readonly int _codedHeight;
    private readonly int[] _sliceRows;      // S + 1 macroblock row boundaries
    private readonly long[] _sliceStart;    // bit where each slice starts, from the packet start
    private readonly int[] _sliceEnd;       // byte where each slice ends
    private readonly int[] _slack;
    private readonly Bink2Slice[] _slices;
    private readonly Bink2FrameContext _context = new();
    private readonly bool[] _rowFlags;
    private readonly bool[] _columnFlags;
    private readonly Bink2Parallel _parallel;
    private readonly (int Plane, int From, int To)[] _filterBands;
    private readonly (int Plane, int From, int To)[] _edgeBands;
    private readonly Action<int> _decodeSlice;
    private readonly Action<int> _filterBand;
    private readonly Action<int> _edgeBand;
    private readonly Action<int> _extendPlane;
    private readonly Action<int> _convertBand;
    private Bink2Frame _current;
    private Bink2Frame _reference;
    private Bink2LoopFilter.Settings _filter;
    private byte[] _packet;
    private byte[]? _bgra;
    private Memory<byte> _convertTarget;
    private int _convertStride;
    private int _convertBands;
    private int _next;

    /// <exception cref="NotSupportedException">The video uses the older float variant (revisions a, d and f).</exception>
    public Bink2Decoder(Bink2Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (video.Revision < 'g')
        {
            throw new NotSupportedException($"Bink 2 revision '{video.Revision}' (the float variant) is not supported.");
        }

        _video = video;
        _codedWidth = (video.Width + 31) & ~31;
        _codedHeight = (video.Height + 31) & ~31;
        int mbWidth = _codedWidth / 32;
        _sliceRows = SliceRows(video.Revision, video.Height, video.VideoFlags);
        int slices = _sliceRows.Length - 1;
        _sliceStart = new long[slices];
        _sliceEnd = new int[slices];
        _slack = new int[slices];
        _slices = new Bink2Slice[slices];
        for (int i = 0; i < slices; i++)
        {
            _slices[i] = new Bink2Slice(_context, mbWidth);
        }

        _current = new Bink2Frame(_codedWidth, _codedHeight, video.HasAlpha);
        _reference = new Bink2Frame(_codedWidth, _codedHeight, video.HasAlpha);
        int planes = _current.Planes.Length;
        _context.PlaneCount = planes;
        _context.Height16 = (video.Height + 15) & ~15;
        _context.Blocks = new Bink2BlockInfo[planes][];
        _context.BlockStride = new int[planes];
        for (int p = 0; p < planes; p++)
        {
            Bink2Plane plane = _current.Planes[p];
            _context.BlockStride[p] = plane.Width / 8;
            _context.Blocks[p] = new Bink2BlockInfo[(plane.Width / 8) * (plane.Height / 8)];
        }

        _rowFlags = new bool[(((video.Height + 15) & ~15) / 8) - 1];
        _columnFlags = new bool[(_codedWidth / 8) - 1];
        _packet = new byte[Math.Max(video.MaxFrameSize, 64)];
        _parallel = new Bink2Parallel(Math.Min(Environment.ProcessorCount, 32));

        // Bands for the loop filter: enough to keep every thread busy, but not so thin that the
        // per-band overhead shows.
        int luma = Math.Clamp(_codedHeight / 64, 1, 2 * _parallel.Threads);
        var bands = new List<(int, int, int)>();
        var edges = new List<(int, int, int)>();
        for (int p = 0; p < planes; p++)
        {
            int rows = _current.Planes[p].Height / 8;
            int count = Math.Min(rows, p is 1 or 2 ? Math.Max(1, luma / 2) : luma);
            for (int b = 0; b < count; b++)
            {
                bands.Add((p, rows * b / count, rows * (b + 1) / count));
                if (p != 3)
                {
                    edges.Add((p, rows * b / count, rows * (b + 1) / count));
                }
            }
        }

        _filterBands = [.. bands];
        _edgeBands = [.. edges];
        _decodeSlice = DecodeSlice;
        _filterBand = FilterBand;
        _edgeBand = EdgeBand;
        _extendPlane = p => _current.Planes[p].ExtendEdges();
        _convertBand = ConvertBand;
    }

    public Bink2Video Video => _video;

    /// <summary>The frame the next <see cref="DecodeNext"/> produces.</summary>
    public int NextFrame => _next;

    /// <summary>The frame now held, or −1 before any.</summary>
    public int DecodedFrame { get; private set; } = -1;

    /// <summary>How many slices each frame has.</summary>
    public int SliceCount => _slices.Length;

    /// <summary>
    /// Per slice of the last frame: bytes between where decoding stopped and where the slice
    /// ends. 0 … 3 means the decoder kept in step with the stream (slices are padded to 4 bytes).
    /// </summary>
    public ReadOnlySpan<int> LastSliceSlack => _slack;

    /// <summary>The frame flags word of the last frame's video packet.</summary>
    public int LastFrameFlags { get; private set; }

    /// <summary>Makes the next <see cref="DecodeNext"/> return <paramref name="frame"/>. Cheap: the work happens there.</summary>
    public void Seek(int frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frame, _video.FrameCount);
        _next = frame;
    }

    /// <summary>
    /// Decodes frame <see cref="NextFrame"/> and moves on to the one after. Right after the
    /// previous frame that is one frame's work; after a seek it decodes from the keyframe at or
    /// before the frame (or onward from the frame held, when that is closer).
    /// </summary>
    /// <exception cref="InvalidDataException">The frame does not decode. The frame then counts as decoded, damaged, and the next one can still be asked for.</exception>
    /// <exception cref="InvalidOperationException">Past the last frame.</exception>
    public void DecodeNext()
    {
        int target = _next;
        if (target >= _video.FrameCount)
        {
            throw new InvalidOperationException("There is no frame after the last one.");
        }

        int keyframe = _video.KeyframeAtOrBefore(target);
        int start = DecodedFrame >= 0 && target > DecodedFrame && keyframe <= DecodedFrame ? DecodedFrame + 1 : keyframe;
        _next = target + 1;
        for (int frame = start; frame <= target; frame++)
        {
            DecodeFrame(frame);
        }
    }

    /// <summary>
    /// The last decoded frame as BGRA, 8 bits per channel: straight alpha from the alpha plane,
    /// else 255. The conversion runs on several threads into a buffer of the decoder's own,
    /// which is then copied (a span cannot be handed to other threads); the array and memory
    /// overloads convert in place.
    /// </summary>
    /// <param name="destination">At least (height − 1) × stride + width × 4 bytes.</param>
    public void CopyToBgra(Span<byte> destination, int stride)
    {
        CheckTarget(destination.Length, stride);
        int size = _video.Width * 4 * _video.Height;
        _bgra ??= new byte[size];
        Convert(_bgra, _video.Width * 4);
        for (int y = 0; y < _video.Height; y++)
        {
            _bgra.AsSpan(y * _video.Width * 4, _video.Width * 4).CopyTo(destination.Slice(y * stride, _video.Width * 4));
        }
    }

    /// <summary>As <see cref="CopyToBgra(Span{byte}, int)"/>, converting straight into <paramref name="destination"/> on several threads.</summary>
    public void CopyToBgra(Memory<byte> destination, int stride)
    {
        CheckTarget(destination.Length, stride);
        Convert(destination, stride);
    }

    /// <summary>As <see cref="CopyToBgra(Memory{byte}, int)"/>.</summary>
    public void CopyToBgra(byte[] destination, int stride) => CopyToBgra(destination.AsMemory(), stride);

    private void CheckTarget(int length, int stride)
    {
        if (DecodedFrame < 0)
        {
            throw new InvalidOperationException("No frame has been decoded yet.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(stride, _video.Width * 4);
        if (length < ((long)(_video.Height - 1) * stride) + (_video.Width * 4))
        {
            throw new ArgumentException("The destination is too small for the picture.", "destination");
        }
    }

    private void Convert(Memory<byte> destination, int stride)
    {
        _convertTarget = destination;
        _convertStride = stride;
        _convertBands = Math.Clamp(_video.Height / 16, 1, 4 * _parallel.Threads);
        try
        {
            _parallel.Run(_convertBands, _convertBand);
        }
        finally
        {
            _convertTarget = default;
        }
    }

    private void ConvertBand(int band)
    {
        int height = _video.Height;
        int row0 = height * band / _convertBands, row1 = height * (band + 1) / _convertBands;
        Bink2Plane[] planes = _reference.Planes; // the last decoded frame
        Bink2Color.Convert(planes[0], planes[1], planes[2], planes.Length > 3 ? planes[3] : null, _video.Width, height,
            _convertTarget.Span, _convertStride, row0, row1);
    }

    /// <summary>The planes of the last decoded frame (Y, Cr, Cb and alpha if any), padded; for tests and tools.</summary>
    internal Bink2Frame Frame => _reference;

    private void DecodeFrame(int frame)
    {
        int size = _video.FrameSize(frame);
        if (_packet.Length < size)
        {
            _packet = new byte[size];
        }

        _video.ReadFrame(frame, _packet.AsSpan(0, size));
        int videoStart = _video.VideoPacketStart(_packet.AsSpan(0, size));
        bool keyframe = _video.IsKeyframe(frame);
        _context.Packet = _packet;
        _context.PacketStart = videoStart;
        _context.PacketLength = size - videoStart;
        _context.Keyframe = keyframe;
        _context.Current = _current;
        _context.Reference = _reference;
        bool failed = true;
        try
        {
            ParseHeader();
            _parallel.Run(_slices.Length, _decodeSlice);
            if (_context.PlaneCount < _current.Planes.Length)
            {
                // No alpha coded in this frame: the whole plane takes the value in the top byte
                // of the frame flags. Inferred from the game's files (see NoAlphaFlag).
                _current.Planes[3].Data.AsSpan().Fill((byte)(_context.FrameFlags >>> 24));
            }

            for (int i = 0; i < _slices.Length; i++)
            {
                _slack[i] = _slices[i].Slack;
            }

            _parallel.Run(_filterBands.Length, _filterBand);
            _parallel.Run(_edgeBands.Length, _edgeBand);
            failed = false;
        }
        finally
        {
            // Keep a damaged frame too, so the frames after it still have something to build on.
            _parallel.Run(_current.Planes.Length, _extendPlane);
            (_current, _reference) = (_reference, _current);
            DecodedFrame = frame;
            if (failed)
            {
                _slack.AsSpan().Fill(int.MinValue);
            }
        }
    }

    /// <summary>Frame flags, slice table and edge flag lists at the start of the video packet.</summary>
    private void ParseHeader()
    {
        ReadOnlySpan<byte> packet = _packet.AsSpan(_context.PacketStart, _context.PacketLength);
        int slices = _slices.Length;
        if (packet.Length < 4 * slices)
        {
            throw new InvalidDataException("Bink 2: the video packet is too short for its slice table.");
        }

        int flags = BinaryPrimitives.ReadInt32LittleEndian(packet);
        _context.FrameFlags = flags;

        // Frame flag 0x80000 on a video with alpha: the frame codes no alpha plane.
        _context.PlaneCount = _current.Planes.Length == 4 && (flags & NoAlphaFlag) != 0 ? 3 : _current.Planes.Length;
        LastFrameFlags = flags;
        int previous = 4 * slices;
        for (int i = 0; i < slices; i++)
        {
            int end = i + 1 < slices ? BinaryPrimitives.ReadInt32LittleEndian(packet[(4 + (4 * i))..]) : packet.Length;
            if (end < previous || end > packet.Length)
            {
                throw new InvalidDataException("Bink 2: bad slice offset.");
            }

            _sliceEnd[i] = end;
            _sliceStart[i] = i == 0 ? 0 : previous * 8L;
            previous = end;
        }

        var br = new Bink2BitReader(packet, 32L * slices);
        bool rows = false, columns = false;
        if ((flags & 0x10000) != 0)
        {
            if ((flags & 0x8000) == 0)
            {
                ReadEdgeFlags(ref br, _rowFlags);
                rows = true;
            }

            if ((flags & 0x4000) == 0)
            {
                ReadEdgeFlags(ref br, _columnFlags);
                columns = true;
            }
        }

        if (br.Overrun)
        {
            throw new InvalidDataException("Bink 2: the edge flags run past the packet.");
        }

        _sliceStart[0] = br.Position;
        _filter = new Bink2LoopFilter.Settings(flags, _context.Height16, rows ? _rowFlags : null, columns ? _columnFlags : null);
    }

    private void DecodeSlice(int i) => _slices[i].Decode(_sliceRows[i], _sliceRows[i + 1], _sliceStart[i], _sliceEnd[i]);

    private void FilterBand(int i)
    {
        (int p, int from, int to) = _filterBands[i];
        Bink2Plane plane = _current.Planes[p];
        Bink2LoopFilter.SmoothAndVertical(plane, p, _context.Blocks[p], _context.BlockStride[p], plane.Height / 8, _filter, from, to);
    }

    private void EdgeBand(int i)
    {
        (int p, int from, int to) = _edgeBands[i];
        Bink2LoopFilter.Horizontal(_current.Planes[p], p, _context.Blocks[p], _context.BlockStride[p], _filter, from, to);
    }

    /// <summary>
    /// Reads one edge flag list: either one raw bit per flag, or runs and literal groups of
    /// up to five flags. Both forms start at flag 0.
    /// </summary>
    internal static void ReadEdgeFlags(ref Bink2BitReader br, Span<bool> flags)
    {
        int count = flags.Length;
        if (!br.Bit())
        {
            for (int i = 0; i < count; i++)
            {
                flags[i] = br.Bit();
            }

            return;
        }

        const int None = 0, Literal = 1, Toggle = 2, Explicit = 3;
        int pos = 0, left = count, mode = None;
        bool flag = false;
        while (left > 0)
        {
            if (!br.Bit())
            {
                flag = mode == Toggle ? !flag : br.Bit();
                mode = Literal;
                int n = Math.Min(left, 5);
                flags[pos] = flag;
                for (int i = 1; i < n; i++)
                {
                    flags[pos + i] = br.Bit();
                }

                pos += n;
                left -= n;
                continue;
            }

            int w = left < 4 ? 2 : left < 16 ? 4 : 5;
            int run;
            if (mode == Toggle)
            {
                flag = !flag;
                run = w + 1;
            }
            else
            {
                flag = br.Bit();
                run = w + 2;
            }

            run = Math.Min(run, left);
            left -= run;
            if (left > 0)
            {
                int extra = Math.Min((int)br.Bits(w), left);
                left -= extra;
                run += extra;
                mode = extra == (1 << w) - 1 ? Explicit : Toggle;
            }

            flags.Slice(pos, run).Fill(flag);
            pos += run;
        }
    }

    /// <summary>Macroblock row boundaries of the slices: S + 1 values from 0 to the 32-aligned height / 32.</summary>
    internal static int[] SliceRows(char revision, int height, int videoFlags)
    {
        int h32 = (height + 31) & ~31;
        int[] bounds;
        if (revision >= 'h')
        {
            int s = (videoFlags & 3) switch
            {
                0 => 2,
                1 => 3,
                2 => 4,
                _ => 8,
            };
            bounds = new int[s];
            int start = 0, end = h32 + (32 * s) - 1;
            for (int i = 0; i < s - 1; i++)
            {
                start += ((end - start) / (s - i)) & ~31;
                end -= 32;
                bounds[i] = start;
            }

            bounds[s - 1] = h32;
        }
        else if (revision == 'g' && h32 < 128)
        {
            bounds = [h32];
        }
        else
        {
            bounds = [((height / 2) + 16) & ~31, h32];
        }

        var rows = new int[bounds.Length + 1];
        for (int i = 0; i < bounds.Length; i++)
        {
            rows[i + 1] = Math.Min(bounds[i], h32) / 32;
            if (rows[i + 1] < rows[i])
            {
                throw new InvalidDataException("Bink 2: slice boundaries out of order.");
            }
        }

        return rows;
    }
}
