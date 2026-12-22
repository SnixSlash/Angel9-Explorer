using Angel9.Core.Archives;

namespace Angel9.Tests;

public class Rpf9HeaderTests
{
    [Fact]
    public void Reads_magic_and_data_offset()
    {
        byte[] data = [.. "9FPR"u8, 0x00, 0x7A, 0x04, 0x00, 0xFF, 0xFF];

        Assert.True(Rpf9Header.TryRead(data, out Rpf9Header header));
        Assert.Equal(0x00047A00u, header.DataOffset);
    }

    [Fact]
    public void Rejects_other_magics()
    {
        byte[] rpf7 = [.. "7FPR"u8, 0, 0, 0, 0];
        byte[] reversed = [.. "RPF9"u8, 0, 0, 0, 0];

        Assert.False(Rpf9Header.TryRead(rpf7, out _));
        Assert.False(Rpf9Header.TryRead(reversed, out _));
    }

    [Fact]
    public void Rejects_truncated_header()
    {
        byte[] data = [.. "9FPR"u8, 0x00, 0x7A];

        Assert.True(Rpf9Header.HasMagic(data));
        Assert.False(Rpf9Header.TryRead(data, out _));
    }
}
