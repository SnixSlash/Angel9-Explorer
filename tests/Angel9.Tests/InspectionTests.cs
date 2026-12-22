using System.Text;
using Angel9.Core.Inspection;
using Angel9.Core.IO;

namespace Angel9.Tests;

public class DataInspectorTests
{
    private static Dictionary<string, string?> Inspect(byte[] data, bool bigEndian = false) =>
        DataInspector.Inspect(data, bigEndian).ToDictionary(value => value.Type, value => value.Value);

    [Fact]
    public void Reads_every_type_little_endian()
    {
        // 0x50000040 as u32, then 1.5f.
        Dictionary<string, string?> values = Inspect([0x40, 0x00, 0x00, 0x50, 0x00, 0x00, 0xC0, 0x3F]);

        Assert.Equal("64", values["Int8"]);
        Assert.Equal("64 (0x40)", values["UInt8"]);
        Assert.Equal("64", values["Int16"]);
        Assert.Equal("64 (0x0040)", values["UInt16"]);
        Assert.Equal("1342177344", values["Int32"]);
        Assert.Equal("1342177344 (0x50000040)", values["UInt32"]);
        Assert.Equal("4593671621260083264", values["Int64"]);
        Assert.Equal("4593671621260083264 (0x3FC0000050000040)", values["UInt64"]);
        Assert.Equal("01000000", values["Binary"]);
        Assert.Equal(BitConverter.UInt32BitsToSingle(0x50000040).ToString(System.Globalization.CultureInfo.InvariantCulture), values["Float32"]);
    }

    [Fact]
    public void Reads_big_endian()
    {
        Dictionary<string, string?> values = Inspect([0x3F, 0xC0, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFE], bigEndian: true);

        Assert.Equal("1.5", values["Float32"]);
        Assert.Equal("16320", values["Int16"]);
        Assert.Equal("1069547520 (0x3FC00000)", values["UInt32"]);
        Assert.Equal("1.9375", values["Float16"]);
    }

    [Fact]
    public void Signed_values_are_negative()
    {
        Dictionary<string, string?> values = Inspect([0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);

        Assert.Equal("-2", values["Int8"]);
        Assert.Equal("-2", values["Int16"]);
        Assert.Equal("-2", values["Int32"]);
        Assert.Equal("-2", values["Int64"]);
        Assert.Equal("18446744073709551614 (0xFFFFFFFFFFFFFFFE)", values["UInt64"]);
    }

    [Fact]
    public void Doubles_and_halves()
    {
        Assert.Equal("-2.5", Inspect(BitConverter.GetBytes(-2.5))["Float64"]);
        Assert.Equal("0.333", Inspect([.. BitConverter.GetBytes((Half)0.333f), 0, 0])["Float16"]);
        Assert.Equal("NaN", Inspect(BitConverter.GetBytes(double.NaN))["Float64"]);
    }

    [Fact]
    public void Types_longer_than_the_data_have_no_value()
    {
        Dictionary<string, string?> values = Inspect([1, 2, 3]);

        Assert.Equal("1", values["Int8"]);
        Assert.Equal("513", values["Int16"]);
        Assert.Null(values["Int32"]);
        Assert.Null(values["Float32"]);
        Assert.Null(values["Int64"]);
        Assert.Null(values["Float64"]);
        Assert.All(Inspect([]).Values, Assert.Null);
    }
}

public class ByteFormatTests
{
    [Fact]
    public void Hex_is_spaced_upper_case_pairs()
    {
        Assert.Equal("4D 5A 90 00 FF", ByteFormat.ToHex([0x4D, 0x5A, 0x90, 0x00, 0xFF]));
        Assert.Equal("0A", ByteFormat.ToHex([0x0A]));
        Assert.Equal(string.Empty, ByteFormat.ToHex([]));
    }

    [Fact]
    public void Text_keeps_utf8_and_line_breaks()
    {
        byte[] data = Encoding.UTF8.GetBytes("<a>\r\n\tGrüße 名前</a>");

        Assert.Equal("<a>\r\n\tGrüße 名前</a>", ByteFormat.ToText(data));
    }

    [Fact]
    public void Text_replaces_control_characters_and_invalid_bytes()
    {
        Assert.Equal("a.b.c�d", ByteFormat.ToText([(byte)'a', 0x00, (byte)'b', 0x07, (byte)'c', 0xFF, (byte)'d']));
    }

    [Fact]
    public void Text_drops_a_utf8_byte_order_mark()
    {
        Assert.Equal("hi", ByteFormat.ToText([0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i']));
    }
}

public class TextPreviewTests
{
    private static MemoryByteSource Source(string text, Encoding? encoding = null) =>
        new((encoding ?? new UTF8Encoding(false)).GetBytes(text));

    [Fact]
    public void Short_text_is_shown_whole()
    {
        TextPreview preview = TextPreview.Load(Source("<?xml version=\"1.0\"?>\n<root/>\n"));

        Assert.True(preview.LooksLikeText);
        Assert.False(preview.IsTruncated);
        Assert.Equal("<?xml version=\"1.0\"?>\n<root/>\n", preview.Text);
        Assert.Equal("UTF-8", preview.EncodingName);
    }

    [Fact]
    public void Long_text_is_cut_at_the_limit()
    {
        string text = string.Concat(Enumerable.Repeat("<Item>vehicle</Item>\n", 10_000));

        TextPreview preview = TextPreview.Load(Source(text), maxBytes: 1000);

        Assert.True(preview.IsTruncated);
        Assert.Equal(1000, preview.ShownBytes);
        Assert.Equal(text.Length, preview.TotalBytes);
        Assert.Equal(text[..1000], preview.Text);
    }

    [Fact]
    public void A_character_split_by_the_limit_is_dropped()
    {
        // "ü" is two bytes; the limit falls between them.
        TextPreview preview = TextPreview.Load(Source("abcü" + new string('x', 100)), maxBytes: 4);

        Assert.True(preview.LooksLikeText);
        Assert.Equal("abc", preview.Text);
    }

    [Fact]
    public void Byte_order_marks_choose_the_encoding()
    {
        TextPreview utf16 = TextPreview.Load(new MemoryByteSource((byte[])[.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("<a>hé</a>")]));
        TextPreview utf16be = TextPreview.Load(new MemoryByteSource((byte[])[.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("<a/>")]));
        TextPreview utf8 = TextPreview.Load(new MemoryByteSource((byte[])[0xEF, 0xBB, 0xBF, .. "<a/>"u8]));

        Assert.Equal(("<a>hé</a>", "UTF-16 LE", true), (utf16.Text, utf16.EncodingName, utf16.LooksLikeText));
        Assert.Equal(("<a/>", "UTF-16 BE"), (utf16be.Text, utf16be.EncodingName));
        Assert.Equal(("<a/>", "UTF-8"), (utf8.Text, utf8.EncodingName));
    }

    [Fact]
    public void Binary_data_is_not_decoded_unless_forced()
    {
        var source = new MemoryByteSource(TestData.Random(5_000, seed: 3));

        TextPreview preview = TextPreview.Load(source);
        TextPreview forced = TextPreview.Load(source, force: true);

        Assert.False(preview.LooksLikeText);
        Assert.Equal(string.Empty, preview.Text);
        Assert.False(forced.LooksLikeText);
        Assert.NotEmpty(forced.Text);
        Assert.DoesNotContain('\0', forced.Text);
    }

    [Fact]
    public void Binary_data_that_starts_like_utf16_is_still_binary()
    {
        byte[] data = [0xFF, 0xFE, .. new byte[200]];

        Assert.False(TextPreview.Load(new MemoryByteSource(data)).LooksLikeText);
    }

    [Fact]
    public void Control_characters_are_shown_as_symbols()
    {
        TextPreview preview = TextPreview.Load(new MemoryByteSource((byte[])[(byte)'a', 0x00, (byte)'b', 0x7F]), force: true);

        Assert.Equal("a␀b␡", preview.Text);
    }

    [Theory]
    [InlineData("plain ascii\r\n\twith tabs", true)]
    [InlineData("grüße 名前", true)]
    [InlineData("", true)]
    public void Text_is_recognised(string text, bool expected) =>
        Assert.Equal(expected, TextPreview.IsLikelyText(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Invalid_utf8_or_nul_is_not_text()
    {
        Assert.False(TextPreview.IsLikelyText([(byte)'a', 0xC3, (byte)'b']));
        Assert.False(TextPreview.IsLikelyText([(byte)'a', 0x00, (byte)'b']));
        Assert.False(TextPreview.IsLikelyText([.. Enumerable.Repeat((byte)0x01, 10), .. Enumerable.Repeat((byte)'a', 10)]));
    }

    [Fact]
    public void A_sequence_cut_off_at_the_end_counts_as_text_only_when_cut_short()
    {
        byte[] data = [(byte)'a', (byte)'b', 0xE5, 0x90]; // first two bytes of a three-byte character

        Assert.True(TextPreview.IsLikelyText(data, cutShort: true));
        Assert.False(TextPreview.IsLikelyText(data, cutShort: false));
    }

    [Fact]
    public void Memory_is_bounded_by_the_limit_not_the_source()
    {
        var huge = new RepeatingSource((byte)'x', 50L << 30);

        TextPreview preview = TextPreview.Load(huge, maxBytes: 64 * 1024);

        Assert.Equal(64 * 1024, preview.Text.Length);
        Assert.Equal(50L << 30, preview.TotalBytes);
    }

    private sealed class RepeatingSource(byte value, long length) : IByteSource
    {
        public long Length => length;

        public int Read(long offset, Span<byte> destination)
        {
            int count = (int)Math.Clamp(length - offset, 0, destination.Length);
            destination[..count].Fill(value);
            return count;
        }
    }
}
