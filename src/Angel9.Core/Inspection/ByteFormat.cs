using System.Text;

namespace Angel9.Core.Inspection;

/// <summary>Turns raw bytes into text for the clipboard.</summary>
public static class ByteFormat
{
    /// <summary>Upper-case hex pairs separated by spaces: "4D 5A 90".</summary>
    public static string ToHex(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        const string Digits = "0123456789ABCDEF";
        return string.Create((data.Length * 3) - 1, data, static (chars, bytes) =>
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                int position = i * 3;
                chars[position] = Digits[bytes[i] >> 4];
                chars[position + 1] = Digits[bytes[i] & 0xF];
                if (position + 2 < chars.Length)
                {
                    chars[position + 2] = ' ';
                }
            }
        });
    }

    /// <summary>
    /// The bytes read as UTF-8. Invalid sequences become U+FFFD, and control characters
    /// other than tab and line breaks become '.', so the result is safe to paste anywhere.
    /// </summary>
    public static string ToText(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            data = data[3..];
        }

        string text = Encoding.UTF8.GetString(data);
        return string.Create(text.Length, text, static (chars, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                chars[i] = char.IsControl(c) && c is not ('\t' or '\r' or '\n') ? '.' : c;
            }
        });
    }
}
