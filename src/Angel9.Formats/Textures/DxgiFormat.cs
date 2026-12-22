namespace Angel9.Formats.Textures;

/// <summary>How the texels of a format are turned into colours for viewing.</summary>
public enum PixelEncoding
{
    /// <summary>Recognised but not decoded (integer formats, odd sizes).</summary>
    None,
    Bc1,
    Bc2,
    Bc3,
    Bc4,
    Bc4Signed,
    Bc5,
    Bc5Signed,
    Bc6HUnsigned,
    Bc6HSigned,
    Bc7,
    Rgba8,
    Rgba8Signed,
    Bgra8,
    Bgrx8,
    Rg8,
    Rg8Signed,
    R8,
    R8Signed,
    A8,
    Rgba16,
    Rgba16Signed,
    Rgba16Float,
    Rg16,
    Rg16Float,
    R16,
    R16Float,
    Rgba32Float,
    Rg32Float,
    R32Float,
    Rgb10A2,
    Rg11B10Float,
    B5G6R5,
    B5G5R5A1,
}

/// <summary>What is known about one DXGI format code.</summary>
/// <param name="ElementBytes">Bytes per texel, or per 4x4 block for block-compressed formats.</param>
/// <param name="BlockSize">1 for plain formats, 4 for block-compressed ones.</param>
public sealed record DxgiFormatInfo(int Code, string Name, int ElementBytes, int BlockSize, PixelEncoding Encoding, bool IsSrgb = false)
{
    public bool IsBlockCompressed => BlockSize > 1;

    public bool CanDecode => Encoding != PixelEncoding.None;

    /// <summary>True for high-dynamic-range formats, which are tone-mapped for display.</summary>
    public bool IsHdr => Encoding is PixelEncoding.Bc6HUnsigned or PixelEncoding.Bc6HSigned or PixelEncoding.Rgba16Float
        or PixelEncoding.Rg16Float or PixelEncoding.R16Float or PixelEncoding.Rgba32Float or PixelEncoding.Rg32Float
        or PixelEncoding.R32Float or PixelEncoding.Rg11B10Float;

    /// <summary>Bytes in one row of elements and in a whole level of the given size.</summary>
    public long LevelBytes(int width, int height) =>
        (long)ElementsAcross(width) * ElementsAcross(height) * ElementBytes;

    /// <summary>Elements needed to cover <paramref name="pixels"/> pixels.</summary>
    public int ElementsAcross(int pixels) => (Math.Max(1, pixels) + BlockSize - 1) / BlockSize;
}

/// <summary>
/// The DXGI formats textures are reported to use (D3D numbering, which is what the
/// format bytes in texture records hold according to other tools; unverified).
/// </summary>
public static class DxgiFormats
{
    private static readonly Dictionary<int, DxgiFormatInfo> Known = Build();

    public static IEnumerable<DxgiFormatInfo> All => Known.Values.OrderBy(format => format.Code);

    /// <summary>The format with this code, or an undecodable placeholder if it is not known.</summary>
    public static DxgiFormatInfo Get(int code) =>
        Known.TryGetValue(code, out DxgiFormatInfo? info) ? info : new DxgiFormatInfo(code, $"DXGI {code}", 0, 1, PixelEncoding.None);

    public static bool IsKnown(int code) => Known.ContainsKey(code);

    private static Dictionary<int, DxgiFormatInfo> Build()
    {
        DxgiFormatInfo[] formats =
        [
            new(2, "R32G32B32A32_FLOAT", 16, 1, PixelEncoding.Rgba32Float),
            new(3, "R32G32B32A32_UINT", 16, 1, PixelEncoding.None),
            new(4, "R32G32B32A32_SINT", 16, 1, PixelEncoding.None),
            new(10, "R16G16B16A16_FLOAT", 8, 1, PixelEncoding.Rgba16Float),
            new(11, "R16G16B16A16_UNORM", 8, 1, PixelEncoding.Rgba16),
            new(12, "R16G16B16A16_UINT", 8, 1, PixelEncoding.None),
            new(13, "R16G16B16A16_SNORM", 8, 1, PixelEncoding.Rgba16Signed),
            new(14, "R16G16B16A16_SINT", 8, 1, PixelEncoding.None),
            new(16, "R32G32_FLOAT", 8, 1, PixelEncoding.Rg32Float),
            new(17, "R32G32_UINT", 8, 1, PixelEncoding.None),
            new(18, "R32G32_SINT", 8, 1, PixelEncoding.None),
            new(24, "R10G10B10A2_UNORM", 4, 1, PixelEncoding.Rgb10A2),
            new(25, "R10G10B10A2_UINT", 4, 1, PixelEncoding.None),
            new(26, "R11G11B10_FLOAT", 4, 1, PixelEncoding.Rg11B10Float),
            new(28, "R8G8B8A8_UNORM", 4, 1, PixelEncoding.Rgba8),
            new(29, "R8G8B8A8_UNORM_SRGB", 4, 1, PixelEncoding.Rgba8, IsSrgb: true),
            new(30, "R8G8B8A8_UINT", 4, 1, PixelEncoding.None),
            new(31, "R8G8B8A8_SNORM", 4, 1, PixelEncoding.Rgba8Signed),
            new(32, "R8G8B8A8_SINT", 4, 1, PixelEncoding.None),
            new(34, "R16G16_FLOAT", 4, 1, PixelEncoding.Rg16Float),
            new(35, "R16G16_UNORM", 4, 1, PixelEncoding.Rg16),
            new(36, "R16G16_UINT", 4, 1, PixelEncoding.None),
            new(37, "R16G16_SNORM", 4, 1, PixelEncoding.None),
            new(38, "R16G16_SINT", 4, 1, PixelEncoding.None),
            new(41, "R32_FLOAT", 4, 1, PixelEncoding.R32Float),
            new(42, "R32_UINT", 4, 1, PixelEncoding.None),
            new(43, "R32_SINT", 4, 1, PixelEncoding.None),
            new(49, "R8G8_UNORM", 2, 1, PixelEncoding.Rg8),
            new(50, "R8G8_UINT", 2, 1, PixelEncoding.None),
            new(51, "R8G8_SNORM", 2, 1, PixelEncoding.Rg8Signed),
            new(52, "R8G8_SINT", 2, 1, PixelEncoding.None),
            new(54, "R16_FLOAT", 2, 1, PixelEncoding.R16Float),
            new(56, "R16_UNORM", 2, 1, PixelEncoding.R16),
            new(57, "R16_UINT", 2, 1, PixelEncoding.None),
            new(58, "R16_SNORM", 2, 1, PixelEncoding.None),
            new(59, "R16_SINT", 2, 1, PixelEncoding.None),
            new(61, "R8_UNORM", 1, 1, PixelEncoding.R8),
            new(62, "R8_UINT", 1, 1, PixelEncoding.None),
            new(63, "R8_SNORM", 1, 1, PixelEncoding.R8Signed),
            new(64, "R8_SINT", 1, 1, PixelEncoding.None),
            new(65, "A8_UNORM", 1, 1, PixelEncoding.A8),
            new(71, "BC1_UNORM", 8, 4, PixelEncoding.Bc1),
            new(72, "BC1_UNORM_SRGB", 8, 4, PixelEncoding.Bc1, IsSrgb: true),
            new(74, "BC2_UNORM", 16, 4, PixelEncoding.Bc2),
            new(75, "BC2_UNORM_SRGB", 16, 4, PixelEncoding.Bc2, IsSrgb: true),
            new(77, "BC3_UNORM", 16, 4, PixelEncoding.Bc3),
            new(78, "BC3_UNORM_SRGB", 16, 4, PixelEncoding.Bc3, IsSrgb: true),
            new(80, "BC4_UNORM", 8, 4, PixelEncoding.Bc4),
            new(81, "BC4_SNORM", 8, 4, PixelEncoding.Bc4Signed),
            new(83, "BC5_UNORM", 16, 4, PixelEncoding.Bc5),
            new(84, "BC5_SNORM", 16, 4, PixelEncoding.Bc5Signed),
            new(85, "B5G6R5_UNORM", 2, 1, PixelEncoding.B5G6R5),
            new(86, "B5G5R5A1_UNORM", 2, 1, PixelEncoding.B5G5R5A1),
            new(87, "B8G8R8A8_UNORM", 4, 1, PixelEncoding.Bgra8),
            new(88, "B8G8R8X8_UNORM", 4, 1, PixelEncoding.Bgrx8),
            new(91, "B8G8R8A8_UNORM_SRGB", 4, 1, PixelEncoding.Bgra8, IsSrgb: true),
            new(93, "B8G8R8X8_UNORM_SRGB", 4, 1, PixelEncoding.Bgrx8, IsSrgb: true),
            new(95, "BC6H_UF16", 16, 4, PixelEncoding.Bc6HUnsigned),
            new(96, "BC6H_SF16", 16, 4, PixelEncoding.Bc6HSigned),
            new(98, "BC7_UNORM", 16, 4, PixelEncoding.Bc7),
            new(99, "BC7_UNORM_SRGB", 16, 4, PixelEncoding.Bc7, IsSrgb: true),
        ];
        return formats.ToDictionary(format => format.Code);
    }
}
