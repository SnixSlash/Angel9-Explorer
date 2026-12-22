namespace Angel9.Formats.Textures;

/// <summary>
/// The address-bit patterns used to undo tiling, one per element size: AMD's SW_4KB_S and
/// SW_64KB_D patterns, as OpenRPF9 (MIT, ported) and rpf9-explorer use them.
/// </summary>
/// <remarks>
/// <para>
/// Checked on the full game (docs/format-notes.md, Textures): every element size and tile size
/// that occurs. Where PercyStar reported other bit orders (1-byte elements, and 4-byte elements
/// in 4 KiB tiles), each texture's mip 0 halved matches its stored mip 1 at 46–68 dB with these
/// patterns and at 10–31 dB with PercyStar's, no better than a flat colour. So PercyStar's orders
/// were dropped.
/// </para>
/// <para>
/// Each pattern entry gives the source of one byte-address bit inside a tile: n &gt; 0 is
/// bit n-1 of x, n &lt; 0 is bit -n-1 of y, 100 + n is bit n-1 of the volume slice, and 0
/// means the bit is always 0 (it addresses a byte inside one element). Indexed by log2 of
/// the element size (1, 2, 4, 8, 16 bytes).
/// </para>
/// </remarks>
public sealed class TilingRules
{
    private TilingRules(string name, sbyte[][] small, sbyte[][] large)
    {
        Name = name;
        Small = small;
        Large = large;
    }

    /// <summary>AMD's 4KB_S and 64KB_D patterns. Texture records carry tile mode 5, which is SW_4KB_S in AMD's numbering.</summary>
    public static TilingRules Amd { get; } = new(
        "AMD",
        [
            [1, 2, 3, 4, -1, -2, -3, -4, -5, 5, -6, 6],
            [0, 1, 2, 3, -1, -2, -3, 4, -4, 5, -5, 6],
            [0, 0, 1, 2, -1, -2, -3, 3, -4, 4, -5, 5],
            [0, 0, 0, 1, -1, -2, 2, 3, -3, 4, -4, 5],
            [0, 0, 0, 0, -1, -2, 1, 2, -3, 3, -4, 4],
        ],
        [
            [1, 2, 3, -2, -1, -3, 4, -4, -5, 5, -6, 6, -7, 7, -8, 8],
            [0, 1, 2, 3, -1, -2, -3, 4, -4, 5, -5, 6, -6, 7, -7, 8],
            [0, 0, 1, 2, -1, -2, 3, -3, -4, 4, -5, 5, -6, 6, -7, 7],
            [0, 0, 0, 1, -1, 2, 3, -2, -3, 4, -4, 5, -5, 6, -6, 7],
            [0, 0, 0, 0, 1, -1, 2, -2, -3, 3, -4, 4, -5, 5, -6, 6],
        ]);

    /// <summary>The rules every texture is read with.</summary>
    public static TilingRules Default => Amd;

    public string Name { get; }

    /// <summary>Volume textures in 4 KiB tiles; OpenRPF9 and rpf9-explorer agree on these.</summary>
    internal static sbyte[][] Volume { get; } =
    [
        [1, 2, 101, -1, 102, -2, 3, 103, -3, 4, 104, -4],
        [0, 1, 101, -1, 102, -2, 2, 103, -3, 3, 104, -4],
        [0, 0, 1, -1, 101, -2, 2, 102, -3, 3, 103, -4],
        [0, 0, 0, 1, 101, -1, 2, 102, -2, 3, 103, -3],
        [0, 0, 0, 0, 101, -1, 1, 102, -2, 2, 103, -3],
    ];

    /// <summary>4 KiB tiles.</summary>
    internal sbyte[][] Small { get; }

    /// <summary>64 KiB tiles.</summary>
    internal sbyte[][] Large { get; }

    public override string ToString() => Name;
}
