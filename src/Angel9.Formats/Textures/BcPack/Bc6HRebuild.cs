// BCPack BC6H block rebuild, written for Angel9 from a description of the format (facts only):
// the lane map, predictor states and packing rules that SixNG and rage-texture (both GPL) and
// bcpack-gpu-sdk (MIT/Apache) implement alike, as summarised in docs/format-notes.md. No code or
// tables were taken from them. The entropy layer is the bcpack-rs port in Rans.cs.

using System.Buffers.Binary;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>
/// The encoder's initial history for BC6H: what a reference past the start of a chunk stands
/// for. Slots 1–255 are reachable (slot 255 is the block just before the chunk). Each slot holds
/// an endpoint state (12 values, MSB-aligned) and an index state (16 values, MSB-aligned in 4 bits),
/// referenced independently. No exact values are public; a slot not known reads as the zero state,
/// and the blocks that depend on it are counted as unfitted.
/// </summary>
internal sealed class Bc6HPresets
{
    public const int Slots = 256;

    public static Bc6HPresets Unknown { get; } = new();

    /// <summary>[slot * 12 + endpoint * 3 + channel], endpoints w, x, y, z.</summary>
    public ushort[] Endpoints { get; } = new ushort[Slots * 12];

    public bool[] EndpointsKnown { get; } = new bool[Slots];

    /// <summary>[slot * 16 + pixel].</summary>
    public byte[] Indices { get; } = new byte[Slots * 16];

    public bool[] IndicesKnown { get; } = new bool[Slots];
}

/// <summary>What BC6H chunks used, for checking the rebuild on real data.</summary>
internal sealed class Bc6HDiagnostics
{
    public long Blocks { get; set; }

    /// <summary>Blocks whose endpoints, or indices, depend on no unknown preset.</summary>
    public long EndpointsExact { get; set; }

    public long IndicesExact { get; set; }

    public long InvalidModes { get; set; }

    public long[] Modes { get; } = new long[14];

    /// <summary>References past the chunk start, by preset slot.</summary>
    public long[] EndpointPresetUses { get; } = new long[256];

    public long[] IndexPresetUses { get; } = new long[256];

    /// <summary>Anchor indices read from exactly known predictions, and how many had the top bit set (valid streams never do).</summary>
    public long AnchorReads { get; set; }

    public long AnchorTopBitsSet { get; set; }

    internal void Count(int mode, int partition, ReadOnlySpan<int> indices, bool indicesOff)
    {
        Modes[mode]++;
        if (indicesOff)
        {
            return;
        }

        bool twoRegions = mode < 10;
        int top = 1 << (twoRegions ? 2 : 3);
        for (int pixel = 0; pixel < 16; pixel++)
        {
            if ((Bc7Partitions.Subset(twoRegions ? 2 : 1, partition, pixel) & 0x80) != 0)
            {
                AnchorReads++;
                AnchorTopBitsSet += (indices[pixel] & top) != 0 ? 1 : 0;
            }
        }
    }
}

/// <summary>
/// Rebuilds BC6H blocks from BCPack lanes. Each lane gives two symbols (E, O) per block:
/// <list type="bullet">
/// <item>0, 1: the endpoint and index references, as in every 16-byte mode;</item>
/// <item>2–4: residuals of the first endpoint (w) in R, G, B (E and O interleaved into 16 bits, zigzag);</item>
/// <item>5–7: residuals of the second endpoint (x), interleaved into 10 bits;</item>
/// <item>8–10: residuals of y (E) and z (O), one symbol each;</item>
/// <item>11–14: index rows 0–3, two 4-bit zigzag deltas per symbol, columns 0–1 in E and 2–3 in O;</item>
/// <item>15: the BC6H mode 0–13 (E) and the partition (O), not predicted.</item>
/// </list>
/// A block's fields are its predictor's fields plus the residuals, modulo the field width.
/// States are kept MSB-aligned in 16 bits (endpoints) or 4 bits (indices), so a block can take
/// its prediction from a block of any mode.
/// </summary>
internal static class Bc6HRebuild
{
    private const int BlockBytes = 16;
    private const ushort HalfRange = 0x8000;
    private const byte HalfIndex = 8;

    /// <param name="diagnostics">Counts what the chunk used, if given.</param>
    public static (byte[] Blocks, int Unfitted) Assemble(LaneOutput lanes, Bc6HPresets presets, Bc6HDiagnostics? diagnostics = null)
    {
        int blocks = lanes.Target / 2;
        byte[] output = new byte[blocks * BlockBytes];

        // The last 256 blocks' states: a reference reaches at most 255 back.
        ushort[] endpointRing = new ushort[256 * 12];
        byte[] indexRing = new byte[256 * 16];
        bool[] endpointUnfit = new bool[256];
        bool[] indexUnfit = new bool[256];

        Span<ushort> predicted = stackalloc ushort[12];
        Span<byte> predictedIndices = stackalloc byte[16];
        Span<ushort> state = stackalloc ushort[12];
        Span<byte> indexState = stackalloc byte[16];
        Span<int> fields = stackalloc int[12];
        Span<int> indices = stackalloc int[16];
        int unfitted = 0;

        for (int i = 0; i < blocks; i++)
        {
            int indexReference = Interleave(Symbol(lanes, 1, i, 0), Symbol(lanes, 1, i, 1), 4);
            int endpointReference = (indexReference + BcPackFormat.Unzigzag((ushort)Interleave(Symbol(lanes, 0, i, 0), Symbol(lanes, 0, i, 1), 4))) & 255;
            bool endpointsOff = Predict(endpointReference, i, endpointRing, endpointUnfit, presets.Endpoints, presets.EndpointsKnown, 12, HalfRange, predicted);
            bool indicesOff = Predict(indexReference, i, indexRing, indexUnfit, presets.Indices, presets.IndicesKnown, 16, HalfIndex, predictedIndices);

            int mode = Symbol(lanes, 15, i, 0);
            int partition = Symbol(lanes, 15, i, 1) & 31;
            Span<byte> block = output.AsSpan(i * BlockBytes, BlockBytes);
            predicted.CopyTo(state);
            predictedIndices.CopyTo(indexState);
            if (mode > 13)
            {
                // Not a BC6H mode: an empty block, and the predictions carry on unchanged.
                endpointsOff = indicesOff = true;
            }
            else
            {
                RebuildEndpoints(lanes, i, mode, predicted, state, fields);
                RebuildIndices(lanes, i, mode < 10 ? 3 : 4, predictedIndices, indexState, indices);
                Pack(block, mode, partition, fields, indices);
                diagnostics?.Count(mode, partition, indices, indicesOff);
            }

            if (diagnostics is not null)
            {
                diagnostics.Blocks++;
                diagnostics.EndpointsExact += endpointsOff ? 0 : 1;
                diagnostics.IndicesExact += indicesOff ? 0 : 1;
                diagnostics.InvalidModes += mode > 13 ? 1 : 0;
                if (endpointReference > i)
                {
                    diagnostics.EndpointPresetUses[(i - endpointReference) & 255]++;
                }

                if (indexReference > i)
                {
                    diagnostics.IndexPresetUses[(i - indexReference) & 255]++;
                }
            }

            int slot = i & 255;
            state.CopyTo(endpointRing.AsSpan(slot * 12, 12));
            indexState.CopyTo(indexRing.AsSpan(slot * 16, 16));
            endpointUnfit[slot] = endpointsOff;
            indexUnfit[slot] = indicesOff;
            if (endpointsOff || indicesOff)
            {
                unfitted++;
            }
        }

        return (output, unfitted);
    }

    /// <summary>
    /// Fills <paramref name="target"/> with what reference <paramref name="distance"/> of block
    /// <paramref name="i"/> stands for, and returns true if that is not known exactly.
    /// </summary>
    private static bool Predict<T>(int distance, int i, T[] ring, bool[] ringUnfit, T[] presets, bool[] presetsKnown, int size, T zero, Span<T> target)
    {
        if (distance == 0)
        {
            target.Fill(zero);
            return false;
        }

        if (distance <= i)
        {
            int at = (i - distance) & 255;
            ring.AsSpan(at * size, size).CopyTo(target);
            return ringUnfit[at];
        }

        int slot = (i - distance) & 255; // 1..255: slot 255 stands for the block just before the chunk
        if (!presetsKnown[slot])
        {
            target.Fill(zero);
            return true;
        }

        presets.AsSpan(slot * size, size).CopyTo(target);
        return false;
    }

    private static void RebuildEndpoints(LaneOutput lanes, int i, int mode, ReadOnlySpan<ushort> predicted, Span<ushort> state, Span<int> fields)
    {
        bool twoRegions = mode < 10;
        bool transformed = mode is not (9 or 10);
        int w = Bc6HDecoder.EndpointBitsOf(mode);
        fields.Clear();
        for (int endpoint = 0; endpoint < (twoRegions ? 4 : 2); endpoint++)
        {
            for (int c = 0; c < 3; c++)
            {
                int width = endpoint == 0 ? w : Bc6HDecoder.DeltaBitsOf(mode, c);
                int residual = endpoint switch
                {
                    0 => BcPackFormat.Unzigzag((ushort)Interleave(Symbol(lanes, 2 + c, i, 0), Symbol(lanes, 2 + c, i, 1), 8)),
                    1 => BcPackFormat.Unzigzag((ushort)Interleave(Symbol(lanes, 5 + c, i, 0), Symbol(lanes, 5 + c, i, 1), 5)),
                    _ => BcPackFormat.Unzigzag(Symbol(lanes, 8 + c, i, endpoint - 2)),
                };
                int field = (endpoint * 3) + c;
                int value = ((predicted[field] >> (16 - width)) + residual) & ((1 << width) - 1);
                state[field] = (ushort)(value << (16 - width));
                fields[field] = value;
            }
        }

        if (!twoRegions)
        {
            // What a one-region block hands on for y and z, should a two-region block refer to it:
            // z is x; y is w, or in a transformed mode w's low delta-width bits with the top one flipped.
            for (int c = 0; c < 3; c++)
            {
                int delta = Bc6HDecoder.DeltaBitsOf(mode, c);
                state[6 + c] = transformed ? (ushort)(((fields[c] << (16 - delta)) & 0xFFFF) ^ HalfRange) : state[c];
                state[9 + c] = state[3 + c];
            }
        }
    }

    private static void RebuildIndices(LaneOutput lanes, int i, int bits, ReadOnlySpan<byte> predicted, Span<byte> state, Span<int> indices)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int half = 0; half < 2; half++)
            {
                ushort symbol = Symbol(lanes, 11 + row, i, half);
                (ushort even, ushort odd) = BcPackFormat.Deinterleave((byte)symbol);

                // The left pixel of each pair takes the odd bits, except in the last row.
                (ushort left, ushort right) = row < 3 ? (odd, even) : (even, odd);
                int pixel = (row * 4) + (half * 2);
                Index(pixel, left, bits, predicted, state, indices);
                Index(pixel + 1, right, bits, predicted, state, indices);
            }
        }

        static void Index(int pixel, ushort delta, int bits, ReadOnlySpan<byte> predicted, Span<byte> state, Span<int> indices)
        {
            int value = ((predicted[pixel] >> (4 - bits)) + BcPackFormat.Unzigzag(delta)) & ((1 << bits) - 1);
            state[pixel] = (byte)(value << (4 - bits));
            indices[pixel] = value;
        }
    }

    /// <summary>Writes a standard BC6H block. Anchor indices lose their top bit, which valid streams keep at 0.</summary>
    private static void Pack(Span<byte> block, int mode, int partition, ReadOnlySpan<int> fields, ReadOnlySpan<int> indices)
    {
        bool twoRegions = mode < 10;
        int w = Bc6HDecoder.EndpointBitsOf(mode);
        Span<int> written = stackalloc int[12];
        fields.CopyTo(written);
        if (w > 11)
        {
            // BCPack keeps w's bits above 10 in the order the block stores them; D3D numbers them reversed.
            for (int c = 0; c < 3; c++)
            {
                written[c] = (fields[c] & 0x3FF) | (Reverse(fields[c] >> 10, w - 10) << 10);
            }
        }

        UInt128 bits = Bc6HDecoder.ModeCodes[mode];
        int end = Bc6HDecoder.ModeBits(mode);
        foreach ((int blockBit, int field, int fieldBit) in Bc6HDecoder.Layout(mode))
        {
            int value = field == 12 ? partition : written[field];
            if (((value >> fieldBit) & 1) != 0)
            {
                bits |= UInt128.One << blockBit;
            }

            end = Math.Max(end, blockBit + 1);
        }

        int indexBits = twoRegions ? 3 : 4;
        for (int pixel = 0; pixel < 16; pixel++)
        {
            bool anchor = (Bc7Partitions.Subset(twoRegions ? 2 : 1, partition, pixel) & 0x80) != 0;
            int count = anchor ? indexBits - 1 : indexBits;
            bits |= (UInt128)(uint)(indices[pixel] & ((1 << count) - 1)) << end;
            end += count;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(block, (ulong)bits);
        BinaryPrimitives.WriteUInt64LittleEndian(block[8..], (ulong)(bits >> 64));
    }

    private static ushort Symbol(LaneOutput lanes, int lane, int block, int half) => lanes.Lane(lane)[(2 * block) + half];

    /// <summary>Bit k of <paramref name="even"/> to bit 2k, bit k of <paramref name="odd"/> to bit 2k + 1.</summary>
    internal static int Interleave(int even, int odd, int bits)
    {
        int value = 0;
        for (int k = 0; k < bits; k++)
        {
            value |= ((even >> k) & 1) << (2 * k);
            value |= ((odd >> k) & 1) << ((2 * k) + 1);
        }

        return value;
    }

    private static int Reverse(int value, int bits)
    {
        int result = 0;
        for (int k = 0; k < bits; k++)
        {
            result = (result << 1) | ((value >> k) & 1);
        }

        return result;
    }
}
