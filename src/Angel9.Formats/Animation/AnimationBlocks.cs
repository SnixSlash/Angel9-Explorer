// Channel encodings as rage9-re documents them (docs/ANIM_FORMAT.md, MIT OR Apache-2.0; facts
// re-implemented here, no code taken), checked on the game's anim.rpf.

using System.Numerics;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Animation;

/// <summary>Every frame of every track of an animation, decoded.</summary>
public sealed class AnimationFrames
{
    private readonly float[] _values;
    private readonly int _slots;

    internal AnimationFrames(IReadOnlyList<AnimationTrack> tracks, int frames, float duration, float[] values)
    {
        Tracks = tracks;
        Frames = frames;
        Duration = duration;
        _values = values;
        _slots = tracks.Count * 4;
    }

    public IReadOnlyList<AnimationTrack> Tracks { get; }

    public int Frames { get; }

    /// <summary>Seconds; frame <c>i</c> is at <c>i × Duration / (Frames − 1)</c>.</summary>
    public float Duration { get; }

    /// <summary>A quaternion track's value at a frame (x, y, z, w).</summary>
    public Quaternion Rotation(int track, int frame)
    {
        int at = (Math.Clamp(frame, 0, Frames - 1) * _slots) + (track * 4);
        return new Quaternion(_values[at], _values[at + 1], _values[at + 2], _values[at + 3]);
    }

    public Vector3 Vector(int track, int frame)
    {
        int at = (Math.Clamp(frame, 0, Frames - 1) * _slots) + (track * 4);
        return new Vector3(_values[at], _values[at + 1], _values[at + 2]);
    }

    public float Scalar(int track, int frame) => _values[(Math.Clamp(frame, 0, Frames - 1) * _slots) + (track * 4)];

    /// <summary>The frames around a time and how far between them it is.</summary>
    public (int Frame, int Next, float Blend) FrameAt(float seconds)
    {
        if (Frames <= 1 || Duration <= 0)
        {
            return (0, 0, 0);
        }

        float position = Math.Clamp(seconds / Duration, 0, 1) * (Frames - 1);
        int frame = Math.Min((int)position, Frames - 1);
        return (frame, Math.Min(frame + 1, Frames - 1), position - frame);
    }

    /// <summary>A quaternion track at a time, blended between frames (shortest arc).</summary>
    public Quaternion RotationAt(int track, float seconds)
    {
        (int frame, int next, float blend) = FrameAt(seconds);
        Quaternion a = Rotation(track, frame), b = Rotation(track, next);
        return blend <= 0 ? Quaternion.Normalize(a) : Quaternion.Slerp(Quaternion.Normalize(a), Quaternion.Normalize(b), blend);
    }

    public Vector3 VectorAt(int track, float seconds)
    {
        (int frame, int next, float blend) = FrameAt(seconds);
        return Vector3.Lerp(Vector(track, frame), Vector(track, next), blend);
    }
}

/// <summary>
/// Decodes an animation's blocks (crAnimSequence). A block packs the frames of every track as
/// channels of eleven classes, each channel filling one float slot (four per track: x, y, z, w).
/// </summary>
/// <remarks>
/// <para>
/// Block: +0x04 u32 trailer end − 0x20, +0x0C u32 size of the channel descriptors (from +0x20),
/// +0x10 u32 end of the slot tables, +0x16 u16 frames, +0x18 u16 bytes per frame, +0x1C u16 bits
/// per frame of class 4, +0x1E u8 11. The descriptors are followed by the per-frame bit stream,
/// then eleven u16 channel counts, then per class its channels' slots (u16, padded to four).
/// </para>
/// <para>
/// Classes: 0 constant quaternion (x, y, z; w rebuilt), 1 constant vector, 2 constant float, 4
/// quantized per frame (u32 bits, f32 step, f32 offset), 5 per-frame index into a table (u32 index
/// bits, u32 value bits, u32 table words, f32 step, f32 offset, the table), 7 rebuild one
/// quaternion component from the other three, 8 normalize a quaternion, 10 a curve stored as
/// second differences in superblocks of 64 frames. Bits are read lowest first.
/// </para>
/// </remarks>
internal static class AnimationBlocks
{
    private const int Classes = 11;
    private const int HeaderBytes = 0x20;

    public static AnimationFrames Decode(ResourceData r, ClipAnimation animation, int[] blocks)
    {
        int slots = animation.Tracks.Count * 4;
        int frames = animation.Frames;
        var values = new float[Math.Max(1, frames) * slots];
        int written = 0;
        for (int b = 0; b < blocks.Length && written < frames; b++)
        {
            (float[] block, bool[] filled, int blockFrames) = DecodeBlock(r, blocks[b], slots);
            Defaults(animation.Tracks, block, filled, blockFrames, slots);

            // Each block after the first repeats the previous block's last frame first.
            for (int f = b == 0 ? 0 : 1; f < blockFrames && written < frames; f++, written++)
            {
                Array.Copy(block, f * slots, values, written * slots, slots);
            }
        }

        if (written == 0)
        {
            throw new InvalidDataException("The animation's blocks hold no frames.");
        }

        for (; written < frames; written++)
        {
            Array.Copy(values, (written - 1) * slots, values, written * slots, slots);
        }

        return new AnimationFrames(animation.Tracks, frames, animation.Duration, values);
    }

    /// <summary>Slots no channel fills: zero, and w = 1 for quaternions.</summary>
    private static void Defaults(IReadOnlyList<AnimationTrack> tracks, float[] values, bool[] filled, int frames, int slots)
    {
        for (int s = 0; s < slots; s++)
        {
            if (filled[s])
            {
                continue;
            }

            float value = (s & 3) == 3 && tracks[s >> 2].Format == TrackFormat.Quaternion ? 1 : 0;
            for (int f = 0; f < frames; f++)
            {
                values[(f * slots) + s] = value;
            }
        }
    }

    private static (float[] Values, bool[] Filled, int Frames) DecodeBlock(ResourceData r, int at, int slots)
    {
        ReadOnlySpan<byte> system = r.System.Span;
        if (at < 0 || at + HeaderBytes > system.Length)
        {
            throw new InvalidDataException($"Block 0x{at:X} lies outside the resource.");
        }

        ReadOnlySpan<byte> block = system[at..];
        uint descriptorBytes = U32(block, 0x0C), tablesEnd = U32(block, 0x10);
        int frames = U16(block, 0x16), stride = U16(block, 0x18), bitsPerFrame = U16(block, 0x1C);
        if (block[0x1E] != Classes || frames < 1 || descriptorBytes > (uint)block.Length || stride * 8 < bitsPerFrame)
        {
            throw new InvalidDataException($"Block 0x{at:X} has an unknown header ({block[0x1E]} classes, {frames} frames).");
        }

        int descriptorEnd = HeaderBytes + (int)descriptorBytes;
        long countsAt = descriptorEnd + ((long)frames * stride);
        if (countsAt + (Classes * 2) > block.Length)
        {
            throw new InvalidDataException($"Block 0x{at:X}'s frames run past the resource.");
        }

        Span<int> counts = stackalloc int[Classes];
        var tables = new ushort[Classes][];
        int tableAt = (int)countsAt + (Classes * 2);
        for (int c = 0; c < Classes; c++)
        {
            counts[c] = U16(block, (int)countsAt + (c * 2));
            tables[c] = new ushort[counts[c]];
            if (tableAt + (counts[c] * 2) > block.Length)
            {
                throw new InvalidDataException($"Block 0x{at:X}'s slot tables run past the resource.");
            }

            for (int i = 0; i < counts[c]; i++)
            {
                int slot = U16(block, tableAt + (i * 2));
                if (slot >= slots)
                {
                    throw new InvalidDataException($"Block 0x{at:X} names slot {slot}; the animation has {slots}.");
                }

                tables[c][i] = (ushort)slot;
            }

            tableAt += ((counts[c] + 3) & ~3) * 2;
        }

        if (tableAt != tablesEnd)
        {
            throw new InvalidDataException($"Block 0x{at:X}'s slot tables end at 0x{tableAt:X}, not at 0x{tablesEnd:X}.");
        }

        foreach (int unknown in (ReadOnlySpan<int>)[3, 6, 9])
        {
            if (counts[unknown] > 0)
            {
                throw new InvalidDataException($"Block 0x{at:X} uses channel class {unknown}, which is not known.");
            }
        }

        var values = new float[frames * slots];
        var filled = new bool[slots];
        int d = HeaderBytes;

        // Constants.
        for (int i = 0; i < counts[0]; i++, d += 12)
        {
            float x = F32(block, d), y = F32(block, d + 4), z = F32(block, d + 8);
            float w = MathF.Sqrt(MathF.Max(0, 1 - (x * x) - (y * y) - (z * z)));
            Fill(tables[0][i], [x, y, z, w]);
        }

        for (int i = 0; i < counts[1]; i++, d += 12)
        {
            Fill(tables[1][i], [F32(block, d), F32(block, d + 4), F32(block, d + 8)]);
        }

        for (int i = 0; i < counts[2]; i++, d += 4)
        {
            Fill(tables[2][i], [F32(block, d)]);
        }

        // Quantized per frame.
        var quantized = new (int Bits, float Step, float Offset)[counts[4]];
        int bitSum = 0;
        for (int i = 0; i < counts[4]; i++, d += 12)
        {
            int bits = (int)U32(block, d);
            if (bits > 32)
            {
                throw new InvalidDataException($"Block 0x{at:X} has a {bits}-bit channel.");
            }

            quantized[i] = (bits, F32(block, d + 4), F32(block, d + 8));
            bitSum += bits;
        }

        if (bitSum != bitsPerFrame)
        {
            throw new InvalidDataException($"Block 0x{at:X}'s channels take {bitSum} bits per frame; its header says {bitsPerFrame}.");
        }

        // Indexed: a table of values, and an index per frame.
        var indexed = new (int Bits, float[] Table)[counts[5]];
        for (int i = 0; i < counts[5]; i++)
        {
            int indexBits = (int)U32(block, d), valueBits = (int)U32(block, d + 4), words = (int)U32(block, d + 8);
            float step = F32(block, d + 12), offset = F32(block, d + 16);
            if (indexBits > 32 || valueBits is < 1 or > 32 || words < 0 || d + 20 + ((long)words * 4) > descriptorEnd)
            {
                throw new InvalidDataException($"Block 0x{at:X} has an indexed channel that does not fit.");
            }

            ReadOnlySpan<byte> lut = block.Slice(d + 20, words * 4);
            var table = new float[words * 32 / valueBits];
            for (int k = 0; k < table.Length; k++)
            {
                table[k] = offset + (Bits(lut, (long)k * valueBits, valueBits) * step);
            }

            indexed[i] = (indexBits, table);
            bitSum += indexBits;
            d += 20 + (words * 4);
        }

        if (bitSum > stride * 8)
        {
            throw new InvalidDataException($"Block 0x{at:X}'s channels take {bitSum} bits per frame; a frame has {stride * 8}.");
        }

        // Curves.
        var curves = new (ushort Slot, float[] Values)[counts[10]];
        for (int i = 0; i < counts[10]; i++)
        {
            int words = (int)U32(block, d);
            if (words < 4 || d + ((long)words * 4) > descriptorEnd)
            {
                throw new InvalidDataException($"Block 0x{at:X} has a curve channel that does not fit.");
            }

            curves[i] = (tables[10][i], Curve(block.Slice(d, words * 4), frames, at));
            d += words * 4;
        }

        if (d != descriptorEnd)
        {
            throw new InvalidDataException($"Block 0x{at:X}'s channel descriptors end at 0x{d:X}, not at 0x{descriptorEnd:X}.");
        }

        for (int f = 0; f < frames; f++)
        {
            ReadOnlySpan<byte> frame = block.Slice(descriptorEnd + (f * stride), stride);
            long bit = 0;
            for (int i = 0; i < quantized.Length; i++)
            {
                (int bits, float step, float offset) = quantized[i];
                values[(f * slots) + tables[4][i]] = offset + (Bits(frame, bit, bits) * step);
                bit += bits;
            }

            for (int i = 0; i < indexed.Length; i++)
            {
                (int bits, float[] table) = indexed[i];
                uint index = Bits(frame, bit, bits);
                bit += bits;
                if (index < table.Length)
                {
                    values[(f * slots) + tables[5][i]] = table[index];
                }
            }
        }

        MarkFilled(tables[4]);
        MarkFilled(tables[5]);
        foreach ((ushort slot, float[] curve) in curves)
        {
            for (int f = 0; f < frames; f++)
            {
                values[(f * slots) + slot] = curve[f];
            }

            filled[slot] = true;
        }

        // Quaternions: rebuild a component from the other three, then normalize. A component no
        // channel stores is the identity's (w 1, the others 0) before the rebuild: some tracks
        // store x and y, rebuild z and keep no w, and a w of 0 there turned the bone half round
        // (SKEL_Spine4 in a walk folded the body over).
        foreach (ushort slot in tables[7])
        {
            int base4 = slot & ~3, missing = slot & 3;
            if (!filled[base4 + 3] && missing != 3)
            {
                for (int f = 0; f < frames; f++)
                {
                    values[(f * slots) + base4 + 3] = 1;
                }
            }

            for (int f = 0; f < frames; f++)
            {
                Span<float> q = values.AsSpan((f * slots) + base4, 4);
                float sum = 0;
                for (int k = 0; k < 4; k++)
                {
                    sum += k == missing ? 0 : q[k] * q[k];
                }

                q[missing] = MathF.Sqrt(MathF.Max(0, 1 - sum));
                Normalize(q);
            }

            filled[base4] = filled[base4 + 1] = filled[base4 + 2] = filled[base4 + 3] = true;
        }

        foreach (ushort slot in tables[8])
        {
            int base4 = slot & ~3;
            for (int f = 0; f < frames; f++)
            {
                Normalize(values.AsSpan((f * slots) + base4, 4));
            }
        }

        return (values, filled, frames);

        void Fill(int slot, ReadOnlySpan<float> constant)
        {
            if (slot + constant.Length > slots)
            {
                throw new InvalidDataException($"Block 0x{at:X} names slot {slot} for {constant.Length} values; the animation has {slots}.");
            }

            for (int f = 0; f < frames; f++)
            {
                constant.CopyTo(values.AsSpan((f * slots) + slot));
            }

            for (int k = 0; k < constant.Length; k++)
            {
                filled[slot + k] = true;
            }
        }

        void MarkFilled(ushort[] table)
        {
            foreach (ushort slot in table)
            {
                filled[slot] = true;
            }
        }
    }

    private static void Normalize(Span<float> q)
    {
        float length = MathF.Sqrt((q[0] * q[0]) + (q[1] * q[1]) + (q[2] * q[2]) + (q[3] * q[3]));
        if (length > 1e-8f)
        {
            for (int k = 0; k < 4; k++)
            {
                q[k] /= length;
            }
        }
    }

    /// <summary>
    /// A class 10 curve. Header: u32 words in all, u8 offset bits, u8 anchor bits, u8 lane words,
    /// u8 0, f32 step, f32 offset. Then a prefix of per-superblock offsets and anchors and a unary
    /// width per group of eight frames, and at the end eight interleaved lanes of zigzag second
    /// differences. Each superblock of 64 frames starts at its anchor with zero velocity.
    /// </summary>
    internal static float[] Curve(ReadOnlySpan<byte> channel, int frames, int block)
    {
        int words = (int)U32(channel, 0);
        int offsetBits = channel[4], anchorBits = channel[5], laneWords = channel[6];
        float step = F32(channel, 8), offset = F32(channel, 12);
        int prefixWords = words - 4 - (8 * laneWords);
        if (offsetBits > 32 || anchorBits > 32 || prefixWords < 0)
        {
            throw new InvalidDataException($"Block 0x{block:X} has a curve with an unknown header.");
        }

        ReadOnlySpan<byte> prefix = channel.Slice(16, prefixWords * 4);
        ReadOnlySpan<byte> laneWordsData = channel.Slice(16 + (prefixWords * 4), laneWords * 8 * 4);
        int supers = (frames + 63) / 64, groups = (frames + 6) / 8;
        var anchors = new int[supers + 1];
        var starts = new long[supers];
        long bit = 0;
        for (int s = 0; s < supers; s++, bit += offsetBits)
        {
            starts[s] = Bits(prefix, bit, offsetBits); // where the superblock's deltas start in the lanes
        }

        for (int s = 0; s < supers; s++, bit += anchorBits)
        {
            anchors[s] = (int)Bits(prefix, bit, anchorBits);
        }

        var widths = new int[groups];
        long limit = prefix.Length * 8L;
        for (int g = 0; g < groups; g++)
        {
            int zeros = 0;
            while (bit < limit && Bits(prefix, bit, 1) == 0)
            {
                zeros++;
                bit++;
            }

            if (bit >= limit)
            {
                throw new InvalidDataException($"Block 0x{block:X} has a curve whose widths run out.");
            }

            bit++; // the closing one
            widths[g] = zeros;
        }

        // Lane L is word L of every eight, in order.
        var lanes = new byte[8][];
        for (int lane = 0; lane < 8; lane++)
        {
            lanes[lane] = new byte[laneWords * 4];
            for (int s = 0; s < laneWords; s++)
            {
                laneWordsData.Slice(((s * 8) + lane) * 4, 4).CopyTo(lanes[lane].AsSpan(s * 4));
            }
        }

        var deltas = new int[groups * 8];
        long laneBit = 0;
        for (int g = 0; g < groups; g++)
        {
            if (g % 8 == 0 && starts[g / 8] != laneBit)
            {
                throw new InvalidDataException($"Block 0x{block:X} has a curve whose superblock {g / 8} starts at lane bit {starts[g / 8]}, not {laneBit}.");
            }

            int width = widths[g];
            if (laneBit + width > laneWords * 32L)
            {
                throw new InvalidDataException($"Block 0x{block:X} has a curve whose lanes run out.");
            }

            for (int lane = 0; lane < 8; lane++)
            {
                uint value = Bits(lanes[lane], laneBit, width);
                deltas[(g * 8) + lane] = (int)(value >> 1) ^ -(int)(value & 1);
            }

            laneBit += width;
        }

        var curve = new float[frames];
        for (int s = 0; s < supers; s++)
        {
            int first = s * 64;
            int position = anchors[s], velocity = 0;
            curve[first] = offset + (position * step);
            for (int f = first + 1; f < Math.Min(frames, first + 64); f++)
            {
                velocity = unchecked(velocity + deltas[f - 1]);
                position = unchecked(position + velocity);
                curve[f] = offset + (position * step);
            }

            // The step past a full superblock must land on the next one's anchor.
            if (s + 1 < supers && unchecked(position + velocity + deltas[first + 63]) != anchors[s + 1])
            {
                throw new InvalidDataException($"Block 0x{block:X} has a curve that misses the anchor of superblock {s + 1}.");
            }
        }

        return curve;
    }

    /// <summary>Up to 32 bits from a bit position, lowest bit first; bits past the end read as 0.</summary>
    internal static uint Bits(ReadOnlySpan<byte> data, long position, int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++)
        {
            long at = position + i;
            long index = at >> 3;
            if (index < data.Length && ((data[(int)index] >> (int)(at & 7)) & 1) != 0)
            {
                value |= 1u << i;
            }
        }

        return value;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static int U16(ReadOnlySpan<byte> data, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static float F32(ReadOnlySpan<byte> data, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);
}
