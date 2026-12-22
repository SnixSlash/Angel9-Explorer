using System.Buffers.Binary;

namespace Angel9.Formats.Textures;

/// <summary>
/// Turns one level of texels, stored linearly (row after row of elements), into RGBA with
/// 8 bits per channel and straight alpha, for viewing and PNG export. Single-channel
/// formats become grey; two-channel formats fill red and green (BC5 also gets a rebuilt
/// normal-map Z in blue). High-dynamic-range formats
/// are tone-mapped (Reinhard, then sRGB), so their output is an approximation for display.
/// </summary>
public static class PixelDecoder
{
    /// <exception cref="NotSupportedException">The format cannot be decoded.</exception>
    /// <exception cref="ArgumentException">There is not enough data for the level.</exception>
    public static byte[] DecodeToRgba(DxgiFormatInfo format, ReadOnlySpan<byte> elements, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (!format.CanDecode)
        {
            throw new NotSupportedException($"{format.Name} textures cannot be decoded yet.");
        }

        long needed = format.LevelBytes(width, height);
        if (elements.Length < needed)
        {
            throw new ArgumentException($"A {width}x{height} {format.Name} level needs {needed} bytes; {elements.Length} were given.", nameof(elements));
        }

        byte[] rgba = new byte[checked(width * height * 4)];
        if (format.IsBlockCompressed)
        {
            DecodeBlocks(format.Encoding, elements, width, height, rgba);
        }
        else
        {
            DecodeTexels(format, elements, width * height, rgba);
        }

        return rgba;
    }

    /// <summary>Maps a linear HDR value to a displayable sRGB byte.</summary>
    public static byte ToneMap(float value)
    {
        if (!(value > 0))
        {
            return 0;
        }

        float mapped = float.IsPositiveInfinity(value) ? 1 : value / (1 + value);
        return ToSrgbByte(mapped);
    }

    private static byte ToSrgbByte(float linear)
    {
        linear = Math.Clamp(linear, 0, 1);
        float encoded = linear <= 0.0031308f ? linear * 12.92f : (1.055f * MathF.Pow(linear, 1 / 2.4f)) - 0.055f;
        return (byte)MathF.Round(encoded * 255);
    }

    private static byte Unit(float value) => float.IsNaN(value) ? (byte)0 : (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    private static void DecodeBlocks(PixelEncoding encoding, ReadOnlySpan<byte> data, int width, int height, byte[] rgba)
    {
        int blocksAcross = (width + 3) / 4;
        int blocksDown = (height + 3) / 4;
        int blockBytes = encoding is PixelEncoding.Bc1 or PixelEncoding.Bc4 or PixelEncoding.Bc4Signed ? 8 : 16;
        Span<byte> texels = stackalloc byte[64];
        Span<byte> channel = stackalloc byte[16];
        Span<float> hdr = stackalloc float[48];

        for (int by = 0; by < blocksDown; by++)
        {
            for (int bx = 0; bx < blocksAcross; bx++)
            {
                ReadOnlySpan<byte> block = data.Slice(((by * blocksAcross) + bx) * blockBytes, blockBytes);
                switch (encoding)
                {
                    case PixelEncoding.Bc1:
                        BcDecoder.DecodeColourBlock(block, texels, alwaysFourColours: false);
                        break;
                    case PixelEncoding.Bc2:
                        BcDecoder.DecodeColourBlock(block[8..], texels, alwaysFourColours: true);
                        BcDecoder.DecodeExplicitAlpha(block, channel);
                        SetChannel(texels, channel, 3);
                        break;
                    case PixelEncoding.Bc3:
                        BcDecoder.DecodeColourBlock(block[8..], texels, alwaysFourColours: true);
                        BcDecoder.DecodeAlphaBlock(block, channel, signed: false);
                        SetChannel(texels, channel, 3);
                        break;
                    case PixelEncoding.Bc4 or PixelEncoding.Bc4Signed:
                        BcDecoder.DecodeAlphaBlock(block, channel, encoding == PixelEncoding.Bc4Signed);
                        for (int i = 0; i < 16; i++)
                        {
                            texels[i * 4] = texels[(i * 4) + 1] = texels[(i * 4) + 2] = channel[i];
                            texels[(i * 4) + 3] = 255;
                        }

                        break;
                    case PixelEncoding.Bc5 or PixelEncoding.Bc5Signed:
                        bool signed = encoding == PixelEncoding.Bc5Signed;
                        texels.Clear();
                        BcDecoder.DecodeAlphaBlock(block, channel, signed);
                        SetChannel(texels, channel, 0);
                        BcDecoder.DecodeAlphaBlock(block[8..], channel, signed);
                        SetChannel(texels, channel, 1);
                        for (int i = 0; i < 16; i++)
                        {
                            // BC5 almost always holds a normal map's X and Y; rebuild Z so it looks like one.
                            float nx = (texels[i * 4] / 127.5f) - 1;
                            float ny = (texels[(i * 4) + 1] / 127.5f) - 1;
                            float nz = MathF.Sqrt(Math.Max(0, 1 - (nx * nx) - (ny * ny)));
                            texels[(i * 4) + 2] = (byte)MathF.Round((nz * 127.5f) + 127.5f);
                            texels[(i * 4) + 3] = 255;
                        }

                        break;
                    case PixelEncoding.Bc6HUnsigned or PixelEncoding.Bc6HSigned:
                        Bc6HDecoder.DecodeBlock(block, hdr, encoding == PixelEncoding.Bc6HSigned);
                        for (int i = 0; i < 16; i++)
                        {
                            texels[i * 4] = ToneMap(hdr[i * 3]);
                            texels[(i * 4) + 1] = ToneMap(hdr[(i * 3) + 1]);
                            texels[(i * 4) + 2] = ToneMap(hdr[(i * 3) + 2]);
                            texels[(i * 4) + 3] = 255;
                        }

                        break;
                    case PixelEncoding.Bc7:
                        Bc7Decoder.DecodeBlock(block, texels);
                        break;
                    default:
                        throw new NotSupportedException($"{encoding} is not a block format.");
                }

                // Copy the part of the 4x4 block that lies inside the image.
                for (int y = 0; y < 4 && (by * 4) + y < height; y++)
                {
                    int columns = Math.Min(4, width - (bx * 4));
                    texels.Slice(y * 16, columns * 4).CopyTo(rgba.AsSpan(((((by * 4) + y) * width) + (bx * 4)) * 4));
                }
            }
        }
    }

    private static void SetChannel(Span<byte> texels, ReadOnlySpan<byte> values, int channel)
    {
        for (int i = 0; i < 16; i++)
        {
            texels[(i * 4) + channel] = values[i];
        }
    }

    private static void DecodeTexels(DxgiFormatInfo format, ReadOnlySpan<byte> data, int count, byte[] rgba)
    {
        int size = format.ElementBytes;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> t = data.Slice(i * size, size);
            Span<byte> o = rgba.AsSpan(i * 4, 4);
            switch (format.Encoding)
            {
                case PixelEncoding.Rgba8:
                    t.CopyTo(o);
                    break;
                case PixelEncoding.Rgba8Signed:
                    for (int c = 0; c < 4; c++)
                    {
                        o[c] = BcDecoder.SignedToByte((sbyte)t[c]);
                    }

                    break;
                case PixelEncoding.Bgra8 or PixelEncoding.Bgrx8:
                    o[0] = t[2];
                    o[1] = t[1];
                    o[2] = t[0];
                    o[3] = format.Encoding == PixelEncoding.Bgra8 ? t[3] : (byte)255;
                    break;
                case PixelEncoding.Rg8:
                    Set(o, t[0], t[1], 0, 255);
                    break;
                case PixelEncoding.Rg8Signed:
                    Set(o, BcDecoder.SignedToByte((sbyte)t[0]), BcDecoder.SignedToByte((sbyte)t[1]), 0, 255);
                    break;
                case PixelEncoding.R8:
                    Set(o, t[0], t[0], t[0], 255);
                    break;
                case PixelEncoding.R8Signed:
                    byte s = BcDecoder.SignedToByte((sbyte)t[0]);
                    Set(o, s, s, s, 255);
                    break;
                case PixelEncoding.A8:
                    // Shown as grey so the mask is visible; the alpha itself is opaque.
                    Set(o, t[0], t[0], t[0], 255);
                    break;
                case PixelEncoding.Rgba16:
                    Set(o, t[1], t[3], t[5], t[7]); // high bytes
                    break;
                case PixelEncoding.Rgba16Signed:
                    Set(o, Signed16(t), Signed16(t[2..]), Signed16(t[4..]), Signed16(t[6..]));
                    break;
                case PixelEncoding.Rg16:
                    Set(o, t[1], t[3], 0, 255);
                    break;
                case PixelEncoding.R16:
                    Set(o, t[1], t[1], t[1], 255);
                    break;
                case PixelEncoding.Rgba16Float:
                    Set(o, ToneMap(Half(t)), ToneMap(Half(t[2..])), ToneMap(Half(t[4..])), Unit(Half(t[6..])));
                    break;
                case PixelEncoding.Rg16Float:
                    Set(o, ToneMap(Half(t)), ToneMap(Half(t[2..])), 0, 255);
                    break;
                case PixelEncoding.R16Float:
                    byte h = ToneMap(Half(t));
                    Set(o, h, h, h, 255);
                    break;
                case PixelEncoding.Rgba32Float:
                    Set(o, ToneMap(Float(t)), ToneMap(Float(t[4..])), ToneMap(Float(t[8..])), Unit(Float(t[12..])));
                    break;
                case PixelEncoding.Rg32Float:
                    Set(o, ToneMap(Float(t)), ToneMap(Float(t[4..])), 0, 255);
                    break;
                case PixelEncoding.R32Float:
                    byte f = ToneMap(Float(t));
                    Set(o, f, f, f, 255);
                    break;
                case PixelEncoding.Rgb10A2:
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(t);
                    Set(o, (byte)((v & 0x3FF) >> 2), (byte)(((v >> 10) & 0x3FF) >> 2), (byte)(((v >> 20) & 0x3FF) >> 2), (byte)((v >> 30) * 85));
                    break;
                case PixelEncoding.Rg11B10Float:
                    uint packed = BinaryPrimitives.ReadUInt32LittleEndian(t);
                    Set(o, ToneMap(SmallFloat(packed & 0x7FF, 6)), ToneMap(SmallFloat((packed >> 11) & 0x7FF, 6)), ToneMap(SmallFloat(packed >> 22, 5)), 255);
                    break;
                case PixelEncoding.B5G6R5:
                    ushort c565 = BinaryPrimitives.ReadUInt16LittleEndian(t);
                    Set(o, Expand5(c565 >> 11), (byte)((((c565 >> 5) & 0x3F) << 2) | (((c565 >> 5) & 0x3F) >> 4)), Expand5(c565), 255);
                    break;
                case PixelEncoding.B5G5R5A1:
                    ushort c555 = BinaryPrimitives.ReadUInt16LittleEndian(t);
                    Set(o, Expand5(c555 >> 10), Expand5(c555 >> 5), Expand5(c555), (c555 & 0x8000) != 0 ? (byte)255 : (byte)0);
                    break;
                default:
                    throw new NotSupportedException($"{format.Name} textures cannot be decoded yet.");
            }
        }
    }

    private static void Set(Span<byte> o, byte r, byte g, byte b, byte a)
    {
        o[0] = r;
        o[1] = g;
        o[2] = b;
        o[3] = a;
    }

    private static byte Expand5(int value)
    {
        value &= 0x1F;
        return (byte)((value << 3) | (value >> 2));
    }

    private static byte Signed16(ReadOnlySpan<byte> t) =>
        (byte)((Math.Max(-32767, (int)BinaryPrimitives.ReadInt16LittleEndian(t)) + 32767) * 255 / 65534);

    private static float Half(ReadOnlySpan<byte> t) => (float)BinaryPrimitives.ReadHalfLittleEndian(t);

    private static float Float(ReadOnlySpan<byte> t) => BinaryPrimitives.ReadSingleLittleEndian(t);

    /// <summary>The unsigned 11- and 10-bit floats of R11G11B10: 5 exponent bits, the rest mantissa.</summary>
    private static float SmallFloat(uint bits, int mantissaBits)
    {
        uint mantissa = bits & ((1u << mantissaBits) - 1);
        int exponent = (int)(bits >> mantissaBits) & 0x1F;
        if (exponent == 0x1F)
        {
            return mantissa == 0 ? float.PositiveInfinity : float.NaN;
        }

        return exponent == 0
            ? mantissa / (float)(1 << mantissaBits) * MathF.Pow(2, -14)
            : (1 + (mantissa / (float)(1 << mantissaBits))) * MathF.Pow(2, exponent - 15);
    }
}
