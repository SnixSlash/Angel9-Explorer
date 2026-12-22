using System.Buffers.Binary;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Imaging;

/// <summary>The shape of a texture, which decides how its surfaces are arranged.</summary>
public enum TextureShape
{
    Flat,
    Cube,
    Volume,
}

/// <summary>
/// Writes DDS files with the DX10 extension header, which can name any DXGI format, so
/// texels are written exactly as stored (after de-tiling) with nothing lost.
/// </summary>
public static class DdsWriter
{
    private const uint Caps = 0x1, Height = 0x2, Width = 0x4, Pitch = 0x8, PixelFormat = 0x1000;
    private const uint MipMapCount = 0x20000, LinearSize = 0x80000, Depth = 0x800000;
    private const uint CapsComplex = 0x8, CapsTexture = 0x1000, CapsMipMap = 0x400000;
    private const uint Caps2CubeAllFaces = 0xFE00, Caps2Volume = 0x200000;

    /// <summary>
    /// Writes the header, then <paramref name="surfaces"/> in DDS order: for each array
    /// element (or cube face) every mip, largest first; for a volume, every slice of each mip.
    /// </summary>
    /// <param name="arraySize">Array elements; for a cube, whole cubes (each with six faces).</param>
    public static void Write(
        Stream output,
        DxgiFormatInfo format,
        int width,
        int height,
        int depth,
        int mipCount,
        int arraySize,
        TextureShape shape,
        IEnumerable<ReadOnlyMemory<byte>> surfaces)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mipCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(arraySize, 1);
        byte[] header = new byte[4 + 124 + 20];
        Span<byte> h = header;
        "DDS "u8.CopyTo(h);
        h = h[4..];

        uint flags = Caps | Height | Width | PixelFormat | (format.IsBlockCompressed ? LinearSize : Pitch);
        if (mipCount > 1)
        {
            flags |= MipMapCount;
        }

        if (shape == TextureShape.Volume)
        {
            flags |= Depth;
        }

        long pitch = format.IsBlockCompressed ? format.LevelBytes(width, height) : (long)format.ElementsAcross(width) * format.ElementBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(h, 124);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(h[8..], height);
        BinaryPrimitives.WriteInt32LittleEndian(h[12..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], (uint)Math.Min(pitch, uint.MaxValue));
        BinaryPrimitives.WriteInt32LittleEndian(h[20..], shape == TextureShape.Volume ? depth : 0);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..], mipCount);

        // Pixel format at +72: size, flags (FOURCC), "DX10".
        BinaryPrimitives.WriteUInt32LittleEndian(h[72..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(h[76..], 0x4);
        "DX10"u8.CopyTo(h[80..]);

        uint caps = CapsTexture;
        if (mipCount > 1)
        {
            caps |= CapsComplex | CapsMipMap;
        }

        if (shape != TextureShape.Flat || arraySize > 1)
        {
            caps |= CapsComplex;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(h[104..], caps);
        BinaryPrimitives.WriteUInt32LittleEndian(h[108..], shape switch
        {
            TextureShape.Cube => Caps2CubeAllFaces,
            TextureShape.Volume => Caps2Volume,
            _ => 0,
        });

        // DX10 header: format, dimension (3 = 2D, 4 = 3D), misc flags (4 = cube), array size, alpha mode.
        Span<byte> dx10 = h[124..];
        BinaryPrimitives.WriteInt32LittleEndian(dx10, format.Code);
        BinaryPrimitives.WriteUInt32LittleEndian(dx10[4..], shape == TextureShape.Volume ? 4u : 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(dx10[8..], shape == TextureShape.Cube ? 4u : 0u);
        BinaryPrimitives.WriteInt32LittleEndian(dx10[12..], shape == TextureShape.Volume ? 1 : arraySize);

        output.Write(header);
        foreach (ReadOnlyMemory<byte> surface in surfaces)
        {
            output.Write(surface.Span);
        }
    }
}
