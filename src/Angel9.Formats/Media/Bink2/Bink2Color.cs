// The conversion bink2-decoder fitted to RAD's own output (docs/INFERRED.md, Apache-2.0,
// see THIRD-PARTY-NOTICES.md).

using System.Buffers.Binary;

namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// YCbCr 4:2:0 to BGRA as RAD's own converter does it, as far as bink2-decoder measured it
/// against RAD's output: BT.601 matrix at full range (Y 0 … 255, no 16 … 235 scaling), chroma
/// sited in the centre of each 2×2 luma group and upsampled bilinearly (weights 3/4 and 1/4 each
/// way), centred on 128.5, rounded to nearest.
/// </summary>
internal static class Bink2Color
{
    // 16.16 fixed point; chroma arrives as 16× the upsampled value, so the factors carry 1/16.
    private const int Red = 5743;      // 1.402 / 16
    private const int GreenB = 1410;   // 0.344136 / 16
    private const int GreenR = 2925;   // 0.714136 / 16
    private const int Blue = 7258;     // 1.772 / 16
    private const int Centre = 2056;   // 128.5 × 16

    /// <summary>Converts picture rows [<paramref name="row0"/>, <paramref name="row1"/>) into <paramref name="bgra"/>.</summary>
    /// <param name="y">Luma plane.</param>
    /// <param name="cr">C1, the first chroma plane in coding order.</param>
    /// <param name="cb">C2.</param>
    /// <param name="alpha">The alpha plane, or null for opaque.</param>
    public static void Convert(Bink2Plane y, Bink2Plane cr, Bink2Plane cb, Bink2Plane? alpha, int width, int height,
        Span<byte> bgra, int stride, int row0, int row1)
    {
        int chromaWidth = (width + 1) / 2, chromaHeight = (height + 1) / 2;

        // One chroma row blended vertically (×4), with a repeated sample at each end.
        Span<int> vb = stackalloc int[chromaWidth + 2];
        Span<int> vr = stackalloc int[chromaWidth + 2];
        for (int row = row0; row < row1; row++)
        {
            int near = row >> 1;
            int far = Math.Clamp((row & 1) == 0 ? near - 1 : near + 1, 0, chromaHeight - 1);
            Blend(cb, near, far, chromaWidth, vb);
            Blend(cr, near, far, chromaWidth, vr);
            ReadOnlySpan<byte> luma = y.Data.AsSpan(y.Index(0, row), width);
            ReadOnlySpan<byte> opacity = alpha is null ? default : alpha.Data.AsSpan(alpha.Index(0, row), width);
            Span<byte> output = bgra.Slice(row * stride, width * 4);
            for (int x = 0; x < width; x++)
            {
                int c = (x >> 1) + 1;
                int other = (x & 1) == 0 ? c - 1 : c + 1;
                int b16 = (3 * vb[c]) + vb[other] - Centre;
                int r16 = (3 * vr[c]) + vr[other] - Centre;
                int l = (luma[x] << 16) + 32768;
                int r = (l + (Red * r16)) >> 16;
                int g = (l - (GreenB * b16) - (GreenR * r16)) >> 16;
                int b = (l + (Blue * b16)) >> 16;
                uint a = alpha is null ? 255u : opacity[x];
                uint pixel = (uint)Math.Clamp(b, 0, 255) | ((uint)Math.Clamp(g, 0, 255) << 8) | ((uint)Math.Clamp(r, 0, 255) << 16) | (a << 24);
                BinaryPrimitives.WriteUInt32LittleEndian(output[(4 * x)..], pixel);
            }
        }
    }

    private static void Blend(Bink2Plane plane, int near, int far, int count, Span<int> output)
    {
        ReadOnlySpan<byte> a = plane.Data.AsSpan(plane.Index(0, near), count);
        ReadOnlySpan<byte> b = plane.Data.AsSpan(plane.Index(0, far), count);
        for (int i = 0; i < count; i++)
        {
            output[i + 1] = (3 * a[i]) + b[i];
        }

        output[0] = output[1];
        output[count + 1] = output[count];
    }
}
