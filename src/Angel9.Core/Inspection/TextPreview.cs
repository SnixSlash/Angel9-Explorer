using System.Text;
using System.Text.Unicode;
using Angel9.Core.IO;

namespace Angel9.Core.Inspection;

/// <summary>
/// The start of some data decoded as text, for previewing. At most a fixed number of bytes
/// is read, so a huge entry costs no more than a small one.
/// </summary>
/// <param name="Text">Empty when the data does not look like text and showing it was not forced.</param>
/// <param name="EncodingName">"UTF-8", "UTF-16 LE" or "UTF-16 BE".</param>
/// <param name="ShownBytes">How many bytes <paramref name="Text"/> was decoded from.</param>
public sealed record TextPreview(string Text, string EncodingName, long ShownBytes, long TotalBytes, bool LooksLikeText)
{
    public const int DefaultMaxBytes = 512 * 1024;

    /// <summary>How many leading bytes decide whether data looks like text.</summary>
    public const int SniffLength = 8 * 1024;

    public bool IsTruncated => ShownBytes < TotalBytes;

    /// <summary>Reads up to <paramref name="maxBytes"/> from the start of <paramref name="source"/>.</summary>
    /// <param name="force">Decode even if the data does not look like text.</param>
    public static TextPreview Load(IByteSource source, int maxBytes = DefaultMaxBytes, bool force = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 4);
        byte[] buffer = new byte[(int)Math.Min(source.Length, maxBytes)];
        int read = source.Read(0, buffer);
        ReadOnlySpan<byte> data = buffer.AsSpan(0, read);

        (Encoding encoding, string name, int bomLength) = DetectEncoding(data);
        ReadOnlySpan<byte> body = data[bomLength..];
        ReadOnlySpan<byte> sample = body[..Math.Min(body.Length, SniffLength)];
        bool cutShort = sample.Length < body.Length || read < source.Length;
        bool looksLikeText = bomLength == 0 || encoding is UTF8Encoding
            ? IsLikelyText(sample, cutShort)
            : LooksLikeUtf16(sample, encoding);
        if (!looksLikeText && !force)
        {
            return new TextPreview(string.Empty, name, 0, source.Length, LooksLikeText: false);
        }

        // Decode without flushing when cut short, so a character split by the cut is dropped, not mangled.
        Decoder decoder = encoding.GetDecoder();
        bool complete = read == source.Length;
        char[] chars = new char[decoder.GetCharCount(body, flush: complete)];
        int count = decoder.GetChars(body, chars, flush: complete);
        ReplaceControlCharacters(chars.AsSpan(0, count));

        return new TextPreview(new string(chars, 0, count), name, read, source.Length, looksLikeText);
    }

    /// <summary>
    /// True for data with no NUL bytes, few other control characters, and valid UTF-8 (a
    /// sequence cut off at the end is allowed when <paramref name="cutShort"/> is set).
    /// </summary>
    public static bool IsLikelyText(ReadOnlySpan<byte> sample, bool cutShort = false)
    {
        if (sample.IsEmpty)
        {
            return true;
        }

        if (sample.Contains((byte)0))
        {
            return false;
        }

        int controls = 0;
        foreach (byte value in sample)
        {
            if (value is < 0x20 and not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B) or 0x7F)
            {
                controls++;
            }
        }

        if (controls * 100 > sample.Length)
        {
            return false;
        }

        return Utf8.IsValid(cutShort ? TrimIncompleteSequence(sample) : sample);
    }

    /// <summary>The same test for data that starts with a UTF-16 byte order mark, which binary data can too.</summary>
    private static bool LooksLikeUtf16(ReadOnlySpan<byte> sample, Encoding encoding)
    {
        string text = encoding.GetString(sample[..(sample.Length & ~1)]);
        int suspicious = 0;
        foreach (char c in text)
        {
            if ((c < 0x20 && c is not ('\t' or '\n' or '\r' or '\f' or '\e')) || c is '\u007F' or '�')
            {
                suspicious++;
            }
        }

        return suspicious * 100 <= text.Length;
    }

    private static (Encoding Encoding, string Name, int BomLength) DetectEncoding(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return (Encoding.UTF8, "UTF-8", 3);
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return (Encoding.Unicode, "UTF-16 LE", 2);
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return (Encoding.BigEndianUnicode, "UTF-16 BE", 2);
        }

        return (Encoding.UTF8, "UTF-8", 0);
    }

    /// <summary>Drops a multi-byte UTF-8 sequence left incomplete at the end of a sample.</summary>
    private static ReadOnlySpan<byte> TrimIncompleteSequence(ReadOnlySpan<byte> data)
    {
        // A lead byte within the last three bytes, with fewer continuation bytes after it than it announces.
        for (int back = 1; back <= Math.Min(3, data.Length); back++)
        {
            byte value = data[^back];
            if ((value & 0xC0) == 0x80)
            {
                continue; // continuation byte
            }

            int needed = value >= 0xF0 ? 4 : value >= 0xE0 ? 3 : value >= 0xC0 ? 2 : 1;
            return needed > back ? data[..^back] : data;
        }

        return data;
    }

    /// <summary>
    /// Shows control characters other than tab and line breaks as their Unicode symbols
    /// (␀, ␁ …), so they are visible and cannot upset the text box.
    /// </summary>
    private static void ReplaceControlCharacters(Span<char> chars)
    {
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c < 0x20 && c is not ('\t' or '\n' or '\r'))
            {
                chars[i] = (char)(0x2400 + c);
            }
            else if (c == 0x7F)
            {
                chars[i] = '␡';
            }
        }
    }
}
