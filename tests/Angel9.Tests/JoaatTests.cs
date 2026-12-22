using System.Text;
using Angel9.Core.Hashing;

namespace Angel9.Tests;

public class JoaatTests
{
    // Published reference vectors for Jenkins one-at-a-time.
    [Theory]
    [InlineData("", 0x00000000u)]
    [InlineData("a", 0xCA2E9442u)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0x519E91F5u)]
    public void Hash_matches_reference_vectors(string text, uint expected)
    {
        Assert.Equal(expected, Joaat.Hash(Encoding.ASCII.GetBytes(text)));
    }

    [Fact]
    public void HashName_folds_ascii_case()
    {
        Assert.Equal(Joaat.Hash("adder"u8), Joaat.HashName("adder"));
        Assert.Equal(Joaat.Hash("adder"u8), Joaat.HashName("ADDER"));
        Assert.NotEqual(Joaat.Hash("adder"u8), Joaat.Hash("ADDER"u8));
    }

    [Fact]
    public void HashName_hashes_non_ascii_as_utf8()
    {
        Assert.Equal(Joaat.Hash(Encoding.UTF8.GetBytes("über")), Joaat.HashName("über"));
    }

    [Fact]
    public void Seed_changes_the_result()
    {
        Assert.NotEqual(Joaat.Hash("adder"u8), Joaat.Hash("adder"u8, seed: 0x3FAC7125));
    }
}
