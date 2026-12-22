using Angel9.Formats.Imaging;

namespace Angel9.Formats.Textures;

/// <summary>
/// The six faces of a cube texture, in the order they are stored (Direct3D's: +X, −X, +Y, −Y,
/// +Z, −Z), and an unfolded "cross" that shows them together.
/// </summary>
public static class CubeFaces
{
    public const int Count = 6;

    /// <summary>"+X", "−X", "+Y", "−Y", "+Z", "−Z".</summary>
    public static IReadOnlyList<string> Names { get; } = ["+X", "−X", "+Y", "−Y", "+Z", "−Z"];

    /// <summary>Faces across and down in the cross.</summary>
    public const int CrossColumns = 4, CrossRows = 3;

    // Seen from inside the cube: −X, +Z, +X, −Z across the middle, +Y above +Z and −Y below it.
    // With Direct3D's face orientation, faces that touch in the cross share that edge.
    private static readonly (int Column, int Row)[] Cells = [(2, 1), (0, 1), (1, 0), (1, 2), (1, 1), (3, 1)];

    /// <summary>The cross cell (column, row) of face <paramref name="face"/> (0–5).</summary>
    public static (int Column, int Row) CellOf(int face) => Cells[face];

    /// <summary>The face shown at cross cell (<paramref name="column"/>, <paramref name="row"/>), or −1 for an empty cell.</summary>
    public static int FaceAt(int column, int row) => Array.IndexOf(Cells, (column, row));

    /// <summary>The faces' names for a slice picker: "Face 0 (+X)", or "Face 7 (cube 1, −X)" in a cube array.</summary>
    public static string SliceName(int slice, int slices) =>
        slices == Count ? $"Face {slice} ({Names[slice]})" : $"Face {slice} (cube {slice / Count}, {Names[slice % Count]})";

    /// <summary>
    /// Lays six faces (RGBA, each <paramref name="width"/>×<paramref name="height"/>) out as a cross
    /// four faces wide and three high; the cells no face covers are transparent.
    /// </summary>
    public static byte[] Cross(IReadOnlyList<byte[]> faces, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(faces.Count, Count);
        int stride = CrossColumns * width * 4;
        byte[] cross = new byte[checked(stride * CrossRows * height)];
        for (int face = 0; face < Count; face++)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(faces[face].Length, width * height * 4);
            (int column, int row) = Cells[face];
            for (int y = 0; y < height; y++)
            {
                faces[face].AsSpan(y * width * 4, width * 4).CopyTo(cross.AsSpan(((row * height) + y) * stride + (column * width * 4)));
            }
        }

        return cross;
    }

    /// <summary>
    /// Decodes level <paramref name="mip"/> of the six faces of cube <paramref name="cube"/> (0 unless
    /// it is a cube array) and lays them out as a cross.
    /// </summary>
    /// <exception cref="NotSupportedException">Not a cube, or a face cannot be decoded.</exception>
    public static (byte[] Rgba, int Width, int Height) DecodeCross(ITextureSource source, TextureInfo texture, int mip, TilingRules rules, int cube = 0)
    {
        if (texture.Shape != TextureShape.Cube)
        {
            throw new NotSupportedException($"{texture.Name} is not a cube.");
        }

        int width = TextureExport.LevelWidth(texture, mip), height = TextureExport.LevelHeight(texture, mip);
        byte[][] faces = [.. Enumerable.Range(0, Count).Select(face => TextureExport.DecodeRgba(source, texture, mip, rules, (cube * Count) + face))];
        return (Cross(faces, width, height), CrossColumns * width, CrossRows * height);
    }

    /// <summary>Writes level <paramref name="mip"/> of a cube's faces as one PNG cross.</summary>
    public static void WriteCrossPng(Stream output, ITextureSource source, TextureInfo texture, int mip, TilingRules rules, int cube = 0)
    {
        (byte[] rgba, int width, int height) = DecodeCross(source, texture, mip, rules, cube);
        PngWriter.Write(output, rgba, width, height);
    }
}
