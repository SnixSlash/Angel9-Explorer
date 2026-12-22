using Angel9.Formats.Models;
using Angel9.Formats.Textures;
using Silk.NET.WebGPU;

namespace Angel9.Render.Gpu;

/// <summary>Which channels of a texture carry what, so the shader can read one- and two-channel formats.</summary>
public enum TextureChannels : uint
{
    Rgba = 0,

    /// <summary>Only red (BC4, R8): shown as grey.</summary>
    Red = 1,

    /// <summary>Red and green (BC5, RG8): a normal map's X and Y, with Z worked out.</summary>
    RedGreen = 2,
}

/// <summary>How a stored format goes to the GPU: as it is, or decoded to RGBA on the CPU first.</summary>
/// <param name="Format">The WebGPU format to create.</param>
/// <param name="BlockSize">4 for block-compressed formats, else 1.</param>
/// <param name="BlockBytes">Bytes per block or texel.</param>
/// <param name="Signed">SNORM: the shader reads −1…1 instead of 0…1.</param>
/// <param name="Srgb">Stored sRGB-encoded: the GPU turns it linear when sampling.</param>
public readonly record struct GpuFormat(TextureFormat Format, int BlockSize, int BlockBytes, TextureChannels Channels, bool Signed = false, bool Srgb = false)
{
    public bool IsBlockCompressed => BlockSize > 1;

    /// <summary>Plain RGBA, 8 bits each: what CPU-decoded textures are uploaded as.</summary>
    public static GpuFormat Rgba8 { get; } = new(TextureFormat.Rgba8Unorm, 1, 4, TextureChannels.Rgba);

    /// <summary>RGBA, 8 bits each, sRGB-encoded: CPU-decoded colour maps.</summary>
    public static GpuFormat Rgba8Srgb { get; } = new(TextureFormat.Rgba8UnormSrgb, 1, 4, TextureChannels.Rgba, Srgb: true);

    /// <summary>
    /// The WebGPU format that holds <paramref name="format"/>'s stored data unchanged, or null if
    /// it has to be decoded on the CPU (formats WebGPU lacks, ones that cannot be filtered, and
    /// BC formats when the GPU lacks BC support).
    /// </summary>
    /// <remarks>
    /// sRGB formats (the game stores its colour maps as BC1/BC3/BC7 sRGB) keep their sRGB
    /// encoding, so the GPU filters and lights them in linear light.
    /// </remarks>
    public static GpuFormat? ForStored(DxgiFormatInfo format, bool bcSupported)
    {
        bool srgb = format.IsSrgb;
        GpuFormat? choice = format.Encoding switch
        {
            PixelEncoding.Bc1 when srgb => new(TextureFormat.BC1RgbaUnormSrgb, 4, 8, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Bc2 when srgb => new(TextureFormat.BC2RgbaUnormSrgb, 4, 16, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Bc3 when srgb => new(TextureFormat.BC3RgbaUnormSrgb, 4, 16, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Bc7 when srgb => new(TextureFormat.BC7RgbaUnormSrgb, 4, 16, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Rgba8 when srgb => new(TextureFormat.Rgba8UnormSrgb, 1, 4, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Bgra8 or PixelEncoding.Bgrx8 when srgb => new(TextureFormat.Bgra8UnormSrgb, 1, 4, TextureChannels.Rgba, Srgb: true),
            PixelEncoding.Bc1 => new(TextureFormat.BC1RgbaUnorm, 4, 8, TextureChannels.Rgba),
            PixelEncoding.Bc2 => new(TextureFormat.BC2RgbaUnorm, 4, 16, TextureChannels.Rgba),
            PixelEncoding.Bc3 => new(TextureFormat.BC3RgbaUnorm, 4, 16, TextureChannels.Rgba),
            PixelEncoding.Bc4 => new(TextureFormat.BC4RUnorm, 4, 8, TextureChannels.Red),
            PixelEncoding.Bc4Signed => new(TextureFormat.BC4RSnorm, 4, 8, TextureChannels.Red, Signed: true),
            PixelEncoding.Bc5 => new(TextureFormat.BC5RGUnorm, 4, 16, TextureChannels.RedGreen),
            PixelEncoding.Bc5Signed => new(TextureFormat.BC5RGSnorm, 4, 16, TextureChannels.RedGreen, Signed: true),
            PixelEncoding.Bc6HUnsigned => new(TextureFormat.BC6HrgbUfloat, 4, 16, TextureChannels.Rgba),
            PixelEncoding.Bc6HSigned => new(TextureFormat.BC6HrgbFloat, 4, 16, TextureChannels.Rgba),
            PixelEncoding.Bc7 => new(TextureFormat.BC7RgbaUnorm, 4, 16, TextureChannels.Rgba),
            PixelEncoding.Rgba8 => new(TextureFormat.Rgba8Unorm, 1, 4, TextureChannels.Rgba),
            PixelEncoding.Rgba8Signed => new(TextureFormat.Rgba8Snorm, 1, 4, TextureChannels.Rgba, Signed: true),
            PixelEncoding.Bgra8 or PixelEncoding.Bgrx8 => new(TextureFormat.Bgra8Unorm, 1, 4, TextureChannels.Rgba),
            PixelEncoding.Rg8 => new(TextureFormat.RG8Unorm, 1, 2, TextureChannels.RedGreen),
            PixelEncoding.Rg8Signed => new(TextureFormat.RG8Snorm, 1, 2, TextureChannels.RedGreen, Signed: true),
            PixelEncoding.R8 => new(TextureFormat.R8Unorm, 1, 1, TextureChannels.Red),
            PixelEncoding.R8Signed => new(TextureFormat.R8Snorm, 1, 1, TextureChannels.Red, Signed: true),
            PixelEncoding.Rgba16Float => new(TextureFormat.Rgba16float, 1, 8, TextureChannels.Rgba),
            PixelEncoding.Rg16Float => new(TextureFormat.RG16float, 1, 4, TextureChannels.RedGreen),
            PixelEncoding.R16Float => new(TextureFormat.R16float, 1, 2, TextureChannels.Red),
            PixelEncoding.Rg11B10Float => new(TextureFormat.RG11B10Ufloat, 1, 4, TextureChannels.Rgba),
            PixelEncoding.Rgb10A2 => new(TextureFormat.Rgb10A2Unorm, 1, 4, TextureChannels.Rgba),
            _ => null, // A8, 16-bit UNORM/SNORM, 32-bit floats (not filterable), 16-bit packed: decode on the CPU
        };
        if (choice is { IsBlockCompressed: true } && !bcSupported)
        {
            return null;
        }

        // Sanity: the stored element size must match what WebGPU expects, or the copy would be wrong.
        return choice is { } c && c.BlockBytes == format.ElementBytes && c.BlockSize == format.BlockSize ? c : null;
    }

    /// <summary>Bytes in one row of blocks (or texels) of a level <paramref name="width"/> pixels wide.</summary>
    public int RowBytes(int width) => ((Math.Max(1, width) + BlockSize - 1) / BlockSize) * BlockBytes;

    /// <summary>Rows of blocks (or texels) in a level <paramref name="height"/> pixels high.</summary>
    public int Rows(int height) => (Math.Max(1, height) + BlockSize - 1) / BlockSize;

    public long LevelBytes(int width, int height) => (long)RowBytes(width) * Rows(height);
}

/// <summary>A texture read and ready to upload: its format and every level, largest first.</summary>
public sealed record PreparedTexture(string Name, GpuFormat Format, int Width, int Height, IReadOnlyList<byte[]> Levels, bool Decoded)
{
    public long ByteSize => Levels.Sum(level => (long)level.Length);

    public int LevelWidth(int level) => Math.Max(1, Width >> level);

    public int LevelHeight(int level) => Math.Max(1, Height >> level);
}

/// <summary>
/// Reads textures for upload. Stored formats the GPU understands (BC1–BC7 included) are read
/// as stored, only de-tiled, with every mip level; other formats are decoded to RGBA on the CPU.
/// Runs on worker threads.
/// </summary>
public static class TexturePreparer
{
    /// <summary>The largest level uploaded by default: 4096 keeps full quality for nearly every game texture.</summary>
    public const int DefaultMaxSize = 4096;

    /// <summary>
    /// Reads a stored texture, starting at the largest level no wider or taller than
    /// <paramref name="maxSize"/>. Levels that cannot be read end the chain; if the first cannot
    /// be read the next smaller one is tried as the top.
    /// </summary>
    /// <exception cref="InvalidDataException">No level could be read.</exception>
    /// <exception cref="NotSupportedException">The format cannot be shown.</exception>
    public static PreparedTexture Prepare(StoredTexture stored, bool bcSupported, int maxSize = DefaultMaxSize)
    {
        TextureInfo info = stored.Texture;
        if (info.Problem is { } problem)
        {
            throw new NotSupportedException(problem);
        }

        int top = TopLevel(info.Width, info.Height, info.MipCount, maxSize);
        GpuFormat? direct = GpuFormat.ForStored(info.Format, bcSupported);

        // WebGPU wants a block-compressed texture's top level to be whole blocks.
        if (direct is { IsBlockCompressed: true } && (TextureExport.LevelWidth(info, top) % 4 != 0 || TextureExport.LevelHeight(info, top) % 4 != 0))
        {
            direct = null;
        }

        if (!info.Format.CanDecode && direct is null)
        {
            throw new NotSupportedException($"{info.Format.Name} textures cannot be shown yet.");
        }

        Exception? first = null;
        for (int start = top; start < info.MipCount; start++)
        {
            var levels = new List<byte[]>();
            for (int mip = start; mip < info.MipCount; mip++)
            {
                try
                {
                    byte[] data = stored.Source.ReadLevel(info, mip, 0, stored.Rules);
                    int width = TextureExport.LevelWidth(info, mip), height = TextureExport.LevelHeight(info, mip);
                    if (direct is { } format)
                    {
                        if (data.Length < format.LevelBytes(width, height))
                        {
                            throw new InvalidDataException($"Level {mip} is {data.Length} bytes, short of {format.LevelBytes(width, height)}.");
                        }

                        levels.Add(data);
                    }
                    else
                    {
                        levels.Add(PixelDecoder.DecodeToRgba(info.Format, data, width, height));
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ObjectDisposedException or ArgumentException)
                {
                    first ??= ex;
                    break;
                }

                // A level smaller than one block is still a whole block on the GPU; keep going to 1×1.
            }

            if (levels.Count > 0)
            {
                // Decoding keeps the stored values, so an sRGB texture stays sRGB-encoded.
                GpuFormat format = direct ?? (info.Format.IsSrgb ? GpuFormat.Rgba8Srgb : GpuFormat.Rgba8);
                return new PreparedTexture(info.Name, format, TextureExport.LevelWidth(info, start), TextureExport.LevelHeight(info, start), levels, Decoded: direct is null);
            }
        }

        throw first is NotSupportedException ? new NotSupportedException(first.Message, first) : new InvalidDataException(first?.Message ?? "The texture has no levels.", first);
    }

    /// <summary>An RGBA image with a box-filtered mip chain made here.</summary>
    /// <param name="srgb">The image is colour, sRGB-encoded (decoded colour maps are); false for data such as normal maps.</param>
    public static PreparedTexture FromImage(string name, ModelImage image, bool srgb = false)
    {
        var levels = new List<byte[]> { image.Rgba };
        int width = image.Width, height = image.Height;
        byte[] current = image.Rgba;
        while (width > 1 || height > 1)
        {
            (current, width, height) = Halve(current, width, height);
            levels.Add(current);
        }

        return new PreparedTexture(name, srgb ? GpuFormat.Rgba8Srgb : GpuFormat.Rgba8, image.Width, image.Height, levels, Decoded: true);
    }

    /// <summary>The first level to upload so that it fits in <paramref name="maxSize"/>.</summary>
    public static int TopLevel(int width, int height, int mipCount, int maxSize)
    {
        int level = 0;
        while (level + 1 < mipCount && Math.Max(Math.Max(1, width >> level), Math.Max(1, height >> level)) > maxSize)
        {
            level++;
        }

        return level;
    }

    private static (byte[] Rgba, int Width, int Height) Halve(byte[] rgba, int width, int height)
    {
        int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
        var output = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Min(height - 1, y * 2), y1 = Math.Min(height - 1, (y * 2) + 1);
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Min(width - 1, x * 2), x1 = Math.Min(width - 1, (x * 2) + 1);
                for (int c = 0; c < 4; c++)
                {
                    int sum = rgba[(((y0 * width) + x0) * 4) + c] + rgba[(((y0 * width) + x1) * 4) + c]
                        + rgba[(((y1 * width) + x0) * 4) + c] + rgba[(((y1 * width) + x1) * 4) + c];
                    output[(((y * w) + x) * 4) + c] = (byte)((sum + 2) / 4);
                }
            }
        }

        return (output, w, h);
    }
}
