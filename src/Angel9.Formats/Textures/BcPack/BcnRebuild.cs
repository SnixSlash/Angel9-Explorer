// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/bcn.rs, MIT OR Apache-2.0, used under MIT). The tables are bcpack-rs's
// data/bc3.json, bc4.json and bc5.json. See THIRD-PARTY-NOTICES.md.

using System.Buffers.Binary;
using System.Text.Json;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>
/// The state widths of BC3, BC4 or BC5. Endpoints: BC4 e0 e1; BC5 red e0 e1, green e0 e1; BC3
/// alpha e0 e1 then R0 G0 B0 R1 G1 B1. Indices are positions on the endpoint line: 3-bit alpha
/// positions first, then 2-bit colour positions (BC3 only).
/// </summary>
internal sealed record BcnLayout(BcPackMode Mode, byte[] EndpointBits, int AlphaIndices, int ColourIndices)
{
    public static BcnLayout Bc3 { get; } = new(BcPackMode.Bc3, [8, 8, 5, 6, 5, 5, 6, 5], 16, 16);

    public static BcnLayout Bc4 { get; } = new(BcPackMode.Bc4, [8, 8], 16, 0);

    public static BcnLayout Bc5 { get; } = new(BcPackMode.Bc5, [8, 8, 8, 8], 32, 0);

    public int Endpoints => EndpointBits.Length;

    public int Indices => AlphaIndices + ColourIndices;
}

/// <summary>The constant tables of BC3, BC4 or BC5: pair ranks, BC3 quadrant ranks, and the 255-entry dictionary.</summary>
internal sealed class BcnTables
{
    private static readonly Lazy<BcnTables> Bc3Tables = new(() => Load(BcnLayout.Bc3, "bc3"));
    private static readonly Lazy<BcnTables> Bc4Tables = new(() => Load(BcnLayout.Bc4, "bc4"));
    private static readonly Lazy<BcnTables> Bc5Tables = new(() => Load(BcnLayout.Bc5, "bc5"));

    private BcnTables(BcnLayout layout)
    {
        Layout = layout;
        uint allEndpoints = (1u << layout.Endpoints) - 1;
        uint allIndices = (uint)((1UL << layout.Indices) - 1);
        Array.Fill(UnknownEndpoints, (byte)allEndpoints);
        Array.Fill(UnknownIndices, allIndices);
    }

    public BcnLayout Layout { get; }

    /// <summary>3-bit index symbol (6 bits) to the position residuals of its two pixels: [symbol * 2 + k].</summary>
    public byte[] Pairs { get; } = new byte[64 * 2];

    public bool[] PairKnown { get; } = new bool[64];

    /// <summary>BC3 colour symbol (8 bits) to the position residuals of a 2x2 quadrant TL TR BL BR: [symbol * 4 + k].</summary>
    public byte[] Quads { get; } = new byte[256 * 4];

    public bool[] QuadKnown { get; } = new bool[256];

    /// <summary>Dictionary endpoints [entry * 8 + k] and indices [entry * 32 + p].</summary>
    public byte[] DictionaryEndpoints { get; } = new byte[BcPackFormat.DictionaryEntries * 8];

    public byte[] DictionaryIndices { get; } = new byte[BcPackFormat.DictionaryEntries * 32];

    /// <summary>Which dictionary values are not determined (bit per endpoint field / index).</summary>
    public byte[] UnknownEndpoints { get; } = new byte[BcPackFormat.DictionaryEntries];

    public uint[] UnknownIndices { get; } = new uint[BcPackFormat.DictionaryEntries];

    /// <summary>Tables with every value unknown, for tests.</summary>
    public static BcnTables Empty(BcnLayout layout) => new(layout);

    public static BcnTables For(BcPackMode mode) => mode switch
    {
        BcPackMode.Bc3 => Bc3Tables.Value,
        BcPackMode.Bc4 => Bc4Tables.Value,
        BcPackMode.Bc5 => Bc5Tables.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    private static BcnTables Load(BcnLayout layout, string name)
    {
        using JsonDocument json = BcPackFormat.LoadTable(name);
        JsonElement root = json.RootElement;
        var tables = new BcnTables(layout);
        int s = 0;
        foreach (JsonElement pair in root.GetProperty("pairs").EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Null)
            {
                tables.Pairs[s * 2] = pair[0].GetByte();
                tables.Pairs[(s * 2) + 1] = pair[1].GetByte();
                tables.PairKnown[s] = true;
            }

            s++;
        }

        if (layout.ColourIndices > 0)
        {
            s = 0;
            foreach (JsonElement quad in root.GetProperty("quads").EnumerateArray())
            {
                if (quad.ValueKind != JsonValueKind.Null)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        tables.Quads[(s * 4) + k] = quad[k].GetByte();
                    }

                    tables.QuadKnown[s] = true;
                }

                s++;
            }
        }

        int entry = 0;
        foreach (JsonElement e in root.GetProperty("dictionary").EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Null)
            {
                int j = 0;
                foreach (JsonElement value in e.GetProperty("ep").EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Null)
                    {
                        tables.DictionaryEndpoints[(entry * 8) + j] = value.GetByte();
                        tables.UnknownEndpoints[entry] &= (byte)~(1 << j);
                    }

                    j++;
                }

                int p = 0;
                foreach (JsonElement value in e.GetProperty("ix").EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Null)
                    {
                        tables.DictionaryIndices[(entry * 32) + p] = value.GetByte();
                        tables.UnknownIndices[entry] &= ~(1u << p);
                    }

                    p++;
                }
            }

            entry++;
        }

        return tables;
    }
}

/// <summary>
/// BC3, BC4 and BC5: a block's state (endpoints and index positions) is a reference state plus
/// the lanes' residuals, element by element, modulo each element's width. The endpoint reference
/// gives the endpoints, the index reference the positions; both are zero, an earlier block or a
/// dictionary entry. Alpha endpoints are held 128 below their stored value.
/// </summary>
internal static class BcnRebuild
{
    /// <summary>Position on the alpha line to BC4 3-bit code, and back.</summary>
    public static ReadOnlySpan<byte> AlphaCode => [0, 2, 3, 4, 5, 6, 7, 1];

    public static ReadOnlySpan<byte> AlphaPosition => [0, 7, 1, 2, 3, 4, 5, 6];

    /// <summary>Position on the colour line to BC1 2-bit code, and back.</summary>
    public static ReadOnlySpan<byte> ColourCode => [0, 2, 3, 1];

    public static ReadOnlySpan<byte> ColourPosition => [0, 3, 1, 2];

    /// <summary>The decoded lanes as blocks; also how many depend on an undetermined table value.</summary>
    public static (byte[] Blocks, int Unfitted) Assemble(LaneOutput lanes, BcnTables tables)
    {
        BcnLayout layout = tables.Layout;
        int per = BcPackFormat.SymbolsPerBlock(layout.Mode);
        int size = BcPackFormat.BlockBytes(layout.Mode);
        int n = lanes.Target / per;
        int endpoints = layout.Endpoints, indices = layout.Indices;
        var output = new byte[n * size];
        var historyEndpoints = new byte[256 * 8];
        var historyIndices = new byte[256 * 32];
        var historyUnknownEndpoints = new byte[256];
        var historyUnknownIndices = new uint[256];
        Span<byte> ep = stackalloc byte[8];
        Span<byte> ix = stackalloc byte[32];
        int unfitted = 0;
        for (int i = 0; i < n; i++)
        {
            ep.Clear();
            ix.Clear();
            uint unknownIndices = 0;
            (int er, int xr) = Record(layout, lanes, i, tables, ep, ix, ref unknownIndices);
            (ReferenceKind ek, int ev) = BcPackFormat.Source(i, er);
            (ReferenceKind xk, int xv) = BcPackFormat.Source(i, xr);

            ReadOnlySpan<byte> referenceEndpoints = ReadOnlySpan<byte>.Empty;
            byte endpointUnknown = 0;
            if (ek == ReferenceKind.Block)
            {
                referenceEndpoints = historyEndpoints.AsSpan((ev & 255) * 8, 8);
                endpointUnknown = historyUnknownEndpoints[ev & 255];
            }
            else if (ek == ReferenceKind.Dictionary)
            {
                referenceEndpoints = tables.DictionaryEndpoints.AsSpan(ev * 8, 8);
                endpointUnknown = tables.UnknownEndpoints[ev];
            }

            for (int k = 0; k < endpoints; k++)
            {
                int mask = (1 << layout.EndpointBits[k]) - 1;
                int reference = referenceEndpoints.IsEmpty ? 0 : referenceEndpoints[k];
                ep[k] = (byte)((ep[k] + reference) & mask);
            }

            ReadOnlySpan<byte> referenceIndices = ReadOnlySpan<byte>.Empty;
            uint indexUnknown = 0;
            if (xk == ReferenceKind.Block)
            {
                referenceIndices = historyIndices.AsSpan((xv & 255) * 32, 32);
                indexUnknown = historyUnknownIndices[xv & 255];
            }
            else if (xk == ReferenceKind.Dictionary)
            {
                referenceIndices = tables.DictionaryIndices.AsSpan(xv * 32, 32);
                indexUnknown = tables.UnknownIndices[xv];
            }

            for (int p = 0; p < indices; p++)
            {
                int mask = p < layout.AlphaIndices ? 7 : 3;
                int reference = referenceIndices.IsEmpty ? 0 : referenceIndices[p];
                ix[p] = (byte)((ix[p] + reference) & mask);
            }

            byte unknownEndpoints = endpointUnknown;
            unknownIndices |= indexUnknown;
            unfitted += unknownEndpoints != 0 || unknownIndices != 0 ? 1 : 0;
            Pack(layout, ep, ix, output.AsSpan(i * size, size));
            ep.CopyTo(historyEndpoints.AsSpan((i & 255) * 8, 8));
            ix.CopyTo(historyIndices.AsSpan((i & 255) * 32, 32));
            historyUnknownEndpoints[i & 255] = unknownEndpoints;
            historyUnknownIndices[i & 255] = unknownIndices;
        }

        return (output, unfitted);
    }

    /// <summary>The lane symbols of block <paramref name="i"/>: its two references, and its residual state in <paramref name="ep"/> and <paramref name="ix"/>.</summary>
    private static (int Endpoint, int Index) Record(BcnLayout layout, LaneOutput lanes, int i, BcnTables tables, Span<byte> ep, Span<byte> ix, ref uint unknownIndices)
    {
        if (layout.Mode == BcPackMode.Bc4)
        {
            (int e, int x) = BcPackFormat.References((byte)lanes.Lane(0)[i], (byte)lanes.Lane(1)[i]);
            ep[0] = BcPackFormat.Residual(lanes.Lane(2)[i], 8);
            ep[1] = BcPackFormat.Residual(lanes.Lane(3)[i], 8);
            for (int k = 0; k < 8; k++)
            {
                Pair(tables, ix, ref unknownIndices, 0, k, lanes.Lane(4 + k)[i]);
            }

            return (e, x);
        }

        (ushort d0, ushort d1) = EvenOdd(lanes, 0, i);
        (ushort x0, ushort x1) = EvenOdd(lanes, 1, i);
        (int endpoint, int index) = BcPackFormat.References(BcPackFormat.Interleave(d0, d1), BcPackFormat.Interleave(x0, x1));
        if (layout.Mode == BcPackMode.Bc5)
        {
            for (int c = 0; c < 2; c++)
            {
                (ushort a, ushort b) = EvenOdd(lanes, 2 + c, i);
                ep[2 * c] = BcPackFormat.Residual(a, 8);
                ep[(2 * c) + 1] = BcPackFormat.Residual(b, 8);
                for (int l = 0; l < 4; l++)
                {
                    (ushort first, ushort second) = EvenOdd(lanes, 4 + (4 * c) + l, i);
                    Pair(tables, ix, ref unknownIndices, 16 * c, 2 * l, first);
                    Pair(tables, ix, ref unknownIndices, 16 * c, (2 * l) + 1, second);
                }
            }

            return (endpoint, index);
        }

        // BC3: alpha endpoints and pairs as BC5's red, colour endpoints on lanes 7-9, colour quadrants on lanes 10-11.
        (ushort alpha0, ushort alpha1) = EvenOdd(lanes, 2, i);
        ep[0] = BcPackFormat.Residual(alpha0, 8);
        ep[1] = BcPackFormat.Residual(alpha1, 8);
        for (int l = 0; l < 4; l++)
        {
            (ushort first, ushort second) = EvenOdd(lanes, 3 + l, i);
            Pair(tables, ix, ref unknownIndices, 0, 2 * l, first);
            Pair(tables, ix, ref unknownIndices, 0, (2 * l) + 1, second);
        }

        for (int c = 0; c < 3; c++)
        {
            (ushort a, ushort b) = EvenOdd(lanes, 7 + c, i);
            ep[2 + c] = BcPackFormat.Residual(a, layout.EndpointBits[2 + c]);
            ep[5 + c] = BcPackFormat.Residual(b, layout.EndpointBits[5 + c]);
        }

        (ushort tl, ushort tr) = EvenOdd(lanes, 10, i);
        (ushort bl, ushort br) = EvenOdd(lanes, 11, i);
        ReadOnlySpan<ushort> quadrants = [tl, tr, bl, br];
        for (int q = 0; q < 4; q++)
        {
            int s = quadrants[q] & 255;
            int ox = (q & 1) * 2, oy = (q >> 1) * 2;
            for (int k = 0; k < 4; k++)
            {
                int p = 16 + (4 * (oy + (k >> 1))) + ox + (k & 1);
                ix[p] = tables.Quads[(s * 4) + k];
                if (!tables.QuadKnown[s])
                {
                    unknownIndices |= 1u << p;
                }
            }
        }

        return (endpoint, index);
    }

    private static (ushort E, ushort O) EvenOdd(LaneOutput lanes, int lane, int i) => (lanes.Lane(lane)[2 * i], lanes.Lane(lane)[(2 * i) + 1]);

    private static void Pair(BcnTables tables, Span<byte> ix, ref uint unknownIndices, int start, int k, ushort symbol)
    {
        int s = symbol & 63;
        ix[start + (2 * k)] = tables.Pairs[s * 2];
        ix[start + (2 * k) + 1] = tables.Pairs[(s * 2) + 1];
        if (!tables.PairKnown[s])
        {
            unknownIndices |= 3u << (start + (2 * k));
        }
    }

    /// <summary>A state as the mode's block bytes.</summary>
    public static void Pack(BcnLayout layout, ReadOnlySpan<byte> ep, ReadOnlySpan<byte> ix, Span<byte> output)
    {
        switch (layout.Mode)
        {
            case BcPackMode.Bc4:
                PackAlpha(ep[0], ep[1], ix[..16], output);
                break;
            case BcPackMode.Bc5:
                PackAlpha(ep[0], ep[1], ix[..16], output[..8]);
                PackAlpha(ep[2], ep[3], ix[16..32], output[8..]);
                break;
            default:
                PackAlpha(ep[0], ep[1], ix[..16], output[..8]);
                PackColour(ep[2..8], ix[16..32], output[8..]);
                break;
        }
    }

    /// <summary>Block bytes back to a state (the inverse of <see cref="Pack"/>).</summary>
    public static void Unpack(BcnLayout layout, ReadOnlySpan<byte> block, Span<byte> ep, Span<byte> ix)
    {
        switch (layout.Mode)
        {
            case BcPackMode.Bc4:
                UnpackAlpha(block, ep[..2], ix[..16]);
                break;
            case BcPackMode.Bc5:
                UnpackAlpha(block[..8], ep[..2], ix[..16]);
                UnpackAlpha(block[8..], ep[2..4], ix[16..32]);
                break;
            default:
                UnpackAlpha(block[..8], ep[..2], ix[..16]);
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[8..]);
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[10..]);
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(block[12..]);
                ep[2] = (byte)(c0 >> 11);
                ep[3] = (byte)((c0 >> 5) & 63);
                ep[4] = (byte)(c0 & 31);
                ep[5] = (byte)(c1 >> 11);
                ep[6] = (byte)((c1 >> 5) & 63);
                ep[7] = (byte)(c1 & 31);
                for (int p = 0; p < 16; p++)
                {
                    ix[16 + p] = ColourPosition[(int)((word >> (2 * p)) & 3)];
                }

                break;
        }
    }

    private static void PackAlpha(byte e0, byte e1, ReadOnlySpan<byte> ix, Span<byte> output)
    {
        ulong value = (byte)(e0 ^ 0x80) | ((ulong)(byte)(e1 ^ 0x80) << 8);
        for (int p = 0; p < 16; p++)
        {
            value |= (ulong)AlphaCode[ix[p] & 7] << (16 + (3 * p));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(output, value);
    }

    private static void UnpackAlpha(ReadOnlySpan<byte> block, Span<byte> ep, Span<byte> ix)
    {
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(block);
        ep[0] = (byte)(block[0] ^ 0x80);
        ep[1] = (byte)(block[1] ^ 0x80);
        for (int p = 0; p < 16; p++)
        {
            ix[p] = AlphaPosition[(int)((value >> (16 + (3 * p))) & 7)];
        }
    }

    private static void PackColour(ReadOnlySpan<byte> ep, ReadOnlySpan<byte> ix, Span<byte> output)
    {
        ushort c0 = (ushort)((ep[0] << 11) | (ep[1] << 5) | ep[2]);
        ushort c1 = (ushort)((ep[3] << 11) | (ep[4] << 5) | ep[5]);
        uint word = 0;
        for (int p = 0; p < 16; p++)
        {
            word |= (uint)ColourCode[ix[p] & 3] << (2 * p);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(output, c0);
        BinaryPrimitives.WriteUInt16LittleEndian(output[2..], c1);
        BinaryPrimitives.WriteUInt32LittleEndian(output[4..], word);
    }
}
