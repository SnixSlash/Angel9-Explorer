// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/rans.rs, MIT OR Apache-2.0, used under MIT). Each lane is a clock-for-clock port of
// the decoder module of Microsoft's silicon-rans mdu_minirans.v (MIT). See THIRD-PARTY-NOTICES.md.

using System.Numerics;

namespace Angel9.Formats.Textures.BcPack;

/// <summary>One static rANS model of the MDU: alphabet index <see cref="Eab"/> and model <see cref="Q"/>.</summary>
internal sealed class RansModel
{
    /// <summary>The rANS lower bound (MDU_RANS_LOWER_LIMIT).</summary>
    public const uint L = 1u << 24;

    private static readonly RansModel?[] Models = new RansModel?[9 * 16];

    private readonly int _index;
    private readonly int _segments;
    private ushort[]? _inverse;

    private RansModel(int eab, int q)
    {
        Eab = eab;
        Q = q;
        _index = ((eab * 16) + q) * 10;
        _segments = eab + 2;
    }

    public int Eab { get; }

    public int Q { get; }

    /// <summary>The model for alphabet index <paramref name="eab"/> (0..8) and model <paramref name="q"/> (0..15).</summary>
    public static RansModel Get(int eab, int q)
    {
        int slot = (eab * 16) + q;
        return Models[slot] ?? Interlocked.CompareExchange(ref Models[slot], new RansModel(eab, q), null) ?? Models[slot]!;
    }

    /// <summary>True for the three states a lane may end in.</summary>
    public static bool IsLegalEndState(uint x) => x == L || x == L >> 8 || x == L >> 16;

    private ushort Base(int seg) => RansTables.Base[_index + seg];

    /// <summary>Symbol for the low 16 state bits, as the Verilog computes it: a comparator chain, then a reciprocal multiply.</summary>
    public ushort InverseExact(ushort cf)
    {
        uint value = cf;
        int seg = 0;
        for (int k = _segments - 1; k > 0; k--)
        {
            if (value >= Base(k))
            {
                seg = k;
                break;
            }
        }

        uint baseSymbol = seg == 0 ? 0 : 1u << (seg - 1);
        uint distance = (value - Base(seg) + RansTables.Rn[_index + seg]) & 0xFFFF;
        uint product = distance * RansTables.Rf[_index + seg];
        uint steps = ((product >> 15) >> RansTables.Rs[_index + seg]) & 0x1FF;
        return (ushort)((baseSymbol + steps) & 0x1FF);
    }

    /// <summary>Symbol for the low 16 state bits, through a table built on first use; equal to <see cref="InverseExact"/>.</summary>
    public ushort Inverse(ushort cf) => (_inverse ?? BuildInverse())[cf];

    /// <summary>(frequency, cumulative frequency) of <paramref name="symbol"/>. Slot 0 is reserved: a symbol whose cumulative frequency would be 0 gets (f - 1, 1).</summary>
    public (uint Frequency, uint Cumulative) Forward(ushort symbol)
    {
        uint s = symbol;
        int seg = 32 - BitOperations.LeadingZeroCount(s);
        uint first = seg == 0 ? 0 : 1u << (seg - 1);
        uint frequency = RansTables.Freq[_index + seg];
        uint cumulative = (Base(seg) + (frequency * (s - first))) & 0xFFFF;
        return cumulative == 0 ? ((frequency - 1) & 0xFFFF, 1) : (frequency, cumulative);
    }

    /// <summary>The state after decoding <paramref name="symbol"/> from state <paramref name="x"/>.</summary>
    public uint Advance(uint x, ushort symbol)
    {
        (uint f, uint cf) = Forward(symbol);
        return (f * (x >> 16)) + (x & 0xFFFF) - cf;
    }

    private ushort[] BuildInverse()
    {
        var table = new ushort[65536];
        for (uint s = 0; s < 1u << (Eab + 1); s++)
        {
            (uint f, uint cf) = Forward((ushort)s);
            uint end = Math.Min(cf + f, 65536);
            if (cf < end)
            {
                table.AsSpan((int)cf, (int)(end - cf)).Fill((ushort)s);
            }
        }

        table[0] = InverseExact(0);
        _inverse = table;
        return table;
    }
}

/// <summary>Where lane bytes come from: normally one shared stream; the test encoder uses one queue per lane.</summary>
internal interface ILaneByteSource
{
    bool TryNext(int lane, out byte value);
}

/// <summary>Decoded lane symbols: <c>Symbols[lane * Target + i]</c>.</summary>
internal sealed record LaneOutput(int Lanes, int Target, ushort[] Symbols, int Consumed, long Cycles)
{
    public ReadOnlySpan<ushort> Lane(int lane) => Symbols.AsSpan(lane * Target, Target);
}

/// <summary>
/// The multi-lane MDU rANS decoder. Each lane is the silicon-rans decoder (two phases per clock,
/// a one-byte input buffer, a one-symbol output buffer, the header, processing and draining
/// states). Two rules come from retail data (bcpack-rs): in phase 0 the lanes that want a byte
/// are served from the single stream in lane order, at most 8 bytes per clock; and symbols leave
/// in lockstep, one per lane, once every lane still active holds one.
/// </summary>
internal static class RansDecoder
{
    public const int FeedWindow = 8;
    public const int MaxLanes = 16;

    private const byte Idle = 0, Header0 = 1, Header1 = 2, Header2 = 3, Processing = 4, Draining = 5;

    private struct Lane
    {
        public byte AlphabetBits;
        public byte State;
        public byte InputByte;
        public bool InputFull;
        public ushort Symbol;
        public bool SymbolFull;
        public uint InputLeft;
        public uint OutputLeft;
        public uint P0;
        public uint P1;
        public bool Header3;
        public bool Flush;
        public byte Q;
        public byte Eab;
        public RansModel Model;
        public bool Done;
        public bool Go;
        public bool Stall;
        public int Symbols;
        public uint FinalState;

        public readonly bool NeedsByte => !InputFull && State switch
        {
            Header0 or Header1 or Header2 => true,
            Processing => InputLeft > 0,
            _ => false,
        };
    }

    /// <summary>Decodes a chunk and checks that everything after the last byte read is zero padding.</summary>
    public static LaneOutput DecodeSlice(byte[] data, int length, ReadOnlySpan<byte> alphabetBits, int target)
    {
        if (length == 0)
        {
            throw new InvalidDataException("The BCPack chunk is empty.");
        }

        var source = new SliceSource(data, length);
        LaneOutput output = Decode(source, alphabetBits, target, length);
        if (data.AsSpan(output.Consumed, length - output.Consumed).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException($"The BCPack stream ended after {output.Consumed:N0} of {length:N0} bytes, but the rest is not zero padding.");
        }

        return output;
    }

    /// <summary>Decodes <paramref name="alphabetBits"/>.Length lanes of <paramref name="target"/> symbols each.</summary>
    /// <param name="alphabetBits">Each lane's symbol width minus one (the Verilog's alphabet_bits).</param>
    /// <param name="streamLength">Bounds the cycle budget, as the reference model does.</param>
    public static LaneOutput Decode(ILaneByteSource source, ReadOnlySpan<byte> alphabetBits, int target, int streamLength)
    {
        int n = alphabetBits.Length;
        if (n is 0 or > MaxLanes)
        {
            throw new InvalidDataException($"Lane count {n} is not in 1..{MaxLanes}.");
        }

        if (target <= 0 || (long)n * target > int.MaxValue / 2)
        {
            throw new InvalidDataException($"Symbol count {target:N0} is out of range.");
        }

        var symbols = new ushort[n * target];
        var lanes = new Lane[n];
        for (int i = 0; i < n; i++)
        {
            if (alphabetBits[i] > 8)
            {
                throw new InvalidDataException($"Lane {i}: alphabet bits {alphabetBits[i]} are not in 0..8.");
            }

            lanes[i] = new Lane { AlphabetBits = alphabetBits[i], Model = RansModel.Get(0, 0), Go = true };
        }

        uint slots = 0, exhausted = 0;
        int position = 0;
        long cycle = 0, totalSymbols = 0, lastChange = 0;
        long maxCycles = (64L * (((long)n * target) + streamLength)) + 1000;
        (int, long, int) lastProgress = (-1, -1, -1);

        while (cycle < maxCycles)
        {
            // Phase 0: forward update, feed, hand-off.
            int served = 0;
            for (int i = 0; i < n; i++)
            {
                ref Lane lane = ref lanes[i];
                uint bit = 1u << i;
                bool blockedOut = lane.SymbolFull && (slots & bit) != 0;
                bool need = lane.NeedsByte;
                bool valid = false;
                byte value = 0;
                if (need && !blockedOut && served < FeedWindow && (exhausted & bit) == 0)
                {
                    if (source.TryNext(i, out value))
                    {
                        valid = true;
                    }
                    else
                    {
                        exhausted |= bit;
                    }
                }

                lane.Stall = (need && !valid) || blockedOut;
                if (lane.Stall)
                {
                    continue;
                }

                if (lane.State is Processing or Draining)
                {
                    lane.P0 = lane.SymbolFull ? lane.Model.Advance(lane.P1, lane.Symbol) : lane.P1;
                }

                if (valid)
                {
                    lane.InputByte = value;
                    lane.InputFull = true;
                    position++;
                    served++;
                }

                if (lane.SymbolFull)
                {
                    slots |= bit;
                    if (lane.Symbols >= target)
                    {
                        throw new InvalidDataException($"Lane {i} produced more than {target:N0} symbols.");
                    }

                    symbols[(i * target) + lane.Symbols] = lane.Symbol;
                    lane.Symbols++;
                    totalSymbols++;
                    lane.SymbolFull = false;
                }
            }

            // Phase 1: header state machine, renormalisation, decode; and the lockstep bookkeeping.
            uint active = 0;
            bool finished = true;
            int stateSum = 0;
            for (int i = 0; i < n; i++)
            {
                ref Lane lane = ref lanes[i];
                if (!lane.Stall)
                {
                    Phase1(i, ref lane, target);
                }

                uint bit = 1u << i;
                if (!(lane.Done && !lane.SymbolFull && (slots & bit) == 0))
                {
                    active |= bit;
                }

                finished &= lane.Done && !lane.SymbolFull;
                stateSum += lane.State;
            }

            if (slots != 0 && (slots & active) == active)
            {
                slots = 0;
            }

            cycle++;
            if (finished)
            {
                var bad = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    if (!RansModel.IsLegalEndState(lanes[i].FinalState))
                    {
                        bad.Add(i);
                    }
                }

                if (bad.Count > 0)
                {
                    throw new InvalidDataException($"Lanes {string.Join(", ", bad)} ended in an illegal rANS state.");
                }

                return new LaneOutput(n, target, symbols, position, cycle);
            }

            (int, long, int) progress = (position, totalSymbols, stateSum);
            if (progress != lastProgress)
            {
                lastProgress = progress;
                lastChange = cycle;
            }
            else if (cycle - lastChange > 64)
            {
                throw new InvalidDataException($"The BCPack stream stopped making progress after {position:N0} bytes (cut short, or not this BCPack format).");
            }
        }

        throw new InvalidDataException("The BCPack stream ran past its cycle limit.");
    }

    private static void Phase1(int index, ref Lane lane, int target)
    {
        switch (lane.State)
        {
            case Idle:
                if (lane.Go)
                {
                    lane.Go = false;
                    lane.State = Header0;
                    lane.OutputLeft = (uint)target;
                    lane.P0 = 0;
                    lane.P1 = 0;
                }

                break;
            case Header0:
                if (lane.InputFull)
                {
                    byte b = lane.InputByte;
                    lane.InputFull = false;
                    lane.InputLeft = 0;
                    lane.State = Header1;
                    lane.Q = (byte)(b & 15);
                    lane.Header3 = (b & 0x20) != 0;
                    lane.Flush = (b & 0x10) != 0;
                    int e = (lane.AlphabetBits - (b >> 6)) & 15;
                    lane.Eab = (byte)(e < 10 ? e : 9);
                    if (lane.Eab > 8)
                    {
                        throw new InvalidDataException($"Lane {index}: a fragment header selects alphabet index {lane.Eab} (more than 8).");
                    }
                }

                break;
            case Header1:
                if (lane.InputFull)
                {
                    lane.InputFull = false;
                    lane.Model = RansModel.Get(lane.Eab, lane.Q);
                    if (lane.Header3)
                    {
                        lane.InputLeft = lane.InputByte;
                        lane.State = Header2;
                    }
                    else
                    {
                        lane.InputLeft = lane.InputByte + 1u;
                        lane.State = Processing;
                    }
                }

                break;
            case Header2:
                if (lane.InputFull)
                {
                    lane.InputFull = false;
                    lane.InputLeft = (((uint)lane.InputByte << 8) | (lane.InputLeft & 0xFF)) + 257;
                    lane.State = Processing;
                }

                break;
            default: // processing or draining
                byte state = lane.State;
                bool take = state == Processing && lane.P0 < RansModel.L && lane.InputLeft > 0 && lane.InputFull;
                uint x = take ? ((lane.P0 & 0xFF_FFFF) << 8) | lane.InputByte : lane.P0;
                bool produce = x > RansModel.L && lane.OutputLeft > 0;
                if (produce)
                {
                    lane.OutputLeft--;
                    lane.Symbol = lane.Model.Inverse((ushort)x);
                }

                uint outputLeft = lane.OutputLeft;
                lane.P1 = x;
                lane.SymbolFull = produce;
                if (state == Processing)
                {
                    if (take)
                    {
                        lane.InputLeft--;
                        lane.InputFull = false;
                    }

                    if (lane.InputLeft == 0)
                    {
                        if (outputLeft > 0)
                        {
                            if (x == RansModel.L)
                            {
                                lane.State = Header0;
                                if (lane.Flush)
                                {
                                    lane.P1 = 0;
                                }
                            }
                            else
                            {
                                lane.State = Draining;
                            }
                        }
                        else
                        {
                            lane.Done = true;
                            lane.State = Idle;
                            lane.FinalState = produce ? lane.Model.Advance(x, lane.Symbol) : x;
                        }
                    }
                }
                else if (x <= RansModel.L)
                {
                    if (outputLeft > 0)
                    {
                        lane.State = Header0;
                        if (lane.Flush)
                        {
                            lane.P0 = 0;
                            lane.P1 = 0;
                        }
                    }
                    else
                    {
                        lane.State = Idle;
                        lane.Done = true;
                        lane.FinalState = produce ? lane.Model.Advance(x, lane.Symbol) : x;
                    }
                }

                break;
        }
    }

    private sealed class SliceSource(byte[] data, int length) : ILaneByteSource
    {
        private int _position;

        public bool TryNext(int lane, out byte value)
        {
            if (_position >= length)
            {
                value = 0;
                return false;
            }

            value = data[_position++];
            return true;
        }
    }
}
