// Written for Angel9 from bink2-decoder's description of the format (docs/SPEC.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md).

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// The in-loop filter, run on the whole frame after all slices: DC smoothing of flat INTRA
/// blocks, then the vertical 8×8 block edges, then the horizontal ones. The filtered frame is
/// both shown and used as the next reference. Alpha only gets the smoothing.
/// </summary>
/// <remarks>
/// Smoothing reads only block information and the vertical edges stay inside one block row,
/// so the first two passes can run on any split of the block rows; the horizontal edges never
/// share pixels, so the third pass can run on any split of the edges once the first two are done.
/// </remarks>
internal static class Bink2LoopFilter
{
    /// <summary>What the filter needs besides the pixels and block information.</summary>
    public readonly record struct Settings(int FrameFlags, int Height16, bool[]? RowFlags, bool[]? ColumnFlags)
    {
        public int Threshold => (FrameFlags & 0xFF) * 8;

        public bool Smooth(int plane) => plane != 3 || (FrameFlags & 0x80000) == 0;

        public bool Vertical(int plane) => plane != 3 && (FrameFlags & 0x4000) == 0;

        public bool Horizontal(int plane) => plane != 3 && (FrameFlags & 0x8000) == 0;
    }

    /// <summary>Passes 1 and 2 on block rows [<paramref name="row0"/>, <paramref name="row1"/>) of one plane.</summary>
    public static void SmoothAndVertical(Bink2Plane plane, int p, Bink2BlockInfo[] blocks, int bw, int bh, Settings s, int row0, int row1)
    {
        if (s.Smooth(p))
        {
            int threshold = s.Threshold;
            for (int by = row0; by < row1; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    short word = blocks[(by * bw) + bx].Word;
                    if ((word & 0xE000) == 0xE000)
                    {
                        Smooth(plane, blocks, bw, bh, bx, by, threshold);
                    }
                }
            }
        }

        if (!s.Vertical(p))
        {
            return;
        }

        bool chroma = p is 1 or 2;
        byte[] data = plane.Data;
        for (int by = row0; by < row1; by++)
        {
            for (int bx = 1; bx < bw; bx++)
            {
                if (Flag(s.ColumnFlags, chroma ? (2 * bx) - 1 : bx - 1)
                    || !Strength(blocks[(by * bw) + bx - 1], blocks[(by * bw) + bx], out int sa, out int sb))
                {
                    continue;
                }

                int at = plane.Index((8 * bx) - 2, 8 * by);
                for (int y = 0; y < 8; y++, at += plane.Stride)
                {
                    Edge(data, at, 1, sa, sb);
                }
            }
        }
    }

    /// <summary>Pass 3 on the horizontal edges above block rows [<paramref name="edge0"/>, <paramref name="edge1"/>), edge 0 never being one.</summary>
    public static void Horizontal(Bink2Plane plane, int p, Bink2BlockInfo[] blocks, int bw, Settings s, int edge0, int edge1)
    {
        if (!s.Horizontal(p))
        {
            return;
        }

        bool chroma = p is 1 or 2;
        int limit = chroma ? s.Height16 / 2 : s.Height16;
        byte[] data = plane.Data;
        int stride = plane.Stride;
        for (int by = Math.Max(edge0, 1); by < edge1; by++)
        {
            // Edges at or below the 16-aligned height are never filtered.
            if (8 * by >= limit || Flag(s.RowFlags, chroma ? (2 * by) - 1 : by - 1))
            {
                continue;
            }

            for (int bx = 0; bx < bw; bx++)
            {
                if (!Strength(blocks[((by - 1) * bw) + bx], blocks[(by * bw) + bx], out int sa, out int sb))
                {
                    continue;
                }

                int at = plane.Index(8 * bx, (8 * by) - 2);
                for (int x = 0; x < 8; x++)
                {
                    Edge(data, at + x, stride, sa, sb);
                }
            }
        }
    }

    /// <summary>A flag of 1 switches an edge off; a list that is not coded, or an index past its end, means 0.</summary>
    private static bool Flag(bool[]? flags, int index) => flags is not null && (uint)index < (uint)flags.Length && flags[index];

    /// <summary>Edge strengths of blocks A (left or above) and B; false if the edge is left alone.</summary>
    internal static bool Strength(Bink2BlockInfo a, Bink2BlockInfo b, out int sa, out int sb)
    {
        sa = a.Word < 0 ? (a.Word >> 13) & 3 : 0;
        sb = b.Word < 0 ? (b.Word >> 13) & 3 : 0;
        if (a.Word >= 0 && b.Word >= 0 && (Math.Abs(a.MvX - b.MvX) >= 2 || Math.Abs(a.MvY - b.MvY) >= 2))
        {
            sa |= 2;
            sb |= 2;
        }

        return !(sa == sb && (sa == 0 || sa == 3));
    }

    /// <summary>Filters p1 p0 | q0 q1 at <paramref name="at"/> … +3 steps of <paramref name="step"/>, from the pixels before this edge.</summary>
    internal static void Edge(byte[] data, int at, int step, int sa, int sb)
    {
        int p1 = data[at], p0 = data[at + step], q0 = data[at + (2 * step)], q1 = data[at + (3 * step)];
        int d = q0 - p0;
        int a = (d + 2) >> 2;
        int b = (d + 4) >> 3;
        if (sa >= 1)
        {
            data[at + step] = Bink2Dsp.Clip(p0 + a);
        }

        if (sa >= 2)
        {
            data[at] = Bink2Dsp.Clip(p1 + b);
        }

        if (sb >= 1)
        {
            data[at + (2 * step)] = Bink2Dsp.Clip(q0 - a);
        }

        if (sb >= 2)
        {
            data[at + (3 * step)] = Bink2Dsp.Clip(q1 - b);
        }
    }

    /// <summary>
    /// Replaces a flat INTRA block (no AC coefficients) by a smooth surface through the DCs of
    /// its 3×3 neighbourhood, using only neighbours that are flat INTRA blocks too, with a DC
    /// within the frame's threshold.
    /// </summary>
    private static void Smooth(Bink2Plane plane, Bink2BlockInfo[] blocks, int bw, int bh, int bx, int by, int threshold)
    {
        Span<int> g = stackalloc int[9];
        int c = blocks[(by * bw) + bx].Word;
        int centre = c & 0x1FFF;
        g[4] = centre;
        g[3] = Accept(blocks, bw, bh, bx - 1, by, c, threshold, centre);
        g[5] = Accept(blocks, bw, bh, bx + 1, by, c, threshold, centre);
        g[1] = Accept(blocks, bw, bh, bx, by - 1, c, threshold, centre);
        g[7] = Accept(blocks, bw, bh, bx, by + 1, c, threshold, centre);
        g[0] = Accept(blocks, bw, bh, bx - 1, by - 1, c, threshold, g[3]);
        g[6] = Accept(blocks, bw, bh, bx - 1, by + 1, c, threshold, g[3]);
        g[2] = Accept(blocks, bw, bh, bx + 1, by - 1, c, threshold, g[5]);
        g[8] = Accept(blocks, bw, bh, bx + 1, by + 1, c, threshold, g[5]);
        WriteSurface(g, plane.Data, plane.Index(8 * bx, 8 * by), plane.Stride);
    }

    private static int Accept(Bink2BlockInfo[] blocks, int bw, int bh, int x, int y, int centreWord, int threshold, int fallback)
    {
        if ((uint)x >= (uint)bw || (uint)y >= (uint)bh)
        {
            return fallback;
        }

        int word = blocks[(y * bw) + x].Word;
        return Math.Abs((int)(short)(word - centreWord)) < threshold ? word & 0x1FFF : fallback;
    }

    /// <summary>The smooth 8×8 surface through a 3×3 grid of DCs (row by row in <paramref name="g"/>).</summary>
    internal static void WriteSurface(ReadOnlySpan<int> g, byte[] data, int index, int stride)
    {
        Span<int> h = stackalloc int[24];
        for (int r = 0; r < 3; r++)
        {
            int mid = g[(3 * r) + 1], toLeft = g[3 * r] - mid, toRight = g[(3 * r) + 2] - mid;
            for (int i = 0; i < 8; i++)
            {
                h[(8 * r) + i] = mid + 4 + Weight(i, toLeft) + Weight(7 - i, toRight);
            }
        }

        for (int j = 0; j < 8; j++)
        {
            int row = index + (j * stride);
            for (int i = 0; i < 8; i++)
            {
                int mid = h[8 + i];
                int v = mid + Weight(j, h[i] - mid) + Weight(7 - j, h[16 + i] - mid);
                data[row + i] = Bink2Dsp.Clip(v >> 3);
            }
        }
    }

    private static int Weight(int i, int d) => i switch
    {
        0 => (d * 26624) >> 16,
        1 => (d * 18432) >> 16,
        2 => (d * 12288) >> 16,
        3 => (d * 7168) >> 16,
        4 => d >> 4,
        5 => d >> 5,
        6 => d >> 7,
        _ => 0,
    };
}
