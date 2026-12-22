using System.Text;
using Angel9.Core;

namespace Angel9.Tests;

public class FileSignatureTests
{
    [Theory]
    [InlineData("9FPR....", FileKind.Archive)]
    [InlineData("ADAT....", FileKind.Audio)]
    [InlineData("TADA....", FileKind.Audio)]
    [InlineData("RDS5....", FileKind.TexturePool)]
    [InlineData("PSIN....", FileKind.Psin)]
    [InlineData("RBF0....", FileKind.Rbf)]
    [InlineData("<?xml version=\"1.0\"?>", FileKind.Xml)]
    [InlineData("KB2j....", FileKind.Video)]
    [InlineData("KB2", FileKind.Unknown)]
    [InlineData("KB2J....", FileKind.Unknown)]
    [InlineData("hello", FileKind.Unknown)]
    [InlineData("", FileKind.Unknown)]
    public void Detects_by_magic(string head, FileKind expected)
    {
        Assert.Equal(expected, FileSignature.Detect(Encoding.ASCII.GetBytes(head)));
    }

    [Theory]
    [InlineData(0x78, 0x01, true)]
    [InlineData(0x78, 0x5E, true)]
    [InlineData(0x78, 0x9C, true)]
    [InlineData(0x78, 0xDA, true)]
    [InlineData(0x78, 0x20, false)] // valid check bits, but asks for a preset dictionary
    [InlineData(0x78, 0x9D, false)]
    [InlineData(0x58, 0x85, false)] // valid zlib, but not a 32 KiB window
    public void Recognises_zlib_headers(byte first, byte second, bool expected)
    {
        byte[] head = [first, second, 0, 0];

        Assert.Equal(expected, FileSignature.IsZlibHeader(head));
        Assert.Equal(expected ? FileKind.ZlibStream : FileKind.Unknown, FileSignature.Detect(head));
    }

    [Fact]
    public void Single_byte_is_not_a_zlib_header()
    {
        Assert.False(FileSignature.IsZlibHeader([0x78]));
    }
}
