namespace Angel9.Formats.Media.Bink2;

/// <summary>
/// One 8-bit plane of a decoded frame: the coded area (32-aligned for luma and alpha, 16 for
/// chroma) with a margin all round that repeats the edge pixels, so motion compensation can read
/// a little outside the picture without checks.
/// </summary>
internal sealed class Bink2Plane
{
    /// <summary>Margin on every side, in pixels.</summary>
    public const int Margin = 32;

    public Bink2Plane(int width, int height, byte fill)
    {
        Width = width;
        Height = height;
        Stride = width + (2 * Margin);
        Data = new byte[Stride * (height + (2 * Margin))];
        Data.AsSpan().Fill(fill);
    }

    /// <summary>Coded width.</summary>
    public int Width { get; }

    /// <summary>Coded height.</summary>
    public int Height { get; }

    public int Stride { get; }

    public byte[] Data { get; }

    /// <summary>Index of coded-area position (<paramref name="x"/>, <paramref name="y"/>) in <see cref="Data"/>.</summary>
    public int Index(int x, int y) => ((y + Margin) * Stride) + x + Margin;

    /// <summary>True if the rectangle lies inside the padded buffer.</summary>
    public bool Contains(int x, int y, int width, int height) =>
        x >= -Margin && y >= -Margin && x + width <= Width + Margin && y + height <= Height + Margin;

    /// <summary>Fills the margin by repeating the edge pixels of the coded area.</summary>
    public void ExtendEdges()
    {
        Span<byte> data = Data;
        for (int y = 0; y < Height; y++)
        {
            Span<byte> row = data.Slice((y + Margin) * Stride, Stride);
            row[..Margin].Fill(row[Margin]);
            row[(Margin + Width)..].Fill(row[Margin + Width - 1]);
        }

        ReadOnlySpan<byte> first = data.Slice(Margin * Stride, Stride);
        ReadOnlySpan<byte> last = data.Slice((Margin + Height - 1) * Stride, Stride);
        for (int y = 0; y < Margin; y++)
        {
            first.CopyTo(data.Slice(y * Stride, Stride));
            last.CopyTo(data.Slice((Margin + Height + y) * Stride, Stride));
        }
    }
}

/// <summary>The planes of one frame in coding order: Y, C1 (Cr), C2 (Cb) and, with alpha, A.</summary>
internal sealed class Bink2Frame
{
    public Bink2Frame(int codedWidth, int codedHeight, bool alpha)
    {
        Planes = alpha
            ? [new(codedWidth, codedHeight, 0), new(codedWidth / 2, codedHeight / 2, 128), new(codedWidth / 2, codedHeight / 2, 128), new(codedWidth, codedHeight, 255)]
            : [new(codedWidth, codedHeight, 0), new(codedWidth / 2, codedHeight / 2, 128), new(codedWidth / 2, codedHeight / 2, 128)];
    }

    public Bink2Plane[] Planes { get; }
}

/// <summary>What the loop filter needs to know about one 8×8 block.</summary>
/// <param name="Word">For a block of an INTRA macroblock: 0x8000 | strength &lt;&lt; 13 | DC; 0 for the others.</param>
/// <param name="MvX">The vector of the block's 16×16 luma quadrant (coded units), for the others.</param>
/// <param name="MvY">The vertical part of that vector.</param>
internal readonly record struct Bink2BlockInfo(short Word, short MvX, short MvY);
