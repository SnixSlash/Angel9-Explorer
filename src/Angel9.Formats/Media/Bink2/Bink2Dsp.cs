// Written for Angel9 from bink2-decoder's description of the format (docs/SPEC.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md).

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// The pixel work of the integer variant: the 8×8 inverse transform, the motion compensation
/// filters, block copies and the DC of a block recomputed from its pixels. Each has a plain
/// version and, where the CPU has AVX2, a vector one that gives the same result.
/// </summary>
internal static class Bink2Dsp
{
    public static bool Vectorised => Avx2.IsSupported;

    // ------------------------------------------------------------------ inverse transform

    /// <summary>
    /// Inverse-transforms the 64 coefficients of <paramref name="block"/> (array order) and puts
    /// the result at <paramref name="index"/>, or adds it to the pixels there. The transform runs
    /// down the columns of the array, then along its rows, keeping 16 bits between the passes;
    /// pixel (row i, column j) comes out of array element 8j + i.
    /// </summary>
    public static void Idct(ReadOnlySpan<short> block, Span<byte> pixels, int index, int stride, bool add)
    {
        if (Avx2.IsSupported)
        {
            IdctAvx2(block, pixels, index, stride, add);
        }
        else
        {
            Span<short> result = stackalloc short[64];
            IdctScalar(block, result);
            WriteBlock(result, pixels, index, stride, add);
        }
    }

    /// <summary>The plain transform: <paramref name="result"/> gets the 8×8 values row by row.</summary>
    public static void IdctScalar(ReadOnlySpan<short> block, Span<short> result)
    {
        Span<int> a = stackalloc int[64];
        for (int i = 0; i < 64; i++)
        {
            a[i] = block[i];
        }

        for (int c = 0; c < 8; c++)
        {
            Transform(a, c, 8, 0);
        }

        for (int r = 0; r < 8; r++)
        {
            Transform(a, 8 * r, 1, 6);
        }

        for (int i = 0; i < 8; i++)
        {
            for (int j = 0; j < 8; j++)
            {
                result[(8 * i) + j] = (short)a[(8 * j) + i];
            }
        }
    }

    private static void Transform(Span<int> a, int start, int step, int shift)
    {
        int x0 = a[start], x1 = a[start + step], x2 = a[start + (2 * step)], x3 = a[start + (3 * step)];
        int x4 = a[start + (4 * step)], x5 = a[start + (5 * step)], x6 = a[start + (6 * step)], x7 = a[start + (7 * step)];
        int e0 = x0 + x4, e1 = x0 - x4;
        int p = x2 + (x2 >> 2) + (x6 >> 1);
        int q = (x2 >> 1) - (x6 + (x6 >> 2));
        int ee0 = e0 + p, ee3 = e0 - p, ee1 = e1 + q, ee2 = e1 - q;
        int g = x3 + x5, h = x3 - x5;
        int u = x1 + g, w = x1 - g;
        int r = h + x7, t = h - x7;
        int o0 = u + (u >> 2) - (u >> 4) + (r >> 2);
        int o3 = (u >> 2) - (r + (r >> 2) - (r >> 4));
        int o1 = w + (t - (t >> 2) - (t >> 4));
        int o2 = w - (w >> 2) - (w >> 4) - t;
        a[start] = (short)((ee0 + o0) >> shift);
        a[start + step] = (short)((ee1 + o1) >> shift);
        a[start + (2 * step)] = (short)((ee2 + o2) >> shift);
        a[start + (3 * step)] = (short)((ee3 + o3) >> shift);
        a[start + (4 * step)] = (short)((ee3 - o3) >> shift);
        a[start + (5 * step)] = (short)((ee2 - o2) >> shift);
        a[start + (6 * step)] = (short)((ee1 - o1) >> shift);
        a[start + (7 * step)] = (short)((ee0 - o0) >> shift);
    }

    /// <summary>Puts (clipped to 0 … 255) or adds an 8×8 block of values given row by row.</summary>
    public static void WriteBlock(ReadOnlySpan<short> values, Span<byte> pixels, int index, int stride, bool add)
    {
        for (int i = 0; i < 8; i++)
        {
            Span<byte> row = pixels.Slice(index + (i * stride), 8);
            for (int j = 0; j < 8; j++)
            {
                int v = values[(8 * i) + j] + (add ? row[j] : 0);
                row[j] = (byte)Math.Clamp(v, 0, 255);
            }
        }
    }

    /// <summary>A block whose only coefficient is the DC one: every pixel gets the same value.</summary>
    public static void WriteFlat(int value, Span<byte> pixels, int index, int stride, bool add)
    {
        if (!add)
        {
            byte v = (byte)Math.Clamp(value, 0, 255);
            for (int i = 0; i < 8; i++)
            {
                pixels.Slice(index + (i * stride), 8).Fill(v);
            }

            return;
        }

        if (value == 0)
        {
            return;
        }

        if (Sse2.IsSupported)
        {
            ref byte p = ref MemoryMarshal.GetReference(pixels.Slice(index, (7 * stride) + 8));
            Vector128<byte> amount = Vector128.Create((byte)Math.Min(Math.Abs(value), 255));
            for (int i = 0; i < 8; i++)
            {
                ref byte row = ref Unsafe.Add(ref p, i * stride);
                Vector128<byte> v = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref row)).AsByte();
                v = value > 0 ? Sse2.AddSaturate(v, amount) : Sse2.SubtractSaturate(v, amount);
                Unsafe.WriteUnaligned(ref row, v.AsUInt64().ToScalar());
            }

            return;
        }

        for (int i = 0; i < 8; i++)
        {
            Span<byte> row = pixels.Slice(index + (i * stride), 8);
            for (int j = 0; j < 8; j++)
            {
                row[j] = (byte)Math.Clamp(row[j] + value, 0, 255);
            }
        }
    }

    private static void IdctAvx2(ReadOnlySpan<short> block, Span<byte> pixels, int index, int stride, bool add)
    {
        ref short c = ref MemoryMarshal.GetReference(block[..64]);
        Vector256<int> r0 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 0));
        Vector256<int> r1 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 8));
        Vector256<int> r2 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 16));
        Vector256<int> r3 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 24));
        Vector256<int> r4 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 32));
        Vector256<int> r5 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 40));
        Vector256<int> r6 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 48));
        Vector256<int> r7 = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref c, 56));

        // Down the columns: every lane is one column.
        Transform(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, 0);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        // Along the rows: lane j is array row j, so vector i is pixel row i.
        Transform(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, 6);

        ref byte p = ref MemoryMarshal.GetReference(pixels.Slice(index, (7 * stride) + 8));
        Store(r0, ref p, add);
        Store(r1, ref Unsafe.Add(ref p, stride), add);
        Store(r2, ref Unsafe.Add(ref p, 2 * stride), add);
        Store(r3, ref Unsafe.Add(ref p, 3 * stride), add);
        Store(r4, ref Unsafe.Add(ref p, 4 * stride), add);
        Store(r5, ref Unsafe.Add(ref p, 5 * stride), add);
        Store(r6, ref Unsafe.Add(ref p, 6 * stride), add);
        Store(r7, ref Unsafe.Add(ref p, 7 * stride), add);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<int> v, ref byte row, bool add)
    {
        if (add)
        {
            Vector128<byte> old = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref row)).AsByte();
            v = Avx2.Add(v, Avx2.ConvertToVector256Int32(old));
        }

        Vector128<short> s = Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper());
        Unsafe.WriteUnaligned(ref row, Sse2.PackUnsignedSaturate(s, s).AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Wrap16(Vector256<int> v) => Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(v, 16), 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector256<int> x0, ref Vector256<int> x1, ref Vector256<int> x2, ref Vector256<int> x3,
        ref Vector256<int> x4, ref Vector256<int> x5, ref Vector256<int> x6, ref Vector256<int> x7, [ConstantExpected] byte shift)
    {
        Vector256<int> e0 = x0 + x4, e1 = x0 - x4;
        Vector256<int> p = x2 + Avx2.ShiftRightArithmetic(x2, 2) + Avx2.ShiftRightArithmetic(x6, 1);
        Vector256<int> q = Avx2.ShiftRightArithmetic(x2, 1) - (x6 + Avx2.ShiftRightArithmetic(x6, 2));
        Vector256<int> ee0 = e0 + p, ee3 = e0 - p, ee1 = e1 + q, ee2 = e1 - q;
        Vector256<int> g = x3 + x5, h = x3 - x5;
        Vector256<int> u = x1 + g, w = x1 - g;
        Vector256<int> r = h + x7, t = h - x7;
        Vector256<int> u2 = Avx2.ShiftRightArithmetic(u, 2), r2 = Avx2.ShiftRightArithmetic(r, 2);
        Vector256<int> o0 = u + u2 - Avx2.ShiftRightArithmetic(u, 4) + r2;
        Vector256<int> o3 = u2 - (r + r2 - Avx2.ShiftRightArithmetic(r, 4));
        Vector256<int> o1 = w + (t - Avx2.ShiftRightArithmetic(t, 2) - Avx2.ShiftRightArithmetic(t, 4));
        Vector256<int> o2 = w - Avx2.ShiftRightArithmetic(w, 2) - Avx2.ShiftRightArithmetic(w, 4) - t;
        x0 = Wrap16(Avx2.ShiftRightArithmetic(ee0 + o0, shift));
        x1 = Wrap16(Avx2.ShiftRightArithmetic(ee1 + o1, shift));
        x2 = Wrap16(Avx2.ShiftRightArithmetic(ee2 + o2, shift));
        x3 = Wrap16(Avx2.ShiftRightArithmetic(ee3 + o3, shift));
        x4 = Wrap16(Avx2.ShiftRightArithmetic(ee3 - o3, shift));
        x5 = Wrap16(Avx2.ShiftRightArithmetic(ee2 - o2, shift));
        x6 = Wrap16(Avx2.ShiftRightArithmetic(ee1 - o1, shift));
        x7 = Wrap16(Avx2.ShiftRightArithmetic(ee0 - o0, shift));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        Vector256<long> t0 = Avx2.UnpackLow(r0, r1).AsInt64(), t1 = Avx2.UnpackHigh(r0, r1).AsInt64();
        Vector256<long> t2 = Avx2.UnpackLow(r2, r3).AsInt64(), t3 = Avx2.UnpackHigh(r2, r3).AsInt64();
        Vector256<long> t4 = Avx2.UnpackLow(r4, r5).AsInt64(), t5 = Avx2.UnpackHigh(r4, r5).AsInt64();
        Vector256<long> t6 = Avx2.UnpackLow(r6, r7).AsInt64(), t7 = Avx2.UnpackHigh(r6, r7).AsInt64();
        Vector256<int> u0 = Avx2.UnpackLow(t0, t2).AsInt32(), u1 = Avx2.UnpackHigh(t0, t2).AsInt32();
        Vector256<int> u2 = Avx2.UnpackLow(t1, t3).AsInt32(), u3 = Avx2.UnpackHigh(t1, t3).AsInt32();
        Vector256<int> u4 = Avx2.UnpackLow(t4, t6).AsInt32(), u5 = Avx2.UnpackHigh(t4, t6).AsInt32();
        Vector256<int> u6 = Avx2.UnpackLow(t5, t7).AsInt32(), u7 = Avx2.UnpackHigh(t5, t7).AsInt32();
        r0 = Avx2.Permute2x128(u0, u4, 0x20);
        r4 = Avx2.Permute2x128(u0, u4, 0x31);
        r1 = Avx2.Permute2x128(u1, u5, 0x20);
        r5 = Avx2.Permute2x128(u1, u5, 0x31);
        r2 = Avx2.Permute2x128(u2, u6, 0x20);
        r6 = Avx2.Permute2x128(u2, u6, 0x31);
        r3 = Avx2.Permute2x128(u3, u7, 0x20);
        r7 = Avx2.Permute2x128(u3, u7, 0x31);
    }

    // ------------------------------------------------------------------ motion compensation

    /// <summary>
    /// Predicts a 16×16 luma (or alpha) block from <paramref name="src"/> at <paramref name="srcIndex"/>
    /// with a half-pel fraction (<paramref name="fx"/>, <paramref name="fy"/>) of 0 or 1. The source
    /// must hold 2 pixels left of and above the block and 3 right of and below it.
    /// </summary>
    public static void Luma(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(src, srcIndex, srcStride, dst, dstIndex, dstStride, 16);
        }
        else if (Avx2.IsSupported)
        {
            LumaAvx2(src, srcIndex, srcStride, dst, dstIndex, dstStride, fx, fy);
        }
        else
        {
            LumaScalar(src, srcIndex, srcStride, dst, dstIndex, dstStride, fx, fy);
        }
    }

    /// <summary>The half-pel filter on s[−2] … s[3] around the point between s[0] and s[1], before clipping.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LumaTap(int a, int b, int c, int d, int e, int f) => (((19 * (c + d)) >> 1) - (2 * (b + e)) + ((a + f) >> 1) + 8) >> 4;

    public static void LumaScalar(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(src, srcIndex, srcStride, dst, dstIndex, dstStride, 16);
            return;
        }

        if (fy == 0)
        {
            for (int r = 0; r < 16; r++)
            {
                int s = srcIndex + (r * srcStride);
                for (int c = 0; c < 16; c++, s++)
                {
                    dst[dstIndex + (r * dstStride) + c] = Clip(LumaTap(src[s - 2], src[s - 1], src[s], src[s + 1], src[s + 2], src[s + 3]));
                }
            }

            return;
        }

        if (fx == 0)
        {
            for (int r = 0; r < 16; r++)
            {
                for (int c = 0; c < 16; c++)
                {
                    int s = srcIndex + (r * srcStride) + c;
                    dst[dstIndex + (r * dstStride) + c] = Clip(LumaTap(src[s - (2 * srcStride)], src[s - srcStride], src[s],
                        src[s + srcStride], src[s + (2 * srcStride)], src[s + (3 * srcStride)]));
                }
            }

            return;
        }

        // Both: 21 rows filtered across, not clipped, then down.
        Span<int> tmp = stackalloc int[21 * 16];
        for (int r = 0; r < 21; r++)
        {
            int s = srcIndex + ((r - 2) * srcStride);
            for (int c = 0; c < 16; c++, s++)
            {
                tmp[(r * 16) + c] = LumaTap(src[s - 2], src[s - 1], src[s], src[s + 1], src[s + 2], src[s + 3]);
            }
        }

        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 16; c++)
            {
                int t = (r * 16) + c;
                dst[dstIndex + (r * dstStride) + c] = Clip(LumaTap(tmp[t], tmp[t + 16], tmp[t + 32], tmp[t + 48], tmp[t + 64], tmp[t + 80]));
            }
        }
    }

    private static void LumaAvx2(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        // The loads below are unchecked: make sure the whole area they touch is there.
        _ = src[srcIndex - (2 * srcStride) - 2];
        _ = src[srcIndex + (18 * srcStride) + 18];
        _ = dst[dstIndex + (15 * dstStride) + 15];
        ref byte s = ref Unsafe.Add(ref MemoryMarshal.GetReference(src), srcIndex);
        ref byte d = ref Unsafe.Add(ref MemoryMarshal.GetReference(dst), dstIndex);
        if (fy == 0)
        {
            for (int r = 0; r < 16; r++)
            {
                StoreRow(Across(ref Unsafe.Add(ref s, r * srcStride)), ref Unsafe.Add(ref d, r * dstStride));
            }

            return;
        }

        if (fx == 0)
        {
            Vector256<short> w0 = Widen16(ref Unsafe.Add(ref s, -2 * srcStride));
            Vector256<short> w1 = Widen16(ref Unsafe.Add(ref s, -srcStride));
            Vector256<short> w2 = Widen16(ref s);
            Vector256<short> w3 = Widen16(ref Unsafe.Add(ref s, srcStride));
            Vector256<short> w4 = Widen16(ref Unsafe.Add(ref s, 2 * srcStride));
            for (int r = 0; r < 16; r++)
            {
                Vector256<short> w5 = Widen16(ref Unsafe.Add(ref s, (r + 3) * srcStride));
                StoreRow(Tap(w0, w1, w2, w3, w4, w5), ref Unsafe.Add(ref d, r * dstStride));
                (w0, w1, w2, w3, w4) = (w1, w2, w3, w4, w5);
            }

            return;
        }

        Vector256<short> h0 = Across(ref Unsafe.Add(ref s, -2 * srcStride));
        Vector256<short> h1 = Across(ref Unsafe.Add(ref s, -srcStride));
        Vector256<short> h2 = Across(ref s);
        Vector256<short> h3 = Across(ref Unsafe.Add(ref s, srcStride));
        Vector256<short> h4 = Across(ref Unsafe.Add(ref s, 2 * srcStride));
        for (int r = 0; r < 16; r++)
        {
            Vector256<short> h5 = Across(ref Unsafe.Add(ref s, (r + 3) * srcStride));
            StoreRow(Tap(h0, h1, h2, h3, h4, h5), ref Unsafe.Add(ref d, r * dstStride));
            (h0, h1, h2, h3, h4) = (h1, h2, h3, h4, h5);
        }
    }

    /// <summary>The horizontal half-pel filter on 16 pixels from <paramref name="row"/>, unclipped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Across(ref byte row) => Tap(
        Widen16(ref Unsafe.Add(ref row, -2)), Widen16(ref Unsafe.Add(ref row, -1)), Widen16(ref row),
        Widen16(ref Unsafe.Add(ref row, 1)), Widen16(ref Unsafe.Add(ref row, 2)), Widen16(ref Unsafe.Add(ref row, 3)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Tap(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, Vector256<short> e, Vector256<short> f)
    {
        Vector256<short> middle = Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(c + d, Vector256.Create((short)19)), 1);
        Vector256<short> near = Avx2.ShiftLeftLogical(b + e, 1);
        Vector256<short> far = Avx2.ShiftRightArithmetic(a + f, 1);
        return Avx2.ShiftRightArithmetic(middle - near + far + Vector256.Create((short)8), 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen16(ref byte p) => Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref p));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow(Vector256<short> v, ref byte row) => Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).StoreUnsafe(ref row);

    /// <summary>
    /// Predicts an 8×8 chroma block with a quarter-pel fraction (<paramref name="fx"/>, <paramref name="fy"/>)
    /// of 0 … 3: bilinear, rounded once. The source must hold one pixel right of and below the block.
    /// </summary>
    public static void Chroma(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(src, srcIndex, srcStride, dst, dstIndex, dstStride, 8);
        }
        else if (Avx2.IsSupported)
        {
            ChromaSse(src, srcIndex, srcStride, dst, dstIndex, dstStride, fx, fy);
        }
        else
        {
            ChromaScalar(src, srcIndex, srcStride, dst, dstIndex, dstStride, fx, fy);
        }
    }

    public static void ChromaScalar(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        int ax = 8 - (2 * fx), bx = 2 * fx, ay = 8 - (2 * fy), by = 2 * fy;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                int s = srcIndex + (r * srcStride) + c;
                int value;
                if (fy == 0)
                {
                    value = ((ax * src[s]) + (bx * src[s + 1]) + 4) >> 3;
                }
                else if (fx == 0)
                {
                    value = ((ay * src[s]) + (by * src[s + srcStride]) + 4) >> 3;
                }
                else
                {
                    int top = (ax * src[s]) + (bx * src[s + 1]);
                    int bottom = (ax * src[s + srcStride]) + (bx * src[s + srcStride + 1]);
                    value = ((ay * top) + (by * bottom) + 32) >> 6;
                }

                dst[dstIndex + (r * dstStride) + c] = (byte)value;
            }
        }
    }

    private static void ChromaSse(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int fx, int fy)
    {
        _ = src[srcIndex];
        _ = src[srcIndex + (8 * srcStride) + 8];
        _ = dst[dstIndex + (7 * dstStride) + 7];
        ref byte s = ref Unsafe.Add(ref MemoryMarshal.GetReference(src), srcIndex);
        ref byte d = ref Unsafe.Add(ref MemoryMarshal.GetReference(dst), dstIndex);
        Vector128<short> ax = Vector128.Create((short)(8 - (2 * fx))), bx = Vector128.Create((short)(2 * fx));
        Vector128<short> ay = Vector128.Create((short)(8 - (2 * fy))), by = Vector128.Create((short)(2 * fy));
        if (fy == 0)
        {
            Vector128<short> round = Vector128.Create((short)4);
            for (int r = 0; r < 8; r++)
            {
                ref byte row = ref Unsafe.Add(ref s, r * srcStride);
                Vector128<short> v = (ax * Widen8(ref row)) + (bx * Widen8(ref Unsafe.Add(ref row, 1))) + round;
                Store8(Sse2.ShiftRightArithmetic(v, 3), ref Unsafe.Add(ref d, r * dstStride));
            }

            return;
        }

        if (fx == 0)
        {
            Vector128<short> round = Vector128.Create((short)4);
            Vector128<short> top = Widen8(ref s);
            for (int r = 0; r < 8; r++)
            {
                Vector128<short> bottom = Widen8(ref Unsafe.Add(ref s, (r + 1) * srcStride));
                Store8(Sse2.ShiftRightArithmetic((ay * top) + (by * bottom) + round, 3), ref Unsafe.Add(ref d, r * dstStride));
                top = bottom;
            }

            return;
        }

        Vector128<short> round2 = Vector128.Create((short)32);
        Vector128<short> h0 = (ax * Widen8(ref s)) + (bx * Widen8(ref Unsafe.Add(ref s, 1)));
        for (int r = 0; r < 8; r++)
        {
            ref byte next = ref Unsafe.Add(ref s, (r + 1) * srcStride);
            Vector128<short> h1 = (ax * Widen8(ref next)) + (bx * Widen8(ref Unsafe.Add(ref next, 1)));
            Store8(Sse2.ShiftRightArithmetic((ay * h0) + (by * h1) + round2, 6), ref Unsafe.Add(ref d, r * dstStride));
            h0 = h1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Widen8(ref byte p) =>
        Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref p)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8(Vector128<short> v, ref byte row) => Unsafe.WriteUnaligned(ref row, Sse2.PackUnsignedSaturate(v, v).AsUInt64().ToScalar());

    /// <summary>Copies a <paramref name="size"/>×<paramref name="size"/> block (8, 16 or 32).</summary>
    public static void Copy(ReadOnlySpan<byte> src, int srcIndex, int srcStride, Span<byte> dst, int dstIndex, int dstStride, int size)
    {
        for (int r = 0; r < size; r++)
        {
            src.Slice(srcIndex + (r * srcStride), size).CopyTo(dst.Slice(dstIndex + (r * dstStride), size));
        }
    }

    /// <summary>
    /// The DC of an 8×8 block recomputed from its pixels: per column, the rounded average of
    /// pairs, of pairs of those and of the last two; summed over the 8 columns.
    /// </summary>
    public static int BlockDc(ReadOnlySpan<byte> pixels, int index, int stride)
    {
        if (Sse2.IsSupported)
        {
            ref byte p = ref MemoryMarshal.GetReference(pixels.Slice(index, (7 * stride) + 8));
            Vector128<byte> a = Sse2.Average(Load8(ref p), Load8(ref Unsafe.Add(ref p, stride)));
            Vector128<byte> b = Sse2.Average(Load8(ref Unsafe.Add(ref p, 2 * stride)), Load8(ref Unsafe.Add(ref p, 3 * stride)));
            Vector128<byte> c = Sse2.Average(Load8(ref Unsafe.Add(ref p, 4 * stride)), Load8(ref Unsafe.Add(ref p, 5 * stride)));
            Vector128<byte> d = Sse2.Average(Load8(ref Unsafe.Add(ref p, 6 * stride)), Load8(ref Unsafe.Add(ref p, 7 * stride)));
            Vector128<byte> column = Sse2.Average(Sse2.Average(a, b), Sse2.Average(c, d));
            return (int)Sse2.SumAbsoluteDifferences(column, Vector128<byte>.Zero).AsUInt64().ToScalar();
        }

        int sum = 0;
        for (int c = 0; c < 8; c++)
        {
            int at = index + c;
            int a = Average(Average(pixels[at], pixels[at + stride]), Average(pixels[at + (2 * stride)], pixels[at + (3 * stride)]));
            int b = Average(Average(pixels[at + (4 * stride)], pixels[at + (5 * stride)]), Average(pixels[at + (6 * stride)], pixels[at + (7 * stride)]));
            sum += Average(a, b);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load8(ref byte p) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref p)).AsByte();

    private static int Average(int a, int b) => (a + b + 1) >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Clip(int v) => (byte)Math.Clamp(v, 0, 255);
}
