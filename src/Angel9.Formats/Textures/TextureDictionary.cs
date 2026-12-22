// Record layout and checks follow OpenRPF9 (MIT, see THIRD-PARTY-NOTICES.md) and agree with
// what rpf9-explorer and PercyStar report. None of it has been checked against real files here.

using Angel9.Formats.Imaging;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Textures;

/// <summary>
/// A texture dictionary resource: a list of textures whose records sit in the system part
/// and whose pixels sit, tiled, in the graphics part.
/// </summary>
/// <remarks>
/// Dictionary (at system offset 0): +0x08 page map pointer, +0x20 pointer to u32 name
/// hashes, +0x28 u16 hash count, +0x30 pointer to u64 texture pointers, +0x38 u16 count,
/// +0x3A u16 capacity. Texture record (0x70 bytes): +0x08 u32 allocation in elements,
/// +0x0C u16 element size, +0x18 graphics pointer, +0x28 pointer to its own +0x50, +0x30 name
/// descriptor, +0x38/+0x3A u16 width/height, +0x3C u16 depth, +0x3E u8 dimension
/// (1 2D, 2 cube, 3 volume), +0x3F u8 DXGI format, +0x40 u8 tile mode (5), +0x42 u8 mip count.
/// </remarks>
public sealed class TextureDictionary : ITextureSource
{
    public const int RecordSize = 0x70;
    public const int MaxTextures = 4096;

    /// <summary>The tile mode byte all three tools see; AMD's SW_4KB_S.</summary>
    public const byte TiledMode = 5;

    private readonly ResourceData _resource;

    private TextureDictionary(ResourceData resource, IReadOnlyList<TextureInfo> textures)
    {
        _resource = resource;
        Textures = textures;
    }

    public IReadOnlyList<TextureInfo> Textures { get; }

    public ResourceData Resource => _resource;

    /// <summary>True if the system part starts like a texture dictionary.</summary>
    /// <param name="offset">Where the dictionary starts in the system part: 0 for a texture dictionary resource, elsewhere when embedded in a model.</param>
    public static bool LooksLikeDictionary(ResourceData resource, int offset = 0)
    {
        try
        {
            int count = resource.U16(offset + 0x38);
            return count is > 0 and <= MaxTextures
                && resource.U16(offset + 0x3A) >= count
                && resource.U16(offset + 0x28) == count
                && ResourceData.IsSystemPointer(resource.U64(offset + 0x20))
                && ResourceData.IsSystemPointer(resource.U64(offset + 0x30))
                && !FirstItemIsDrawable(resource, offset)
                && FirstRecordIsPlausible(resource, offset);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Real archives hold other resources whose roots pass the header test (bounds, for one),
    /// so the first record must look like a texture: sizes in range, a known format, a
    /// dimension and mip count that make sense. A record past what was decoded passes.
    /// </summary>
    private static bool FirstRecordIsPlausible(ResourceData resource, int offset)
    {
        ulong pointer;
        try
        {
            pointer = resource.U64(resource.Pointer(offset + 0x30, 8));
        }
        catch (InvalidDataException)
        {
            return true; // the item list lies past what was decoded
        }

        if (!ResourceData.IsSystemPointer(pointer))
        {
            return false;
        }

        long start = (long)(pointer - ResourceData.SystemBase);
        if (start >= resource.System.Length)
        {
            return true; // past what was decoded
        }

        if (start + RecordSize > resource.System.Length)
        {
            return false; // a real record is whole; seen in small bounds resources
        }

        int record = (int)start;

        int width = resource.U16(record + 0x38), height = resource.U16(record + 0x3A), depth = resource.U16(record + 0x3C);
        return width is >= 1 and <= 16384
            && height is >= 1 and <= 16384
            && depth is >= 1 and <= 2048
            && resource.U8(record + 0x3E) is >= 1 and <= 3
            && DxgiFormats.IsKnown(resource.U8(record + 0x3F))
            && resource.U8(record + 0x42) is >= 1 and <= 16;
    }

    /// <summary>A drawable dictionary has the same root, with drawables where the texture records would be.</summary>
    private static bool FirstItemIsDrawable(ResourceData resource, int offset)
    {
        try
        {
            ulong first = resource.U64(resource.Pointer(offset + 0x30, 8));
            return ResourceData.IsSystemPointer(first)
                && Models.ModelResource.LooksLikeDrawable(resource, (long)(first - ResourceData.SystemBase), embedded: true);
        }
        catch (InvalidDataException)
        {
            return false; // the items lie past what was decoded; keep the header's answer
        }
    }

    /// <summary>Reads the dictionary, or returns null if the resource is not one.</summary>
    /// <remarks>
    /// A texture whose record does not make sense is still listed, with <see cref="TextureInfo.Problem"/>
    /// saying why, so one odd record does not hide the rest.
    /// </remarks>
    public static TextureDictionary? TryRead(ResourceData resource, int offset = 0)
    {
        if (!LooksLikeDictionary(resource, offset))
        {
            return null;
        }

        int count = resource.U16(offset + 0x38);
        int hashes = resource.Pointer(offset + 0x20, count * 4);
        int pointers = resource.Pointer(offset + 0x30, count * 8);
        var textures = new List<TextureInfo>(count);
        var ranges = new List<(long Start, long End, int Index)>();
        for (int i = 0; i < count; i++)
        {
            uint hash = resource.U32(hashes + (i * 4));
            textures.Add(ReadRecord(resource, i, hash, pointers + (i * 8), ranges));
        }

        return new TextureDictionary(resource, textures);
    }

    public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules)
    {
        if (texture.Problem is { } problem)
        {
            throw new NotSupportedException(problem);
        }

        TextureLayout layout = Layout(texture, rules);
        bool volume = texture.Shape == TextureShape.Volume;

        // Arrays and cubes are stored slice after slice, each with all its mips.
        long start = texture.DataOffset + (volume ? 0 : slice * layout.SliceBytes);
        long length = layout.SliceBytes;
        ReadOnlySpan<byte> graphics = _resource.Graphics.Span;
        if (start < 0 || start >= graphics.Length)
        {
            throw new InvalidDataException($"{texture.Name}: its pixels start past the end of the {graphics.Length:N0}-byte graphics part.");
        }

        ReadOnlySpan<byte> allocation = graphics.Slice((int)start, (int)Math.Min(length, graphics.Length - start));
        return layout.Detile(allocation, mip, volume ? slice : 0);
    }

    internal static TextureLayout Layout(TextureInfo texture, TilingRules rules) =>
        TextureLayout.Compute(
            texture.Format,
            texture.Width,
            texture.Height,
            texture.MipCount,
            texture.TileBytes,
            texture.Depth,
            texture.Shape == TextureShape.Volume,
            rules);

    private static TextureInfo ReadRecord(ResourceData resource, int index, uint hash, int pointerOffset, List<(long Start, long End, int Index)> ranges)
    {
        string fallbackName = $"texture_{index:D3}";
        int t;
        try
        {
            t = resource.Pointer(pointerOffset, RecordSize);
        }
        catch (InvalidDataException ex)
        {
            return Unreadable(index, fallbackName, hash, ex.Message);
        }

        int width = resource.U16(t + 0x38);
        int height = resource.U16(t + 0x3A);
        int depth = resource.U16(t + 0x3C);
        int dimension = resource.U8(t + 0x3E);
        DxgiFormatInfo format = DxgiFormats.Get(resource.U8(t + 0x3F));
        int tileMode = resource.U8(t + 0x40);
        int mips = resource.U8(t + 0x42);
        (string name, ulong? key, string? nameProblem) = ReadName(resource, t, index);

        var problems = new List<string>();
        var notes = new List<string>();
        if (nameProblem is not null)
        {
            notes.Add(nameProblem);
        }

        if (width is < 1 or > 16384 || height is < 1 or > 16384 || depth is < 1 or > 2048)
        {
            problems.Add($"Size {width}x{height}x{depth} is out of range.");
        }

        if (dimension is < 1 or > 3 || (dimension == 2 && depth % 6 != 0))
        {
            problems.Add($"Dimension {dimension} with depth {depth} is not valid.");
        }

        if (!DxgiFormats.IsKnown(format.Code))
        {
            problems.Add($"Format {format.Code} is not a known DXGI format.");
        }
        else if (format.ElementBytes is not (1 or 2 or 4 or 8 or 16))
        {
            problems.Add($"{format.Name} has an element size the tiling rules do not cover.");
        }

        if (tileMode != TiledMode)
        {
            problems.Add($"Tile mode {tileMode} is not supported (only {TiledMode}, 4 KiB tiles, is known).");
        }

        if (resource.U64(t + 0x28) != ResourceData.SystemBase + (ulong)t + 0x50)
        {
            notes.Add("The record's self-pointer at +0x28 does not point at +0x50.");
        }

        if (format.ElementBytes > 0 && resource.U16(t + 0x0C) != format.ElementBytes)
        {
            notes.Add($"The record says {resource.U16(t + 0x0C)} bytes per element; {format.Name} has {format.ElementBytes}.");
        }

        long dataOffset = 0;
        long allocation = (long)resource.U32(t + 0x08) * Math.Max(1, format.ElementBytes);
        try
        {
            dataOffset = resource.GraphicsOffset(resource.U64(t + 0x18));
        }
        catch (InvalidDataException ex)
        {
            problems.Add(ex.Message);
        }

        TextureShape shape = dimension switch
        {
            2 => TextureShape.Cube,
            3 => TextureShape.Volume,
            _ => TextureShape.Flat,
        };

        var info = new TextureInfo
        {
            Index = index,
            Name = name,
            NameHash = hash,
            AssetKey = key,
            Width = width,
            Height = height,
            Depth = depth,
            Shape = shape,
            MipCount = mips,
            Format = format,
            TileBytes = TextureLayout.SmallTile,
            DataOffset = dataOffset,
            DataLength = allocation,
        };

        if (problems.Count == 0)
        {
            try
            {
                TextureLayout layout = Layout(info, TilingRules.Default);
                long expected = layout.SliceBytes * info.Slices;
                if (expected != allocation)
                {
                    notes.Add($"The record allocates {allocation:N0} bytes; the tiling layout needs {expected:N0}.");
                }
            }
            catch (InvalidDataException ex)
            {
                problems.Add(ex.Message);
            }

            if (problems.Count == 0)
            {
                long end = dataOffset + allocation;
                (long Start, long End, int Index) overlap = ranges.FirstOrDefault(range => dataOffset < range.End && range.Start < end);
                if (overlap.End > 0)
                {
                    notes.Add($"Its pixels overlap those of texture {overlap.Index}.");
                }

                if (end > resource.Graphics.Length)
                {
                    notes.Add($"Its pixels end at 0x{end:X}, past the {resource.Graphics.Length:N0}-byte graphics part; some levels may be missing.");
                }

                ranges.Add((dataOffset, end, index));
            }
        }

        return info with
        {
            Problem = problems.Count == 0 ? null : string.Join(" ", problems),
            Note = notes.Count == 0 ? null : string.Join(" ", notes),
        };
    }

    /// <summary>
    /// Reads the name descriptor: either eight zero bytes followed by the name, or a keyed
    /// descriptor holding a 64-bit asset key instead of a name.
    /// </summary>
    private static (string Name, ulong? Key, string? Problem) ReadName(ResourceData resource, int record, int index)
    {
        string fallback = $"texture_{index:D3}";
        try
        {
            int descriptor = resource.Pointer(record + 0x30, 8);
            if (resource.U64(descriptor) == 0)
            {
                return (resource.CString(descriptor + 8), null, null);
            }

            // Keyed: the descriptor's first word points 11 bytes before itself, the key follows.
            ulong key = resource.U64(descriptor + 8);
            if (resource.U64(descriptor) == ResourceData.SystemBase + (ulong)descriptor - 11 && key != 0)
            {
                return ($"texture_{key:X16}", key, null);
            }

            return (fallback, null, "The name descriptor is neither a name nor a known key layout.");
        }
        catch (InvalidDataException ex)
        {
            return (fallback, null, $"No readable name: {ex.Message}");
        }
    }

    private static TextureInfo Unreadable(int index, string name, uint hash, string problem) => new()
    {
        Index = index,
        Name = name,
        NameHash = hash,
        Width = 0,
        Height = 0,
        MipCount = 0,
        Format = DxgiFormats.Get(0),
        TileBytes = TextureLayout.SmallTile,
        DataOffset = 0,
        DataLength = 0,
        Problem = problem,
    };
}
