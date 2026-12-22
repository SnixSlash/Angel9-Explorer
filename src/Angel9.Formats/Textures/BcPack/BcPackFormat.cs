// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/format.rs, MIT OR Apache-2.0, used under MIT). See THIRD-PARTY-NOTICES.md.

using System.Reflection;
using System.Text.Json;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>A BCPack mode, one per BCn family (BC2 has none).</summary>
public enum BcPackMode
{
    Bc1,
    Bc3,
    Bc4,
    Bc5,
    Bc6H,
    Bc7,
}

/// <summary>Where a block's reference points.</summary>
internal enum ReferenceKind
{
    /// <summary>Reference 0: the zero state.</summary>
    Zero,

    /// <summary>An earlier block of this chunk.</summary>
    Block,

    /// <summary>One of the mode's 255 dictionary entries, standing for blocks before the chunk.</summary>
    Dictionary,
}

/// <summary>
/// What the BCPack modes share. Every lane emits one symbol per 8 unpacked bytes, so a 16-byte
/// block has two symbols per lane (E and O) and an 8-byte block one. A block record starts with
/// two references: the index reference x (lane 1) and the endpoint reference x + unzigzag(lane 0),
/// both distances back in stream order.
/// </summary>
internal static class BcPackFormat
{
    /// <summary>Entries of a mode's dictionary.</summary>
    public const int DictionaryEntries = 255;

    public static ReadOnlySpan<byte> Bc1Bits => [7, 7, 4, 5, 4, 4, 5, 4, 7, 7, 7, 7];

    public static ReadOnlySpan<byte> Bc3Bits => [3, 3, 7, 5, 5, 5, 5, 4, 5, 4, 7, 7];

    public static ReadOnlySpan<byte> Bc4Bits => [7, 7, 7, 7, 5, 5, 5, 5, 5, 5, 5, 5];

    public static ReadOnlySpan<byte> Bc5Bits => [3, 3, 7, 7, 5, 5, 5, 5, 5, 5, 5, 5];

    public static ReadOnlySpan<byte> Bc6HBits => [3, 3, 7, 7, 7, 4, 4, 4, 5, 5, 5, 7, 7, 7, 7, 4];

    public static ReadOnlySpan<byte> Bc7Bits => [3, 3, 7, 7, 7, 7, 7, 6, 6, 4, 5, 7, 7, 7, 7, 4];

    /// <summary>The mode of a pool chunk codec (bits 26–29 of its RDS5 entry): 1, 3, 4, 5, 6, 7.</summary>
    public static BcPackMode? FromPoolCodec(int codec) => codec switch
    {
        1 => BcPackMode.Bc1,
        3 => BcPackMode.Bc3,
        4 => BcPackMode.Bc4,
        5 => BcPackMode.Bc5,
        6 => BcPackMode.Bc6H,
        7 => BcPackMode.Bc7,
        _ => null,
    };

    public static int BlockBytes(BcPackMode mode) => mode is BcPackMode.Bc1 or BcPackMode.Bc4 ? 8 : 16;

    public static int SymbolsPerBlock(BcPackMode mode) => BlockBytes(mode) / 8;

    /// <summary>The Verilog alphabet_bits (symbol width - 1) of the mode's 12 or 16 lanes.</summary>
    public static ReadOnlySpan<byte> AlphabetBits(BcPackMode mode) => mode switch
    {
        BcPackMode.Bc1 => Bc1Bits,
        BcPackMode.Bc3 => Bc3Bits,
        BcPackMode.Bc4 => Bc4Bits,
        BcPackMode.Bc5 => Bc5Bits,
        BcPackMode.Bc6H => Bc6HBits,
        _ => Bc7Bits,
    };

    /// <summary>Two 4-bit symbols as one byte: even on bits 0, 2, 4, 6 and odd on bits 1, 3, 5, 7.</summary>
    public static byte Interleave(ushort even, ushort odd)
    {
        int value = 0;
        for (int k = 0; k < 4; k++)
        {
            value |= ((even >> k) & 1) << (2 * k);
            value |= ((odd >> k) & 1) << ((2 * k) + 1);
        }

        return (byte)value;
    }

    public static (ushort Even, ushort Odd) Deinterleave(byte b)
    {
        int even = 0, odd = 0;
        for (int k = 0; k < 4; k++)
        {
            even |= ((b >> (2 * k)) & 1) << k;
            odd |= ((b >> ((2 * k) + 1)) & 1) << k;
        }

        return ((ushort)even, (ushort)odd);
    }

    /// <summary>Zigzag code to value: 0, 1, 2, 3, 4 become 0, -1, +1, -2, +2.</summary>
    public static int Unzigzag(ushort v) => (v & 1) != 0 ? -((v + 1) >> 1) : v >> 1;

    public static ushort Zigzag(int v) => (ushort)(v < 0 ? (-2 * v) - 1 : 2 * v);

    /// <summary>A zigzag residual as an unsigned value modulo 2^bits.</summary>
    public static byte Residual(ushort v, int bits) => (byte)(Unzigzag(v) & ((1 << bits) - 1));

    /// <summary>The zigzag code of the residual taking <paramref name="from"/> to <paramref name="to"/> modulo 2^bits, nearest zero.</summary>
    public static ushort ResidualCode(byte from, byte to, int bits)
    {
        int m = 1 << bits;
        int d = ((to - from) % m + m) % m;
        if (d >= m / 2)
        {
            d -= m;
        }

        return Zigzag(d);
    }

    /// <summary>The record's (endpoint, index) references from lane values d (lane 0) and x (lane 1).</summary>
    public static (int Endpoint, int Index) References(byte d, byte x) => ((x + Unzigzag(d)) & 0xFF, x);

    /// <summary>Lane-0 and lane-1 values that encode the references (<paramref name="endpoint"/>, <paramref name="index"/>).</summary>
    public static (byte D, byte X) ReferenceCodes(int endpoint, int index) => ((byte)ResidualCode((byte)index, (byte)endpoint, 8), (byte)index);

    /// <summary>Where reference <paramref name="r"/> (0..255) of block <paramref name="i"/> points.</summary>
    public static (ReferenceKind Kind, int Value) Source(int i, int r) =>
        r == 0 ? (ReferenceKind.Zero, 0) : r <= i ? (ReferenceKind.Block, i - r) : (ReferenceKind.Dictionary, r - i - 1);

    /// <summary>One of the constant tables shipped with bcpack-rs, embedded in this assembly.</summary>
    public static JsonDocument LoadTable(string name)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Angel9.BcPack.{name}.json")
            ?? throw new InvalidOperationException($"The BCPack table {name} is not embedded.");
        return JsonDocument.Parse(stream);
    }
}
