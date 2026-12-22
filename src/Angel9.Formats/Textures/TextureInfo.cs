using Angel9.Formats.Imaging;

namespace Angel9.Formats.Textures;

/// <summary>What one texture is, as read from its record. Offsets are into the source's pixel data.</summary>
public sealed record TextureInfo
{
    public required int Index { get; init; }

    public required string Name { get; init; }

    /// <summary>Reported to be joaat of the name (unverified).</summary>
    public uint? NameHash { get; init; }

    /// <summary>Reported to be MurmurHash3 x64-128 (seed 0, low half) of the name (unverified).</summary>
    public ulong? AssetKey { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    /// <summary>Array slices, cube faces (6 per cube) or volume slices.</summary>
    public int Depth { get; init; } = 1;

    public TextureShape Shape { get; init; } = TextureShape.Flat;

    public required int MipCount { get; init; }

    /// <summary>
    /// For pool textures, how many of the largest mips the game streams in; the rest form the
    /// mip tail. A pool cube keeps a smaller copy of itself for each of these (see
    /// <see cref="TexturePool"/>). Zero for dictionary textures.
    /// </summary>
    public int StreamedMips { get; init; }

    public required DxgiFormatInfo Format { get; init; }

    /// <summary>4096 or 65536.</summary>
    public required int TileBytes { get; init; }

    /// <summary>Where the texture's tiled data starts in the source.</summary>
    public required long DataOffset { get; init; }

    public required long DataLength { get; init; }

    /// <summary>Why the texture cannot be shown, if it cannot.</summary>
    public string? Problem { get; init; }

    /// <summary>Something odd about the record that does not stop decoding.</summary>
    public string? Note { get; init; }

    /// <summary>Array slices or cube faces stored as separate allocations; 1 for a volume.</summary>
    public int Slices => Shape == TextureShape.Volume ? 1 : Depth;

    public bool CanDecode => Problem is null && Format.CanDecode;

    public string ShapeText => Shape switch
    {
        TextureShape.Cube => Depth == 6 ? "Cube" : $"Cube array ({Depth / 6})",
        TextureShape.Volume => $"Volume ({Depth} slices)",
        _ => Depth > 1 ? $"Array ({Depth})" : "2D",
    };

    public override string ToString() => $"{Name} {Width}x{Height} {Format.Name}";
}

/// <summary>Something that holds textures: a texture dictionary or a texture pool.</summary>
public interface ITextureSource
{
    IReadOnlyList<TextureInfo> Textures { get; }

    /// <summary>
    /// Reads one level of one array slice or cube face (for a volume, one depth slice) and
    /// returns its elements row after row.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is missing or does not fit the layout.</exception>
    /// <exception cref="NotSupportedException">The texture's storage is not supported.</exception>
    byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules);
}

/// <summary>Decoding and export shared by every texture source.</summary>
public static class TextureExport
{
    /// <summary>Decodes one level to 8-bit RGBA for display or PNG.</summary>
    public static byte[] DecodeRgba(ITextureSource source, TextureInfo texture, int mip, TilingRules rules, int slice = 0)
    {
        ThrowIfUnusable(texture);
        byte[] elements = source.ReadLevel(texture, mip, slice, rules);
        return PixelDecoder.DecodeToRgba(texture.Format, elements, LevelWidth(texture, mip), LevelHeight(texture, mip));
    }

    public static int LevelWidth(TextureInfo texture, int mip) => Math.Max(1, texture.Width >> mip);

    public static int LevelHeight(TextureInfo texture, int mip) => Math.Max(1, texture.Height >> mip);

    /// <summary>The largest level of at most <paramref name="maxPixels"/> pixels, for quick previews.</summary>
    public static int PreviewMip(TextureInfo texture, long maxPixels)
    {
        int mip = 0;
        while (mip + 1 < texture.MipCount && (long)LevelWidth(texture, mip) * LevelHeight(texture, mip) > maxPixels)
        {
            mip++;
        }

        return mip;
    }

    /// <param name="slice">The array slice, cube face or volume slice; null for the first one, or for a cube its six faces as a cross.</param>
    public static void WritePng(Stream output, ITextureSource source, TextureInfo texture, int mip, TilingRules rules, int? slice = null)
    {
        if (slice is null && texture.Shape == TextureShape.Cube)
        {
            ThrowIfUnusable(texture);
            CubeFaces.WriteCrossPng(output, source, texture, mip, rules);
            return;
        }

        byte[] rgba = DecodeRgba(source, texture, mip, rules, slice ?? 0);
        PngWriter.Write(output, rgba, LevelWidth(texture, mip), LevelHeight(texture, mip));
    }

    /// <summary>
    /// Writes every slice and mip as stored, de-tiled, in the texture's own format. If the
    /// top levels cannot be read, the file starts at the first level that can, and the
    /// returned number says which that was.
    /// </summary>
    public static int WriteDds(Stream output, ITextureSource source, TextureInfo texture, TilingRules rules)
    {
        if (texture.Problem is { } problem)
        {
            throw new NotSupportedException(problem);
        }

        int slices = texture.Shape == TextureShape.Volume ? texture.Depth : texture.Slices;
        List<byte[]>[] levels = new List<byte[]>[texture.MipCount];
        Exception? firstFailure = null;
        for (int mip = 0; mip < texture.MipCount; mip++)
        {
            try
            {
                int levelSurfaces = texture.Shape == TextureShape.Volume ? Math.Max(1, texture.Depth >> mip) : slices;
                levels[mip] = [.. Enumerable.Range(0, levelSurfaces).Select(slice => source.ReadLevel(texture, mip, slice, rules))];
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                firstFailure ??= ex;
                levels[mip] = null!;
            }
        }

        // The longest run of readable levels, starting at the first readable one.
        int first = Array.FindIndex(levels, level => level is not null);
        if (first < 0)
        {
            throw firstFailure is NotSupportedException ? new NotSupportedException(firstFailure.Message, firstFailure) : new InvalidDataException(firstFailure?.Message, firstFailure);
        }

        int count = 0;
        while (first + count < levels.Length && levels[first + count] is not null)
        {
            count++;
        }

        IEnumerable<ReadOnlyMemory<byte>> surfaces = texture.Shape == TextureShape.Volume
            ? Enumerable.Range(first, count).SelectMany(mip => levels[mip]).Select(data => (ReadOnlyMemory<byte>)data)
            : Enumerable.Range(0, slices).SelectMany(slice => Enumerable.Range(first, count).Select(mip => (ReadOnlyMemory<byte>)levels[mip][slice]));

        DdsWriter.Write(
            output,
            texture.Format,
            LevelWidth(texture, first),
            LevelHeight(texture, first),
            Math.Max(1, texture.Depth >> first),
            count,
            texture.Shape == TextureShape.Cube ? Math.Max(1, texture.Depth / 6) : texture.Slices,
            texture.Shape,
            surfaces);
        return first;
    }

    private static void ThrowIfUnusable(TextureInfo texture)
    {
        if (texture.Problem is { } problem)
        {
            throw new NotSupportedException(problem);
        }

        if (!texture.Format.CanDecode)
        {
            throw new NotSupportedException($"{texture.Format.Name} textures cannot be decoded yet.");
        }
    }
}
