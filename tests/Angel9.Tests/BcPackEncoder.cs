// Ported from bcpack-rs by Ahmet Dedeler (https://github.com/Ahmet-Dedeler/bcpack-rs, commit
// 7b2b421, src/encode.rs, MIT OR Apache-2.0, used under MIT). See THIRD-PARTY-NOTICES.md.

using Angel9.Formats.Textures.BcPack;

namespace Angel9.Tests;

/// <summary>One fragment of a lane: symbols coded with model <paramref name="Q"/>, alphabet narrowed by <paramref name="Z"/>.</summary>
internal sealed record BcPackFragment(ushort[] Symbols, byte Q, byte Z);

/// <summary>
/// A synthetic BCPack encoder, for tests only (the hardware encoder is not public). Each lane is
/// split into flushed fragments, each an independent rANS stream encoded backwards from state L;
/// the lanes' bytes are then interleaved by running the decoder with one queue per lane and
/// recording which lane takes each byte, which works because the feeder looks only at lane states.
/// </summary>
internal static class BcPackEncoder
{
    /// <summary>The alphabet index a fragment header with narrowing <paramref name="z"/> selects, or null.</summary>
    public static int? HeaderModel(byte alphabetBits, byte z)
    {
        int e = (alphabetBits - z) & 15;
        int eab = e < 10 ? e : 9;
        return eab > 8 ? null : eab;
    }

    public static byte[] EncodeFragment(byte alphabetBits, BcPackFragment fragment)
    {
        int eab = HeaderModel(alphabetBits, fragment.Z) ?? throw new ArgumentException("z selects an undefined alphabet");
        RansModel model = RansModel.Get(eab, fragment.Q);
        ulong x = RansModel.L;
        var reversed = new List<byte>();
        int emittedBeforeLast = 0;
        for (int k = fragment.Symbols.Length - 1; k >= 0; k--)
        {
            ushort s = fragment.Symbols[k];
            (uint f, uint cf) = model.Forward(s);
            if (f == 0)
            {
                throw new ArgumentException($"symbol {s} has zero frequency");
            }

            ulong max = (ulong)f << 16;
            while (x >= max)
            {
                reversed.Add((byte)x);
                x >>= 8;
            }

            if (k == fragment.Symbols.Length - 1)
            {
                emittedBeforeLast = reversed.Count;
            }

            x = ((x / f) << 16) + (x % f) + cf;
        }

        // Zeros emitted while encoding the last symbol from x = L are never read: drop up to two.
        int trim = 0;
        while (trim < 2 && trim < reversed.Count && reversed[trim] == 0 && emittedBeforeLast > trim)
        {
            trim++;
        }

        var payload = new List<byte> { (byte)(x >> 24), (byte)(x >> 16), (byte)(x >> 8), (byte)x };
        for (int i = reversed.Count - 1; i >= trim; i--)
        {
            payload.Add(reversed[i]);
        }

        bool header3 = payload.Count > 256;
        byte b0 = (byte)(((fragment.Z & 3) << 6) | (header3 ? 0x20 : 0) | 0x10 | (fragment.Q & 15));
        List<byte> output = header3
            ? [b0, (byte)(payload.Count - 257), (byte)((payload.Count - 257) >> 8)]
            : [b0, (byte)(payload.Count - 1)];
        output.AddRange(payload);
        return [.. output];
    }

    /// <summary>Interleaves per-lane byte streams into the single stream a decoder reads.</summary>
    public static byte[] Interleave(ReadOnlySpan<byte> alphabetBits, int target, IReadOnlyList<byte[]> laneBytes)
    {
        var source = new PerLane(laneBytes);
        RansDecoder.Decode(source, alphabetBits, target, laneBytes.Sum(b => b.Length));
        if (source.Queues.Any(q => q.Count > 0))
        {
            throw new InvalidOperationException("a lane left bytes unread");
        }

        var cursors = new int[laneBytes.Count];
        return [.. source.Order.Select(lane => laneBytes[lane][cursors[lane]++])];
    }

    public static byte[] EncodeLanes(ReadOnlySpan<byte> alphabetBits, IReadOnlyList<List<BcPackFragment>> lanes)
    {
        int target = lanes[0].Sum(f => f.Symbols.Length);
        var bytes = new List<byte[]>();
        for (int i = 0; i < lanes.Count; i++)
        {
            var lane = new List<byte>();
            foreach (BcPackFragment fragment in lanes[i])
            {
                lane.AddRange(EncodeFragment(alphabetBits[i], fragment));
            }

            bytes.Add([.. lane]);
        }

        return Interleave(alphabetBits, target, bytes);
    }

    /// <summary>
    /// A deterministic stream for <paramref name="mode"/>: random symbols from each lane's
    /// models in fragments of at most <paramref name="maxFragment"/> (BC7 control codes from the
    /// table), exactly as bcpack-rs generates its test vectors.
    /// </summary>
    public static (byte[] Stream, ushort[][] Symbols) Synthetic(BcPackMode mode, ulong seed, int blocks, int maxFragment)
    {
        var rng = new BcPackRng(seed | 1);
        ReadOnlySpan<byte> bits = BcPackFormat.AlphabetBits(mode);
        int target = blocks * BcPackFormat.SymbolsPerBlock(mode);
        var lanes = new List<List<BcPackFragment>>();
        var symbols = new List<ushort[]>();
        for (int lane = 0; lane < bits.Length; lane++)
        {
            byte a = bits[lane];
            if (mode == BcPackMode.Bc7 && lane == 15)
            {
                int[] codes = [.. Bc7Tables.Default.Control.Select((c, code) => (c, code)).Where(p => p.c is not null).Select(p => p.code)];
                ushort[] controls = [.. Enumerable.Range(0, blocks).SelectMany(_ =>
                {
                    int code = codes[rng.Below((ulong)codes.Length)];
                    return new[] { (ushort)(code & 31), (ushort)(code >> 5) };
                })];
                lanes.Add([.. controls.Chunk(maxFragment).Select(s => new BcPackFragment(s, 7, 0))]);
                symbols.Add(controls);
                continue;
            }

            var fragments = new List<BcPackFragment>();
            var all = new List<ushort>();
            int left = target;
            while (left > 0)
            {
                int n = Math.Min(left, 1 + (int)rng.Below((ulong)maxFragment));
                byte z = rng.Below(4) == 0 ? (byte)Math.Min(rng.Below((ulong)a + 1), 3) : (byte)0;
                int eab = HeaderModel(a, z)!.Value;
                byte q = (byte)rng.Below(16);
                ushort[] s = [.. Enumerable.Range(0, n).Select(_ => SampleSymbol(rng, eab, q))];
                all.AddRange(s);
                fragments.Add(new BcPackFragment(s, q, z));
                left -= n;
            }

            lanes.Add(fragments);
            symbols.Add([.. all]);
        }

        return (EncodeLanes(bits, lanes), [.. symbols]);
    }

    /// <summary>A symbol drawn from model (eab, q)'s own distribution: a uniform cf, inverted.</summary>
    private static ushort SampleSymbol(BcPackRng rng, int eab, int q)
    {
        RansModel model = RansModel.Get(eab, q);
        while (true)
        {
            ushort cf = (ushort)(1 + rng.Below(0xFFFF));
            ushort s = model.InverseExact(cf);
            if (s >> (eab + 1) == 0 && model.Forward(s).Frequency > 0)
            {
                return s;
            }
        }
    }

    private sealed class PerLane(IReadOnlyList<byte[]> lanes) : ILaneByteSource
    {
        public Queue<byte>[] Queues { get; } = [.. lanes.Select(b => new Queue<byte>(b))];

        public List<int> Order { get; } = [];

        public bool TryNext(int lane, out byte value)
        {
            if (Queues[lane].TryDequeue(out value))
            {
                Order.Add(lane);
                return true;
            }

            return false;
        }
    }
}

/// <summary>xorshift64*, bcpack-rs's test generator.</summary>
internal sealed class BcPackRng(ulong seed)
{
    private ulong _state = seed;

    public ulong Next()
    {
        ulong x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return x * 0x2545_F491_4F6C_DD1D;
    }

    public ulong Below(ulong n) => Next() % n;
}
