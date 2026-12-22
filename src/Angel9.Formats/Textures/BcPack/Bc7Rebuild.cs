// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/bc7.rs, MIT OR Apache-2.0, used under MIT). The tables are bcpack-rs's
// data/bc7.json. See THIRD-PARTY-NOTICES.md.

using System.Text.Json;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>What a BC7 control code selects: mode, partition, rotation, index selection.</summary>
internal readonly record struct Bc7Control(byte Mode, byte Partition, byte Rotation, byte IndexSelection)
{
    public int Subsets => Bc7Rebuild.Subsets[Mode];

    /// <summary>Modes whose endpoints end in a p-bit.</summary>
    public bool HasPBits => Mode is 0 or 1 or 3 or 6 or 7;

    /// <summary>Bits of the state's R, G, B, A fields: a p-bit widens red, a rotation swaps alpha's width with the rotated channel's.</summary>
    public (int R, int G, int B, int A) Precision
    {
        get
        {
            Span<int> p = [Bc7Rebuild.ChannelBits[Mode * 4], Bc7Rebuild.ChannelBits[(Mode * 4) + 1], Bc7Rebuild.ChannelBits[(Mode * 4) + 2], Bc7Rebuild.ChannelBits[(Mode * 4) + 3]];
            if (Rotation != 0)
            {
                (p[3], p[Rotation - 1]) = (p[Rotation - 1], p[3]);
            }
            else if (HasPBits)
            {
                p[0]++;
            }

            return (p[0], p[1], p[2], p[3]);
        }
    }

    public int IndexBits(int set) => Bc7Rebuild.IndexBitsTable[(Mode * 2) + set];

    /// <summary>Bit mask of the anchor pixels.</summary>
    public int Anchors
    {
        get
        {
            int part = Partition & 63;
            return Subsets switch
            {
                2 => 1 | (1 << Bc7Rebuild.Anchor2[part]),
                3 => 1 | (1 << Bc7Rebuild.Anchor3A[part]) | (1 << Bc7Rebuild.Anchor3B[part]),
                _ => 1,
            };
        }
    }
}

/// <summary>One BC7 block's state: subsets, endpoints [subset * 8 + col] (R0 R1 G0 G1 B0 B1 A0 A1, 8-bit, top-aligned), indices [set * 16 + p] (4-bit, top-aligned).</summary>
internal sealed class Bc7State
{
    public int Subsets { get; set; }

    public byte[] Endpoints { get; } = new byte[24];

    public byte[] Indices { get; } = new byte[32];

    public void CopyTo(Bc7State other)
    {
        other.Subsets = Subsets;
        Endpoints.CopyTo(other.Endpoints, 0);
        Indices.CopyTo(other.Indices, 0);
    }

    public void Clear()
    {
        Subsets = 0;
        Array.Clear(Endpoints);
        Array.Clear(Indices);
    }
}

/// <summary>The BC7 constant tables: control codes and the 255-entry dictionary, with how many leading bits of each value are known.</summary>
internal sealed class Bc7Tables
{
    private static readonly Lazy<Bc7Tables> DefaultTables = new(Load);

    private Bc7Tables()
    {
        for (int i = 0; i < Dictionary.Length; i++)
        {
            Dictionary[i] = new Bc7State();
        }
    }

    public static Bc7Tables Default => DefaultTables.Value;

    /// <summary>Tables with no control codes and an empty dictionary, for tests.</summary>
    public static Bc7Tables Empty() => new();

    /// <summary>The code of a control, or -1.</summary>
    public int CodeOf(Bc7Control control) => Array.FindIndex(Control, c => c == control);

    /// <summary>Control code (9 bits) to control, null for codes the format does not use.</summary>
    public Bc7Control?[] Control { get; } = new Bc7Control?[512];

    public Bc7State[] Dictionary { get; } = new Bc7State[BcPackFormat.DictionaryEntries];

    public bool[] SubsetsKnown { get; } = new bool[BcPackFormat.DictionaryEntries];

    /// <summary>Known leading bits of each dictionary endpoint [entry * 24 + j] and index [entry * 32 + j].</summary>
    public byte[] EndpointBitsKnown { get; } = new byte[BcPackFormat.DictionaryEntries * 24];

    public byte[] IndexBitsKnown { get; } = new byte[BcPackFormat.DictionaryEntries * 32];

    private static Bc7Tables Load()
    {
        using JsonDocument json = BcPackFormat.LoadTable("bc7");
        JsonElement root = json.RootElement;
        var tables = new Bc7Tables();
        foreach (JsonElement entry in root.GetProperty("control").EnumerateArray())
        {
            int e = entry[0].GetInt32(), o = entry[1].GetInt32();
            tables.Control[Bc7Rebuild.ControlCode((ushort)e, (ushort)o)] =
                new Bc7Control(entry[2].GetByte(), entry[3].GetByte(), entry[4].GetByte(), entry[5].GetByte());
        }

        int k = 0;
        foreach (JsonElement entry in root.GetProperty("dictionary").EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Null)
            {
                Bc7State state = tables.Dictionary[k];
                if (entry.TryGetProperty("subsets", out JsonElement subsets) && subsets.ValueKind == JsonValueKind.Number)
                {
                    state.Subsets = subsets.GetInt32();
                    tables.SubsetsKnown[k] = true;
                }

                Fill(entry.GetProperty("ep"), state.Endpoints);
                Fill(entry.GetProperty("ep_bits"), tables.EndpointBitsKnown.AsSpan(k * 24, 24));
                Fill(entry.GetProperty("ix"), state.Indices);
                Fill(entry.GetProperty("ix_bits"), tables.IndexBitsKnown.AsSpan(k * 32, 32));
            }

            k++;
        }

        return tables;

        static void Fill(JsonElement values, Span<byte> target)
        {
            int j = 0;
            foreach (JsonElement value in values.EnumerateArray())
            {
                target[j++] = value.ValueKind == JsonValueKind.Null ? (byte)0 : value.GetByte();
            }
        }
    }
}

/// <summary>
/// BC7: 16 lanes, two symbols (E, O) per lane and block. Lanes 0-1 are the references, 2-5
/// subset 0 R G B A residuals, 6-9 subset 1 (in modes 4 and 5 lanes 6-8 are rows 0-2 of the
/// second index set), 10 subset 2 R (or row 3 of the second set), 5 and 9 subset 2 G and B in
/// three-subset modes, 11-14 rows 0-3 of the first index set, 15 the control code.
/// </summary>
internal static class Bc7Rebuild
{
    public static ReadOnlySpan<byte> Subsets => [3, 2, 3, 2, 1, 1, 1, 2];

    /// <summary>Endpoint bits of R, G, B, A per mode, without p-bits: [mode * 4 + channel].</summary>
    public static ReadOnlySpan<byte> ChannelBits => [4, 4, 4, 0, 6, 6, 6, 0, 5, 5, 5, 0, 7, 7, 7, 0, 5, 5, 5, 6, 7, 7, 7, 8, 7, 7, 7, 7, 5, 5, 5, 5];

    /// <summary>Index bits of the first and second set per mode: [mode * 2 + set].</summary>
    public static ReadOnlySpan<byte> IndexBitsTable => [3, 0, 3, 0, 2, 0, 2, 0, 3, 2, 2, 2, 4, 0, 2, 0];

    public static ReadOnlySpan<byte> PartitionBits => [4, 6, 6, 6, 0, 0, 0, 6];

    // Anchor pixels of the second subset (two subsets), and of the second and third (three subsets), from the BC7 spec.
    public static ReadOnlySpan<byte> Anchor2 =>
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8,
        2, 2, 8, 8, 2, 2, 15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2,
        2, 15, 15, 15, 15, 15, 2, 2, 15,
    ];

    public static ReadOnlySpan<byte> Anchor3A =>
    [
        3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5,
        15, 15, 8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5,
        10, 8, 13, 15, 12, 3, 3,
    ];

    public static ReadOnlySpan<byte> Anchor3B =>
    [
        15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6,
        10, 15, 15, 10, 8, 15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15,
        15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
    ];

    /// <summary>The lanes of the four rows of each index set: [set * 4 + row].</summary>
    private static ReadOnlySpan<int> IndexLanes => [11, 12, 13, 14, 6, 7, 8, 10];

    /// <summary>Lane-15 symbols (E, O) to the 9-bit control code.</summary>
    public static int ControlCode(ushort e, ushort o) => ((o & 15) << 5) | (e & 31);

    /// <summary>Every valid control: 285.</summary>
    public static List<Bc7Control> AllControls()
    {
        var all = new List<Bc7Control>();
        for (byte mode = 0; mode < 8; mode++)
        {
            int parts = 1 << PartitionBits[mode];
            int rotations = mode is 4 or 5 ? 4 : 1;
            int selections = mode == 4 ? 2 : 1;
            for (int partition = 0; partition < parts; partition++)
            {
                for (int rotation = 0; rotation < rotations; rotation++)
                {
                    for (int selection = 0; selection < selections; selection++)
                    {
                        all.Add(new Bc7Control(mode, (byte)partition, (byte)rotation, (byte)selection));
                    }
                }
            }
        }

        return all;
    }

    /// <summary>The lane holding the endpoint residuals of subset <paramref name="row"/>, channel <paramref name="channel"/> (R G B A), or -1.</summary>
    public static int EndpointLane(int subsets, int row, int channel) => (row, channel) switch
    {
        (0, 3) or (1, 3) when subsets == 3 => -1,
        (0, _) => 2 + channel,
        (1, _) => 6 + channel,
        (2, 0) => 10,
        (2, 1) when subsets == 3 => 5,
        (2, 2) when subsets == 3 => 9,
        _ => -1,
    };

    /// <summary>The two pixel residual codes (left, right) of one index symbol of row <paramref name="row"/>.</summary>
    public static (ushort Left, ushort Right) IndexPair(ushort symbol, int row)
    {
        (ushort even, ushort odd) = BcPackFormat.Deinterleave((byte)symbol);
        return row < 3 ? (odd, even) : (even, odd);
    }

    /// <summary>The index symbol holding the residual codes <paramref name="left"/> and <paramref name="right"/> in row <paramref name="row"/>.</summary>
    public static ushort IndexSymbol(ushort left, ushort right, int row) => row < 3 ? BcPackFormat.Interleave(right, left) : BcPackFormat.Interleave(left, right);

    /// <summary>The decoded lanes as BC7 blocks; also how many depend on undetermined table values or unknown control codes.</summary>
    public static (byte[] Blocks, int Unfitted, int UnknownControls) Assemble(LaneOutput lanes, Bc7Tables tables)
    {
        int n = lanes.Target / 2;
        var output = new byte[n * 16];
        var history = new Bc7State[256];
        var historyUnknownEndpoints = new uint[256];
        var historyUnknownIndices = new uint[256];
        for (int i = 0; i < history.Length; i++)
        {
            history[i] = new Bc7State();
        }

        var zero = new Bc7State();
        var state = new Bc7State();
        int unfitted = 0, badControls = 0;
        ReadOnlySpan<ushort> l0 = lanes.Lane(0), l1 = lanes.Lane(1), l15 = lanes.Lane(15);
        for (int i = 0; i < n; i++)
        {
            (int er, int xr) = BcPackFormat.References(
                BcPackFormat.Interleave(l0[2 * i], l0[(2 * i) + 1]),
                BcPackFormat.Interleave(l1[2 * i], l1[(2 * i) + 1]));
            if (tables.Control[ControlCode(l15[2 * i], l15[(2 * i) + 1])] is not { } control)
            {
                // Nothing can be written, and every later block that refers to this one is unknown too.
                badControls++;
                unfitted++;
                history[i & 255].Clear();
                historyUnknownEndpoints[i & 255] = 0xFF_FFFF;
                historyUnknownIndices[i & 255] = 0xFFFF_FFFF;
                continue;
            }

            Reference endpoint = Pick(BcPackFormat.Source(i, er));
            Reference index = Pick(BcPackFormat.Source(i, xr));
            state.Clear();
            (uint unknownEndpoints, uint unknownIndices) = Apply(control, lanes, i, endpoint, index, tables, state);
            unfitted += unknownEndpoints != 0 || unknownIndices != 0 ? 1 : 0;
            Pack(control, state, output.AsSpan(i * 16, 16));
            state.CopyTo(history[i & 255]);
            historyUnknownEndpoints[i & 255] = unknownEndpoints;
            historyUnknownIndices[i & 255] = unknownIndices;
        }

        return (output, unfitted, badControls);

        Reference Pick((ReferenceKind Kind, int Value) source) => source.Kind switch
        {
            ReferenceKind.Zero => new Reference(zero, -1, 0, 0),
            ReferenceKind.Block => new Reference(history[source.Value & 255], -1, historyUnknownEndpoints[source.Value & 255], historyUnknownIndices[source.Value & 255]),
            _ => new Reference(tables.Dictionary[source.Value], source.Value, 0, 0),
        };
    }

    /// <summary>A reference state; <paramref name="Entry"/> is its dictionary entry, or -1.</summary>
    private readonly record struct Reference(Bc7State State, int Entry, uint UnknownEndpoints, uint UnknownIndices);

    /// <summary>The residuals of block <paramref name="i"/> applied to its two reference states, into <paramref name="state"/>; returns the unknown-value masks.</summary>
    private static (uint Endpoints, uint Indices) Apply(Bc7Control control, LaneOutput lanes, int i, Reference endpoint, Reference index, Bc7Tables tables, Bc7State state)
    {
        int subsets = control.Subsets;
        (int r, int g, int b, int a) = control.Precision;
        ReadOnlySpan<int> precision = [r, g, b, a];
        state.Subsets = subsets;
        uint unknownEndpoints = 0, unknownIndices = 0;

        // A dictionary entry whose subset count is unknown leaves every row it might lend unknown.
        int common = Math.Min(subsets, endpoint.State.Subsets);
        bool subsetsUnknown = endpoint.Entry >= 0 && !tables.SubsetsKnown[endpoint.Entry];
        for (int channel = 0; channel < 4; channel++)
        {
            int p = precision[channel];
            if (p == 0)
            {
                continue;
            }

            for (int row = 0; row < subsets; row++)
            {
                int from = row < common ? row : 0;
                int lane = EndpointLane(subsets, row, channel);
                for (int e = 0; e < 2; e++)
                {
                    int column = (2 * channel) + e;
                    int residual = lane < 0 ? 0 : BcPackFormat.Residual(lanes.Lane(lane)[(2 * i) + e], p);
                    int reference = endpoint.State.Endpoints[(from * 8) + column] >> (8 - p);
                    state.Endpoints[(row * 8) + column] = (byte)(((reference + residual) & (0xFF >> (8 - p))) << (8 - p));
                    bool bad = endpoint.Entry >= 0
                        ? tables.EndpointBitsKnown[(endpoint.Entry * 24) + (from * 8) + column] < p || (subsetsUnknown && row > 0)
                        : ((endpoint.UnknownEndpoints >> ((from * 8) + column)) & 1) != 0;
                    if (bad)
                    {
                        unknownEndpoints |= 1u << ((row * 8) + column);
                    }
                }
            }
        }

        for (int set = 0; set < 2; set++)
        {
            int bits = control.IndexBits(set);
            if (bits == 0)
            {
                continue;
            }

            for (int row = 0; row < 4; row++)
            {
                int lane = IndexLanes[(set * 4) + row];
                for (int half = 0; half < 2; half++)
                {
                    (ushort left, ushort right) = IndexPair(lanes.Lane(lane)[(2 * i) + half], row);
                    for (int h = 0; h < 2; h++)
                    {
                        int p = (4 * row) + (2 * half) + h;
                        int residual = BcPackFormat.Residual(h == 0 ? left : right, bits);
                        int reference = index.State.Indices[(set * 16) + p] >> (4 - bits);
                        state.Indices[(set * 16) + p] = (byte)(((reference + residual) & (0xF >> (4 - bits))) << (4 - bits));
                        bool bad = index.Entry >= 0
                            ? tables.IndexBitsKnown[(index.Entry * 32) + (set * 16) + p] < bits
                            : ((index.UnknownIndices >> ((set * 16) + p)) & 1) != 0;
                        if (bad)
                        {
                            unknownIndices |= 1u << ((set * 16) + p);
                        }
                    }
                }
            }
        }

        return (unknownEndpoints, unknownIndices);
    }

    /// <summary>The order in which the state's channels appear in the block: a rotation swaps alpha with the rotated channel.</summary>
    private static int[] ChannelOrder(int rotation)
    {
        int[] order = [0, 1, 2, 3];
        if (rotation != 0)
        {
            (order[3], order[rotation - 1]) = (order[rotation - 1], order[3]);
        }

        return order;
    }

    /// <summary>A state as BC7 block bytes.</summary>
    public static void Pack(Bc7Control control, Bc7State state, Span<byte> output)
    {
        int mode = control.Mode;
        int subsets = control.Subsets;
        (int r, int g, int b, int a) = control.Precision;
        int[] precision = [r, g, b, a];
        var writer = new BitWriter();
        writer.Put(1u << mode, mode + 1);
        writer.Put(control.Partition, PartitionBits[mode]);
        if (mode is 4 or 5)
        {
            writer.Put(control.Rotation, 2);
        }

        if (mode == 4)
        {
            writer.Put(control.IndexSelection, 1);
        }

        uint Field(int row, int column, int p) => (uint)(state.Endpoints[(row * 8) + column] >> (8 - p));
        foreach (int channel in ChannelOrder(control.Rotation))
        {
            int p = precision[channel];
            if (p == 0)
            {
                continue;
            }

            // Red's lowest bit is the p-bit, written after the colours.
            int drop = channel == 0 && control.HasPBits ? 1 : 0;
            for (int e = 0; e < 2 * subsets; e++)
            {
                writer.Put(Field(e / 2, (2 * channel) + (e % 2), p) >> drop, p - drop);
            }
        }

        if (mode == 1)
        {
            for (int row = 0; row < subsets; row++)
            {
                writer.Put(Field(row, 0, precision[0]) & 1, 1); // one shared p-bit per subset
            }
        }
        else if (control.HasPBits)
        {
            for (int e = 0; e < 2 * subsets; e++)
            {
                writer.Put(Field(e / 2, e % 2, precision[0]) & 1, 1);
            }
        }

        int anchors = control.Anchors;
        void Set(int set)
        {
            int bits = control.IndexBits(set);
            for (int p = 0; p < 16; p++)
            {
                writer.Put((uint)(state.Indices[(set * 16) + p] >> (4 - bits)), bits - ((anchors >> p) & 1));
            }
        }

        switch (mode)
        {
            case 4:
                Set(1);
                Set(0);
                break;
            case 5:
                Set(0);
                Set(1);
                break;
            default:
                Set(0);
                break;
        }

        writer.Write(output);
    }

    /// <summary>BC7 block bytes back to control and state (the inverse of <see cref="Pack"/>); null for the reserved mode.</summary>
    public static (Bc7Control Control, Bc7State State)? Unpack(ReadOnlySpan<byte> block)
    {
        UInt128 value = new(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(block[8..]), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(block));
        int mode = block[0] == 0 ? 8 : System.Numerics.BitOperations.TrailingZeroCount(block[0]);
        if (mode > 7)
        {
            return null;
        }

        int at = mode + 1;
        uint Take(int n)
        {
            uint x = n == 0 ? 0 : (uint)((value >> at) & ((UInt128.One << n) - 1));
            at += n;
            return x;
        }

        byte partition = (byte)Take(PartitionBits[mode]);
        byte rotation = mode is 4 or 5 ? (byte)Take(2) : (byte)0;
        byte selection = mode == 4 ? (byte)Take(1) : (byte)0;
        var control = new Bc7Control((byte)mode, partition, rotation, selection);
        int subsets = control.Subsets;
        (int r, int g, int b, int a) = control.Precision;
        int[] precision = [r, g, b, a];
        var state = new Bc7State { Subsets = subsets };
        var raw = new uint[24];
        foreach (int channel in ChannelOrder(rotation))
        {
            int p = precision[channel];
            if (p == 0)
            {
                continue;
            }

            int drop = channel == 0 && control.HasPBits ? 1 : 0;
            for (int e = 0; e < 2 * subsets; e++)
            {
                raw[((e / 2) * 8) + (2 * channel) + (e % 2)] = Take(p - drop) << drop;
            }
        }

        if (mode == 1)
        {
            for (int row = 0; row < subsets; row++)
            {
                uint bit = Take(1);
                raw[row * 8] |= bit;
                raw[(row * 8) + 1] |= bit;
            }
        }
        else if (control.HasPBits)
        {
            for (int e = 0; e < 2 * subsets; e++)
            {
                raw[((e / 2) * 8) + (e % 2)] |= Take(1);
            }
        }

        for (int row = 0; row < subsets; row++)
        {
            for (int column = 0; column < 8; column++)
            {
                int p = precision[column / 2];
                if (p != 0)
                {
                    state.Endpoints[(row * 8) + column] = (byte)(raw[(row * 8) + column] << (8 - p));
                }
            }
        }

        int anchors = control.Anchors;
        void Set(int set)
        {
            int bits = control.IndexBits(set);
            for (int p = 0; p < 16; p++)
            {
                state.Indices[(set * 16) + p] = (byte)(Take(bits - ((anchors >> p) & 1)) << (4 - bits));
            }
        }

        switch (mode)
        {
            case 4:
                Set(1);
                Set(0);
                break;
            case 5:
                Set(0);
                Set(1);
                break;
            default:
                Set(0);
                break;
        }

        return (control, state);
    }

    /// <summary>Little-endian bit writer for one 128-bit block.</summary>
    private sealed class BitWriter
    {
        private UInt128 _value;
        private int _at;

        public void Put(uint value, int n)
        {
            if (n > 0 && _at < 128)
            {
                _value |= ((UInt128)value & ((UInt128.One << n) - 1)) << _at;
            }

            _at += n;
        }

        public void Write(Span<byte> output)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(output, (ulong)_value);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(output[8..], (ulong)(_value >> 64));
        }
    }
}
