// Written for Angel9 from bink2-decoder's description of the format (docs/SPEC.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md).

using System.Numerics;
using System.Runtime.CompilerServices;

namespace Angel9.Formats.Media.Bink2;

/// <summary>What all slices of the frame being decoded share.</summary>
internal sealed class Bink2FrameContext
{
    public Bink2Frame Current = null!;
    public Bink2Frame Reference = null!;
    public bool Keyframe;
    public int FrameFlags;

    /// <summary>The frame's bytes; the video packet is <see cref="PacketStart"/> … + <see cref="PacketLength"/>.</summary>
    public byte[] Packet = [];
    public int PacketStart;
    public int PacketLength;

    /// <summary>Loop filter information per plane, one entry per 8×8 block, rows of <see cref="BlockStride"/>.</summary>
    public Bink2BlockInfo[][] Blocks = [];
    public int[] BlockStride = [];

    /// <summary>The picture height rounded up to 16: quadrants at or below it are hidden.</summary>
    public int Height16;

    /// <summary>Planes coded in this frame: 3, or 4 with alpha (a frame can leave alpha out).</summary>
    public int PlaneCount;
}

/// <summary>
/// Decodes the macroblock rows of one slice (integer variant, revisions g and later). A slice
/// starts at a known byte, reads only the reference frame and writes only its own rows, so the
/// slices of a frame can run on different threads, each with a decoder of its own.
/// </summary>
internal sealed class Bink2Slice
{
    public const int Intra = 0;
    public const int Skip = 1;
    public const int Motion = 2;
    public const int Residue = 3;

    private const int MaxQ = 36;

    // Neighbours of each block for DC prediction: (source, index) for left, top and top-left,
    // where the source is 0 = this macroblock, 1 = left, 2 = top, 3 = top-left.
    private static readonly byte[] LumaNeighbours = BuildNeighbours(luma: true);
    private static readonly byte[] ChromaNeighbours = BuildNeighbours(luma: false);

    private readonly Bink2FrameContext _f;
    private readonly int _mbWidth;

    // Two macroblock rows of state, current and previous; slot = row * width + column.
    private readonly byte[] _type;
    private readonly int[] _intraQ;
    private readonly int[] _interQ;
    private readonly int[] _mv;   // 8 per slot: x, y of quadrants 0 … 3
    private readonly int[] _dc;   // 64 per slot: 16 per plane

    private readonly uint[] _cbp = new uint[8];   // running pattern per (plane, intra = 0 / inter = 1)
    private readonly byte[] _lru = new byte[4];
    private readonly short[] _coef = new short[64];
    private readonly int[] _residual = new int[16];
    private readonly int[] _deltas = new int[8];

    public Bink2Slice(Bink2FrameContext frame, int mbWidth)
    {
        _f = frame;
        _mbWidth = mbWidth;
        _type = new byte[2 * mbWidth];
        _intraQ = new int[2 * mbWidth];
        _interQ = new int[2 * mbWidth];
        _mv = new int[2 * mbWidth * 8];
        _dc = new int[2 * mbWidth * 64];
    }

    /// <summary>Bytes between where the last decode stopped and where the slice ends (0 … 3 when in step; negative if it read on).</summary>
    public int Slack { get; private set; }

    /// <summary>Decodes macroblock rows [<paramref name="firstRow"/>, <paramref name="endRow"/>).</summary>
    /// <param name="startBit">Where the slice's bits start, from the start of the packet.</param>
    /// <param name="endByte">Where the next slice starts, from the start of the packet.</param>
    /// <exception cref="InvalidDataException">The slice does not decode.</exception>
    public void Decode(int firstRow, int endRow, long startBit, int endByte)
    {
        var br = new Bink2BitReader(_f.Packet.AsSpan(_f.PacketStart, _f.PacketLength), startBit);
        int cur = 0, prev = 1;
        for (int mby = firstRow; mby < endRow; mby++)
        {
            Array.Clear(_cbp);
            _lru[0] = Motion;
            _lru[1] = Residue;
            _lru[2] = Skip;
            _lru[3] = Intra;
            for (int mbx = 0; mbx < _mbWidth; mbx++)
            {
                DecodeMacroblock(ref br, mbx, mby, mby == firstRow, cur, prev);
            }

            if (br.Overrun)
            {
                throw new InvalidDataException($"Bink 2: macroblock row {mby} reads past the end of the frame.");
            }

            (cur, prev) = (prev, cur);
        }

        Slack = endByte - (int)((br.Position + 7) >> 3);
    }

    private void DecodeMacroblock(ref Bink2BitReader br, int mbx, int mby, bool topEdge, int cur, int prev)
    {
        bool leftEdge = mbx == 0;
        int me = (cur * _mbWidth) + mbx;
        int type = _f.Keyframe ? Intra : ReadType(ref br);
        _type[me] = (byte)type;
        if (type == Intra)
        {
            RefreshNeighbours(mbx, mby, topEdge, me, prev);
        }

        int left = leftEdge ? -1 : me - 1;
        int top = topEdge ? -1 : (prev * _mbWidth) + mbx;
        int topLeft = topEdge || leftEdge ? -1 : top - 1;
        int intraQ = PredictQ(_intraQ, left, top, topLeft);
        int interQ = PredictQ(_interQ, left, top, topLeft);
        Span<int> vectors = _mv.AsSpan(me * 8, 8);
        switch (type)
        {
            case Intra:
                _deltas.AsSpan().Clear();
                PredictVectors(4, _deltas, left, top, topLeft, vectors);
                _interQ[me] = interQ;
                intraQ += ReadDq(ref br);
                if ((uint)intraQ > MaxQ)
                {
                    throw new InvalidDataException("Bink 2: intra quantiser out of range.");
                }

                _intraQ[me] = intraQ;
                for (int p = 0; p < _f.PlaneCount; p++)
                {
                    DecodePlane(ref br, p, intra: true, intraQ, me, left, top, topLeft, mbx, mby);
                }

                break;

            case Skip:
                _intraQ[me] = intraQ;
                _interQ[me] = interQ;
                vectors.Clear();
                SkipMacroblock(mbx, mby);
                RecordInter(mbx, mby, vectors);
                break;

            default:
                _intraQ[me] = intraQ;
                int count = ReadDeltas(ref br, _deltas);
                PredictVectors(count, _deltas, left, top, topLeft, vectors);
                if (type == Residue)
                {
                    interQ += ReadDq(ref br);
                    if ((uint)interQ > MaxQ)
                    {
                        throw new InvalidDataException("Bink 2: inter quantiser out of range.");
                    }
                }

                _interQ[me] = interQ;
                MotionCompensate(mbx, mby, vectors);
                RecordInter(mbx, mby, vectors);
                if (type == Residue)
                {
                    DecodePlane(ref br, 0, intra: false, interQ, me, -1, -1, -1, mbx, mby);
                    if (br.Bit())
                    {
                        DecodePlane(ref br, 1, intra: false, interQ, me, -1, -1, -1, mbx, mby);
                        DecodePlane(ref br, 2, intra: false, interQ, me, -1, -1, -1, mbx, mby);
                    }
                    else
                    {
                        _cbp[3] = 0;
                        _cbp[5] = 0;
                    }

                    if (_f.PlaneCount == 4)
                    {
                        DecodePlane(ref br, 3, intra: false, interQ, me, -1, -1, -1, mbx, mby);
                    }
                }

                break;
        }
    }

    // ------------------------------------------------------------------ syntax

    /// <summary>The macroblock type, from a short list kept in recently-used order.</summary>
    private int ReadType(ref Bink2BitReader br)
    {
        byte[] lru = _lru;
        switch (br.Zeros(3))
        {
            case 0:
                return lru[0];
            case 1:
                (lru[0], lru[1]) = (lru[1], lru[0]);
                return lru[0];
            case 2:
                (lru[2], lru[3]) = (lru[3], lru[2]);
                return lru[2];
            default:
                (lru[1], lru[2]) = (lru[2], lru[1]);
                return lru[1];
        }
    }

    internal static int ReadDq(ref Bink2BitReader br)
    {
        int n = br.Zeros(4);
        if (n == 3)
        {
            n += br.Bit() ? 1 : 0;
        }
        else if (n == 4)
        {
            n += (int)br.Bits(5) + 1;
        }

        return n != 0 && br.Bit() ? -n : n;
    }

    /// <summary>Left, else top, else the median of top, left and top-left; 16 with neither.</summary>
    private static int PredictQ(int[] q, int left, int top, int topLeft)
    {
        if (left < 0)
        {
            return top < 0 ? 16 : q[top];
        }

        return top < 0 ? q[left] : Median(q[top], q[left], q[topLeft]);
    }

    internal static uint ReadLumaCbp(ref Bink2BitReader br, uint previous, int frameFlags)
    {
        int k = BitOperations.PopCount(previous & 0xFFFF);
        bool invert = false;
        if (k > 7)
        {
            k = 16 - k;
            invert = true;
        }

        uint cbp = 0;
        if (!br.Bit())
        {
            if (k < 4)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (!br.Bit())
                    {
                        cbp |= br.Bits(4) << (4 * i);
                    }
                }
            }
            else
            {
                cbp = br.Bits(16);
            }
        }

        if (invert)
        {
            cbp ^= 0xFFFF;
        }

        if (((frameFlags & 0x40000) == 0 || cbp != 0) && br.Bit())
        {
            cbp |= cbp << 16;
        }

        return cbp;
    }

    internal static uint ReadChromaCbp(ref Bink2BitReader br, uint previous)
    {
        uint cbp = (previous & 0xF0000) | (BitOperations.PopCount(previous & 0xF) >= 2 ? 0xFu : 0);
        if (!br.Bit())
        {
            cbp = br.Bits(4);
            if (br.Bit())
            {
                cbp |= cbp << 16;
            }
        }

        return cbp;
    }

    /// <summary>The DC residuals of <paramref name="n"/> blocks, scaled.</summary>
    internal static void ReadDcResiduals(ref Bink2BitReader br, int n, int q, Span<int> residual)
    {
        residual[..n].Clear();
        if (!br.Bit())
        {
            return;
        }

        int scale = Bink2Tables.DcScale[Math.Max(q, 8)];
        for (int i = 0; i < n; i++)
        {
            int c = br.Ones(12);
            if (c > 3)
            {
                c = (1 << (c - 3)) + (int)br.Bits(c - 3) + 2;
            }

            if (c != 0 && br.Bit())
            {
                c = -c;
            }

            residual[i] = ((c * scale) + 512) >> 10;
        }
    }

    /// <summary>The AC coefficients of one block into <paramref name="coef"/> (cleared first); returns how many levels were read.</summary>
    internal static int ReadAc(ref Bink2BitReader br, Span<short> coef, Bink2Vlc runs, ReadOnlySpan<int> matrix, int shift)
    {
        coef.Clear();
        ReadOnlySpan<byte> scan = Bink2Tables.Scan;
        int pos = 1, pending = 0, count = 0;
        while (pos < 64)
        {
            if (--pending < 1)
            {
                int s = br.Read(runs);
                pending = s == 13 ? 7 : 0;
                pos += s switch
                {
                    <= 10 => s,
                    11 => (int)br.Bits(6),
                    12 => 64,
                    _ => 0,
                };
                if (pos >= 64)
                {
                    break;
                }
            }

            int v = br.Ones(12) + 1;
            if (v > 3)
            {
                v = (int)br.Bits(v - 3) + (1 << (v - 3)) + 2;
            }

            if (br.Bit())
            {
                v = -v;
            }

            int i = scan[pos];
            coef[i] = (short)(((((long)v * matrix[i]) << shift) + 64) >> 7);
            count++;
            pos++;
        }

        return count;
    }

    /// <summary>Motion vector deltas: 1 or 4 vectors, all x parts first. Returns the count.</summary>
    internal static int ReadDeltas(ref Bink2BitReader br, Span<int> deltas)
    {
        int n = br.Bit() ? 1 : 4;
        deltas.Clear();
        for (int c = 0; c < 2; c++)
        {
            for (int j = 0; j < n; j++)
            {
                int s = br.Read(Bink2Tables.Motion);
                int d;
                if (s <= 7)
                {
                    d = s;
                }
                else if (s <= 14)
                {
                    d = s - 15;
                }
                else
                {
                    int w = br.Zeros(12) + 4;
                    int u = (int)br.Bits(w) + (1 << w) - 1;
                    d = (u & 1) != 0 ? -(u >> 1) - 1 : u >> 1;
                }

                deltas[(2 * j) + c] = d;
            }
        }

        return n;
    }

    // ------------------------------------------------------------------ prediction

    /// <summary>Adds the predicted vectors of the neighbours to the deltas, x and y separately.</summary>
    private void PredictVectors(int n, ReadOnlySpan<int> d, int left, int top, int topLeft, Span<int> output)
    {
        ReadOnlySpan<int> none = stackalloc int[8];
        ReadOnlySpan<int> l = left < 0 ? none : _mv.AsSpan(left * 8, 8);
        ReadOnlySpan<int> t = top < 0 ? none : _mv.AsSpan(top * 8, 8);
        ReadOnlySpan<int> tl = topLeft < 0 ? none : _mv.AsSpan(topLeft * 8, 8);
        PredictVectors(n, d, left < 0, top < 0, l, t, tl, output);
    }

    internal static void PredictVectors(int n, ReadOnlySpan<int> d, bool leftEdge, bool topEdge,
        ReadOnlySpan<int> l, ReadOnlySpan<int> t, ReadOnlySpan<int> tl, Span<int> output)
    {
        for (int c = 0; c < 2; c++)
        {
            int l0 = l[c], l1 = l[2 + c], l3 = l[6 + c];
            int t0 = t[c], t2 = t[4 + c], t3 = t[6 + c];
            int tl3 = tl[6 + c];
            int d0 = d[c], d1 = d[2 + c], d2 = d[4 + c], d3 = d[6 + c];
            if (n == 1)
            {
                int p = (topEdge, leftEdge) switch
                {
                    (true, true) => 0,
                    (true, false) => Median(l0, l1, l3),
                    (false, true) => Median(t0, t2, t3),
                    _ => Median(tl3, t2, l1),
                };
                output[c] = output[2 + c] = output[4 + c] = output[6 + c] = d0 + p;
                continue;
            }

            int c0, c1, c2;
            if (!topEdge && !leftEdge)
            {
                c0 = d0 + Median(t2, tl3, l1);
                c1 = d1 + Median(t2, t3, c0);
                c2 = d2 + Median(l1, l3, c0);
            }
            else if (!topEdge)
            {
                c0 = d0 + Median(t0, t2, t3);
                c1 = d1 + Median(t2, t3, c0);
                c2 = d2 + Median(t2, c0, c1);
            }
            else if (!leftEdge)
            {
                c0 = d0 + Median(l0, l1, l3);
                c2 = d2 + Median(l1, l3, c0);
                c1 = d1 + Median(l1, c0, c2);
            }
            else
            {
                c0 = d0;
                c1 = d1 + d0;
                c2 = d2 + d0;
            }

            output[c] = c0;
            output[2 + c] = c1;
            output[4 + c] = c2;
            output[6 + c] = d3 + Median(c0, c1, c2);
        }
    }

    /// <summary>
    /// DC prediction: in coding order, each block from its left, top and top-left neighbours
    /// (inside the macroblock, or in the neighbouring macroblocks when given), then the residual
    /// is added and the result clamped.
    /// </summary>
    internal static void PredictDc(bool luma, ReadOnlySpan<int> residual, Span<int> dc, ReadOnlySpan<int> left, ReadOnlySpan<int> top,
        ReadOnlySpan<int> topLeft, int fallback, int lo, int hi)
    {
        ReadOnlySpan<byte> table = luma ? LumaNeighbours : ChromaNeighbours;
        int n = luma ? 16 : 4;
        for (int k = 0; k < n; k++)
        {
            ReadOnlySpan<byte> e = table.Slice(6 * k, 6);
            bool hasL = Pick(e[0], e[1], dc, left, top, topLeft, out int l);
            bool hasT = Pick(e[2], e[3], dc, left, top, topLeft, out int t);
            int p;
            if (hasL && hasT)
            {
                Pick(e[4], e[5], dc, left, top, topLeft, out int tl);
                int min = Math.Min(Math.Min(l, t), tl), max = Math.Max(Math.Max(l, t), tl);
                p = Math.Clamp(l + t - tl, min, max);
            }
            else
            {
                p = hasL ? l : hasT ? t : fallback;
            }

            dc[k] = Math.Clamp(p + residual[k], lo, hi);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Pick(int source, int index, ReadOnlySpan<int> self, ReadOnlySpan<int> left, ReadOnlySpan<int> top, ReadOnlySpan<int> topLeft, out int value)
    {
        ReadOnlySpan<int> from = source switch
        {
            0 => self,
            1 => left,
            2 => top,
            _ => topLeft,
        };
        if (from.IsEmpty)
        {
            value = 0;
            return false;
        }

        value = from[index];
        return true;
    }

    private static byte[] BuildNeighbours(bool luma)
    {
        int g = luma ? 4 : 2;
        int n = g * g;
        ReadOnlySpan<byte> zorder = Bink2Tables.ZOrder;
        var inverse = new int[16];
        for (int k = 0; k < 16; k++)
        {
            inverse[zorder[k]] = k;
        }

        int Index(int row, int col) => luma ? inverse[(row * 4) + col] : (row * 2) + col;
        var table = new byte[6 * n];
        for (int k = 0; k < n; k++)
        {
            int row = luma ? zorder[k] >> 2 : k >> 1;
            int col = luma ? zorder[k] & 3 : k & 1;
            (int Source, int Index) l = col > 0 ? (0, Index(row, col - 1)) : (1, Index(row, g - 1));
            (int Source, int Index) t = row > 0 ? (0, Index(row - 1, col)) : (2, Index(g - 1, col));
            (int Source, int Index) tl = (row > 0, col > 0) switch
            {
                (true, true) => (0, Index(row - 1, col - 1)),
                (false, false) => (3, Index(g - 1, g - 1)),
                (false, true) => (2, Index(g - 1, col - 1)),
                (true, false) => (1, Index(row - 1, g - 1)),
            };
            table[6 * k] = (byte)l.Source;
            table[(6 * k) + 1] = (byte)l.Index;
            table[(6 * k) + 2] = (byte)t.Source;
            table[(6 * k) + 3] = (byte)t.Index;
            table[(6 * k) + 4] = (byte)tl.Source;
            table[(6 * k) + 5] = (byte)tl.Index;
        }

        return table;
    }

    /// <summary>
    /// Before an INTRA macroblock: recomputes from the decoded pixels the DCs of the left, top
    /// and top-left neighbours that are not INTRA themselves (they hold no usable DCs otherwise).
    /// The format also lists the top-right neighbour on the left edge; that one never changes a
    /// prediction (it is refreshed again before it is used), so it is left out.
    /// </summary>
    private void RefreshNeighbours(int mbx, int mby, bool topEdge, int me, int prev)
    {
        bool leftEdge = mbx == 0;
        if (!topEdge && !leftEdge)
        {
            Refresh((prev * _mbWidth) + mbx - 1, mbx - 1, mby - 1);
        }

        if (!leftEdge)
        {
            Refresh(me - 1, mbx - 1, mby);
        }

        if (!topEdge)
        {
            Refresh((prev * _mbWidth) + mbx, mbx, mby - 1);
        }
    }

    private void Refresh(int slot, int mbx, int mby)
    {
        if (_type[slot] == Intra)
        {
            return;
        }

        ReadOnlySpan<byte> zorder = Bink2Tables.ZOrder;
        for (int p = 0; p < _f.PlaneCount; p++)
        {
            Bink2Plane plane = _f.Current.Planes[p];
            Span<int> dc = _dc.AsSpan((slot * 64) + (16 * p), 16);
            if (p is 1 or 2)
            {
                for (int k = 0; k < 4; k++)
                {
                    dc[k] = Bink2Dsp.BlockDc(plane.Data, plane.Index((16 * mbx) + (8 * (k & 1)), (16 * mby) + (8 * (k >> 1))), plane.Stride);
                }
            }
            else
            {
                for (int k = 0; k < 16; k++)
                {
                    int z = zorder[k];
                    dc[k] = Bink2Dsp.BlockDc(plane.Data, plane.Index((32 * mbx) + (8 * (z & 3)), (32 * mby) + (8 * (z >> 2))), plane.Stride);
                }
            }
        }
    }

    // ------------------------------------------------------------------ residuals

    /// <summary>Codes one plane of one macroblock: pattern, DCs, then AC in groups of four blocks.</summary>
    private void DecodePlane(ref Bink2BitReader br, int p, bool intra, int q, int me, int left, int top, int topLeft, int mbx, int mby)
    {
        bool chroma = p is 1 or 2;
        ref uint running = ref _cbp[(2 * p) + (intra ? 0 : 1)];
        uint cbp = chroma ? ReadChromaCbp(ref br, running) : ReadLumaCbp(ref br, running, _f.FrameFlags);
        running = cbp;
        int n = chroma ? 4 : 16;
        Span<int> residual = _residual;
        ReadDcResiduals(ref br, n, q, residual);
        Span<int> dc = _dc.AsSpan((me * 64) + (16 * p), 16);
        if (intra)
        {
            PredictDc(!chroma, residual, dc,
                left < 0 ? default : _dc.AsSpan((left * 64) + (16 * p), 16),
                top < 0 ? default : _dc.AsSpan((top * 64) + (16 * p), 16),
                topLeft < 0 ? default : _dc.AsSpan((topLeft * 64) + (16 * p), 16),
                1024, 0, 2047);
        }
        else
        {
            int range = (_f.FrameFlags & 0x40000) != 0 ? 2047 : 1023;
            PredictDc(!chroma, residual, dc, default, default, default, 0, -range, range);
        }

        ReadOnlySpan<int> matrix = (intra ? (chroma ? Bink2Tables.ChromaIntra : Bink2Tables.LumaIntra) : Bink2Tables.Inter).Slice(64 * (q & 3), 64);
        int shift = q >> 2;
        Bink2Plane plane = _f.Current.Planes[p];
        Bink2BlockInfo[] blocks = _f.Blocks[p];
        int blockStride = _f.BlockStride[p];
        ReadOnlySpan<byte> zorder = Bink2Tables.ZOrder;
        Span<short> coef = _coef;
        for (int g = 0; g < n / 4; g++)
        {
            uint group = cbp >> (4 * g);
            Bink2Vlc runs = (group >> 16) != 0 ? Bink2Tables.Skip1 : Bink2Tables.Skip0;
            for (int b = 0; b < 4; b++)
            {
                int k = (4 * g) + b;
                bool coded = (group & (1u << b)) != 0;
                int levels = coded ? ReadAc(ref br, coef, runs, matrix, shift) : 0;
                int x, y;
                if (chroma)
                {
                    x = (16 * mbx) + (8 * (k & 1));
                    y = (16 * mby) + (8 * (k >> 1));
                }
                else
                {
                    int z = zorder[k];
                    x = (32 * mbx) + (8 * (z & 3));
                    y = (32 * mby) + (8 * (z >> 2));
                }

                int index = plane.Index(x, y);
                int first = (dc[k] * 8) + 32;
                if (levels == 0)
                {
                    Bink2Dsp.WriteFlat(first >> 6, plane.Data, index, plane.Stride, add: !intra);
                }
                else
                {
                    coef[0] = (short)first;
                    Bink2Dsp.Idct(coef, plane.Data, index, plane.Stride, add: !intra);
                }

                if (intra)
                {
                    int strength = !coded ? 3 : (levels < 8 ? 1 : 0) + (levels < 4 ? 1 : 0) + (levels == 0 ? 1 : 0);
                    blocks[((y >> 3) * blockStride) + (x >> 3)] = new Bink2BlockInfo((short)(0x8000 | (strength << 13) | (dc[k] & 0x1FFF)), 0, 0);
                }
            }
        }
    }

    /// <summary>Loop filter information for a macroblock that is not INTRA: no DC, the quadrant vectors.</summary>
    private void RecordInter(int mbx, int mby, ReadOnlySpan<int> vectors)
    {
        for (int p = 0; p < _f.PlaneCount; p++)
        {
            Bink2BlockInfo[] blocks = _f.Blocks[p];
            int stride = _f.BlockStride[p];
            int size = p is 1 or 2 ? 2 : 4;
            for (int row = 0; row < size; row++)
            {
                int at = (((size * mby) + row) * stride) + (size * mbx);
                for (int col = 0; col < size; col++)
                {
                    int j = size == 2 ? (row * 2) + col : ((row >> 1) * 2) + (col >> 1);
                    blocks[at + col] = new Bink2BlockInfo(0, Saturate(vectors[2 * j]), Saturate(vectors[(2 * j) + 1]));
                }
            }
        }
    }

    private static short Saturate(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    // ------------------------------------------------------------------ motion compensation

    private void SkipMacroblock(int mbx, int mby)
    {
        for (int j = 0; j < 4; j++)
        {
            int y = (32 * mby) + (16 * (j >> 1));
            if (y >= _f.Height16)
            {
                // A hidden quadrant (below the 16-aligned height) is predicted, not copied.
                PredictQuadrant(mbx, mby, j, 0, AdjustHidden(0, y, _f.Height16));
                continue;
            }

            for (int p = 0; p < _f.PlaneCount; p++)
            {
                Bink2Plane from = _f.Reference.Planes[p];
                Bink2Plane to = _f.Current.Planes[p];
                bool chroma = p is 1 or 2;
                int size = chroma ? 8 : 16;
                int x = (chroma ? 16 * mbx : 32 * mbx) + (size * (j & 1));
                int qy = (chroma ? 16 * mby : 32 * mby) + (size * (j >> 1));
                int index = to.Index(x, qy);
                Bink2Dsp.Copy(from.Data, index, from.Stride, to.Data, index, to.Stride, size);
            }
        }
    }

    private void MotionCompensate(int mbx, int mby, ReadOnlySpan<int> vectors)
    {
        for (int j = 0; j < 4; j++)
        {
            int y = (32 * mby) + (16 * (j >> 1));
            int vy = vectors[(2 * j) + 1];
            if (y >= _f.Height16)
            {
                vy = AdjustHidden(vy, y, _f.Height16);
            }

            PredictQuadrant(mbx, mby, j, vectors[2 * j], vy);
        }
    }

    /// <summary>
    /// For a hidden quadrant (luma top <paramref name="y"/> at or below <paramref name="height16"/>): limits the
    /// vertical vector so the source, and the rows the half-pel filter reads below it, stay above
    /// that line. The fraction is kept.
    /// </summary>
    internal static int AdjustHidden(int vy, int y, int height16)
    {
        if (y < height16)
        {
            return vy;
        }

        int iy = vy >> 1, fy = vy & 1;
        int limit = height16 - 16 - (3 * fy) - y;
        return iy > limit ? (2 * limit) + fy : vy;
    }

    /// <summary>Quadrant <paramref name="j"/>: 16×16 luma and alpha in half-pel units, 8×8 chroma in quarter-pel units of the same vector.</summary>
    private void PredictQuadrant(int mbx, int mby, int j, int vx, int vy)
    {
        for (int p = 0; p < _f.PlaneCount; p++)
        {
            Bink2Plane from = _f.Reference.Planes[p];
            Bink2Plane to = _f.Current.Planes[p];
            if (p is 1 or 2)
            {
                int x = (16 * mbx) + (8 * (j & 1)), y = (16 * mby) + (8 * (j >> 1));
                PredictChroma(from, to, x, y, x + (vx >> 2), y + (vy >> 2), vx & 3, vy & 3);
            }
            else
            {
                int x = (32 * mbx) + (16 * (j & 1)), y = (32 * mby) + (16 * (j >> 1));
                PredictLuma(from, to, x, y, x + (vx >> 1), y + (vy >> 1), vx & 1, vy & 1);
            }
        }
    }

    private static void PredictLuma(Bink2Plane from, Bink2Plane to, int x, int y, int sx, int sy, int fx, int fy)
    {
        if (from.Contains(sx - 2, sy - 2, 21, 21))
        {
            Bink2Dsp.Luma(from.Data, from.Index(sx, sy), from.Stride, to.Data, to.Index(x, y), to.Stride, fx, fy);
            return;
        }

        // Far outside the picture: read through clamped coordinates, as if the edges went on.
        const int PatchStride = 32;
        Span<byte> patch = stackalloc byte[21 * PatchStride];
        Gather(from, sx - 2, sy - 2, 21, 21, patch, PatchStride);
        Bink2Dsp.Luma(patch, (2 * PatchStride) + 2, PatchStride, to.Data, to.Index(x, y), to.Stride, fx, fy);
    }

    private static void PredictChroma(Bink2Plane from, Bink2Plane to, int x, int y, int sx, int sy, int fx, int fy)
    {
        if (from.Contains(sx, sy, 9, 9))
        {
            Bink2Dsp.Chroma(from.Data, from.Index(sx, sy), from.Stride, to.Data, to.Index(x, y), to.Stride, fx, fy);
            return;
        }

        const int PatchStride = 16;
        Span<byte> patch = stackalloc byte[9 * PatchStride];
        Gather(from, sx, sy, 9, 9, patch, PatchStride);
        Bink2Dsp.Chroma(patch, 0, PatchStride, to.Data, to.Index(x, y), to.Stride, fx, fy);
    }

    private static void Gather(Bink2Plane from, int x0, int y0, int width, int height, Span<byte> patch, int stride)
    {
        for (int r = 0; r < height; r++)
        {
            int y = Math.Clamp(y0 + r, 0, from.Height - 1);
            for (int c = 0; c < width; c++)
            {
                patch[(r * stride) + c] = from.Data[from.Index(Math.Clamp(x0 + c, 0, from.Width - 1), y)];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Median(int a, int b, int c)
    {
        (int lo, int hi) = a < b ? (a, b) : (b, a);
        return c < lo ? lo : c > hi ? hi : c;
    }
}
