// Partition tables taken from OpenRPF9 (https://github.com/shrewbrewsh/OpenRPF9), MIT licence,
// Copyright (c) 2026 ShrewBrew. See THIRD-PARTY-NOTICES.md. They are the standard BC7 tables.

namespace Angel9.Formats.Textures;

/// <summary>
/// Which subset each texel of a BC6H or BC7 block belongs to. Each string lists the 16
/// texels in row order: a digit is the subset; a letter marks the anchor texel of subset
/// A = 0, B = 1, C = 2, whose index is stored with one bit less.
/// </summary>
internal static class Bc7Partitions
{
    private static readonly string[] TwoSubsets =
    [
        "A01100110011001B",
        "A00100010001000B",
        "A11101110111011B",
        "A00100110011011B",
        "A00000010001001B",
        "A01101110111111B",
        "A00100110111111B",
        "A00000010011011B",
        "A00000000001001B",
        "A01101111111111B",
        "A00000010111111B",
        "A00000000001011B",
        "A00101111111111B",
        "A00000001111111B",
        "A00011111111111B",
        "A00000000000111B",
        "A00010001110111B",
        "A1B1000100000000",
        "A0000000B0001110",
        "A1B1001100010000",
        "A0B1000100000000",
        "A0001000B1001110",
        "A0000000B0001100",
        "A11100110011000B",
        "A0B1000100010000",
        "A0001000B0001100",
        "A1B0011001100110",
        "A0B1011001101100",
        "A0010111B1101000",
        "A0001111B1110000",
        "A1B1000110001110",
        "A0B1100110011100",
        "A10101010101010B",
        "A00011110000111B",
        "A10110B001011010",
        "A0110011B1001100",
        "A0B1110000111100",
        "A1010101B0101010",
        "A11010010110100B",
        "A10110101010010B",
        "A1B1001111001110",
        "A0010011B1001000",
        "A0B1001001001100",
        "A0B1101111011100",
        "A1B0100110010110",
        "A01111001100001B",
        "A11001101001100B",
        "A00001B001100000",
        "A10011B001000000",
        "A0B0011100100000",
        "A00000B001110010",
        "A0000100B1100100",
        "A11011001001001B",
        "A01101101100100B",
        "A1B0001110011100",
        "A0B1100111000110",
        "A11011001100100B",
        "A11000110011100B",
        "A11111101000000B",
        "A00110001110011B",
        "A00011110011001B",
        "A0B1001111110000",
        "A0B0001011101110",
        "A10001000111011B",
    ];
    private static readonly string[] ThreeSubsets =
    [
        "A01B00110221222C",
        "A00B0011C2112221",
        "A0002001C211221B",
        "A22C00220011011B",
        "A0000000B122112C",
        "A01B00110022002C",
        "A02C00221111111B",
        "A0110011C211221B",
        "A0000000B111222C",
        "A0001111B111222C",
        "A00011B12222222C",
        "A01200B20012001C",
        "A11201B20112011C",
        "A1220B220122012C",
        "A01B01121122122C",
        "A01B2001C2002220",
        "A00B00110112112C",
        "A11B0011C0012200",
        "A0001122B122112C",
        "A02C00220022111B",
        "A11B01110222022C",
        "A00B0001C2212221",
        "A00000B10122012C",
        "A0001100C2B02210",
        "A12C0B2200110000",
        "A0120012B122222C",
        "A11012C1B2210110",
        "A00001B012C11221",
        "A0221102B102002C",
        "A1100B102002222C",
        "A011012201C2001B",
        "A0002000C211222B",
        "A0000002B122122C",
        "A22C00220012001B",
        "A01B00120022022C",
        "A1200B2001C00120",
        "A00011B122C20000",
        "A1201201C0B20120",
        "A1202012BC010120",
        "A011220011C2001B",
        "A01111C22200001B",
        "A10B01012222222C",
        "A0000000C121212B",
        "A0221B220022112C",
        "A02C00110022001B",
        "A22012C10220122B",
        "A10122C22222010B",
        "A0002121C121212B",
        "A10B01010101222C",
        "A22C01110222011B",
        "A0021B120002111C",
        "A0002B122112211C",
        "A2220B110111022C",
        "A0021112B112000C",
        "A1100B100110222C",
        "A000000021B2211C",
        "A1100B102222222C",
        "A022001100B1002C",
        "A0221122B122002C",
        "A000000000002B1C",
        "A00C00010002000B",
        "A22212220222B22C",
        "A10B22222222222C",
        "A11B2011C2012220",
    ];

    /// <summary>
    /// The subset of texel <paramref name="texel"/> (0–15, row order), with 0x80 set when it
    /// is an anchor. BC6H uses the first 32 two-subset partitions.
    /// </summary>
    public static int Subset(int subsets, int partition, int texel)
    {
        if (subsets == 1)
        {
            return texel == 0 ? 0x80 : 0;
        }

        char c = (subsets == 2 ? TwoSubsets : ThreeSubsets)[partition][texel];
        return c >= 'A' ? 0x80 | (c - 'A') : c - '0';
    }
}
