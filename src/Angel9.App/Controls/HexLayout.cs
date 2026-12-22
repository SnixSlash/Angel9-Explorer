namespace Angel9.App.Controls;

/// <summary>
/// Where things sit on a hex view line, in character columns:
/// "OFFSET  hh hh hh hh hh hh hh hh  hh hh hh hh hh hh hh hh  ascii…".
/// </summary>
public static class HexLayout
{
    public const int BytesPerLine = 16;

    /// <summary>Characters from the start of the hex area to the start of the text area.</summary>
    private const int HexAreaWidth = (BytesPerLine * 3) + 1 + 1;

    /// <summary>Total characters in a line.</summary>
    public static int LineLength(int offsetDigits) => TextColumn(offsetDigits, 0) + BytesPerLine;

    /// <summary>The column of the first hex digit of byte <paramref name="index"/> in a line.</summary>
    public static int HexColumn(int offsetDigits, int index) =>
        offsetDigits + 2 + (index * 3) + (index >= BytesPerLine / 2 ? 1 : 0);

    /// <summary>The column of byte <paramref name="index"/> in the text area.</summary>
    public static int TextColumn(int offsetDigits, int index) => offsetDigits + 2 + HexAreaWidth + index;

    /// <summary>
    /// The byte in a line under <paramref name="column"/>. Clicks left of the hex area land
    /// on the first byte, gaps on a neighbouring byte, and the far right on the last.
    /// </summary>
    public static int ByteAtColumn(int offsetDigits, int column)
    {
        int textStart = TextColumn(offsetDigits, 0);
        if (column >= textStart)
        {
            return Math.Clamp(column - textStart, 0, BytesPerLine - 1);
        }

        int relative = column - (offsetDigits + 2);
        if (relative < 0)
        {
            return 0;
        }

        // The second half of the line is shifted right by the extra space in the middle.
        int half = (BytesPerLine / 2) * 3;
        int index = relative < half ? relative / 3 : (BytesPerLine / 2) + ((relative - half - 1) / 3);
        return Math.Clamp(index, 0, BytesPerLine - 1);
    }
}
