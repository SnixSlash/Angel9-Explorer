namespace Angel9.Core.Naming;

/// <summary>
/// Pulls candidate names out of data: identifiers and paths in text, and printable runs in
/// binary data (like the Unix <c>strings</c> tool). Names found in one file are often the
/// hashed names of others, so harvesting an archive's own contents names much of it.
/// </summary>
public static class NameHarvester
{
    public const int MinLength = 3;
    public const int MaxLength = 128;

    /// <summary>Shortest printable run taken from binary data.</summary>
    public const int MinRunLength = 4;

    /// <summary>
    /// Adds every candidate found in <paramref name="data"/> to <paramref name="names"/>. In
    /// text, every word counts; in binary data only zero-terminated strings do, since short
    /// printable runs turn up by chance in any binary data.
    /// </summary>
    public static void Harvest(ReadOnlySpan<byte> data, ISet<string> names)
    {
        bool text = Inspection.TextPreview.IsLikelyText(data[..Math.Min(data.Length, 512)], cutShort: true);
        int start = -1;
        for (int i = 0; i <= data.Length; i++)
        {
            bool printable = i < data.Length && data[i] is >= 0x20 and < 0x7F;
            if (printable)
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            bool terminated = i < data.Length && data[i] == 0;
            if (start >= 0 && i - start >= MinRunLength && (text || terminated))
            {
                Tokens(data[start..i], names);
            }

            start = -1;
        }
    }

    /// <summary>Splits a printable run into name-like tokens: letters, digits, and _ . / - inside them.</summary>
    private static void Tokens(ReadOnlySpan<byte> run, ISet<string> names)
    {
        int start = -1;
        for (int i = 0; i <= run.Length; i++)
        {
            bool part = i < run.Length && IsNameByte(run[i]);
            if (part)
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            if (start >= 0)
            {
                Take(run[start..i], names);
            }

            start = -1;
        }
    }

    private static void Take(ReadOnlySpan<byte> token, ISet<string> names)
    {
        // Separators are only kept between name characters.
        while (!token.IsEmpty && token[0] is (byte)'.' or (byte)'/' or (byte)'-')
        {
            token = token[1..];
        }

        while (!token.IsEmpty && token[^1] is (byte)'.' or (byte)'/' or (byte)'-')
        {
            token = token[..^1];
        }

        if (token.Length is < MinLength or > MaxLength
            || (token.IndexOfAnyInRange((byte)'a', (byte)'z') < 0 && token.IndexOfAnyInRange((byte)'A', (byte)'Z') < 0))
        {
            return;
        }

        // Pure hex such as "0x5000ABCD" or "DEADBEEF" is a number, not a name.
        ReadOnlySpan<byte> digits = token.StartsWith("0x"u8) ? token[2..] : token;
        if (digits.Length >= 6 && digits.IndexOfAnyExcept("0123456789abcdefABCDEF"u8) < 0)
        {
            return;
        }

        // Byte patterns in binary data ("_B_B", "zzzz") are not names: ask for some variety.
        Span<bool> seen = stackalloc bool[128];
        int distinct = 0;
        for (int i = 0; i < token.Length; i++)
        {
            if (i >= 2 && token[i] == token[i - 1] && token[i] == token[i - 2])
            {
                return;
            }

            if (!seen[token[i]])
            {
                seen[token[i]] = true;
                distinct++;
            }
        }

        if (distinct < 3)
        {
            return;
        }

        names.Add(System.Text.Encoding.ASCII.GetString(token));
    }

    private static bool IsNameByte(byte value) =>
        value is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
            or (byte)'_' or (byte)'.' or (byte)'/' or (byte)'-';
}
