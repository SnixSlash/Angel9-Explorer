using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core.Hashing;
using Angel9.Formats.Animation;

namespace Angel9.Tests;

/// <summary>One channel of a synthetic animation block: how one or more float slots are stored.</summary>
internal abstract record SyntheticChannel(int Class, int Slot);

/// <summary>Class 0: a constant quaternion (x, y, z stored; w rebuilt, so w must be ≥ 0).</summary>
internal sealed record ConstantQuaternion(int Slot, Quaternion Value) : SyntheticChannel(0, Slot);

/// <summary>Class 1: a constant vector.</summary>
internal sealed record ConstantVector(int Slot, Vector3 Value) : SyntheticChannel(1, Slot);

/// <summary>Class 2: a constant float.</summary>
internal sealed record ConstantFloat(int Slot, float Value) : SyntheticChannel(2, Slot);

/// <summary>Class 4: per frame, <paramref name="Bits"/> bits times a step plus an offset.</summary>
internal sealed record Quantized(int Slot, int[] Steps, int Bits, float Step, float Offset) : SyntheticChannel(4, Slot);

/// <summary>Class 5: per frame an index into a table of values.</summary>
internal sealed record Indexed(int Slot, int[] Indices, int IndexBits, int[] Table, int ValueBits, float Step, float Offset) : SyntheticChannel(5, Slot);

/// <summary>Class 7: rebuild component <c>Slot &amp; 3</c> of the quaternion from the other three.</summary>
internal sealed record Rebuild(int Slot) : SyntheticChannel(7, Slot);

/// <summary>Class 8: normalize the quaternion.</summary>
internal sealed record Normalize(int Slot) : SyntheticChannel(8, Slot);

/// <summary>Class 10: a curve of integers, stored as second differences in superblocks of 64 frames.</summary>
internal sealed record Curve(int Slot, int[] Values, float Step, float Offset) : SyntheticChannel(10, Slot);

/// <summary>Class 10 with its bytes given as they are (to damage them).</summary>
internal sealed record RawCurve(int Slot, byte[] Bytes) : SyntheticChannel(10, Slot);

/// <summary>A channel of a class nothing is known about (3, 6 or 9): counted, with no descriptor.</summary>
internal sealed record UnknownClass(int Class, int Slot) : SyntheticChannel(Class, Slot);

/// <summary>A synthetic animation: tracks and one or more blocks of channels.</summary>
internal sealed record SyntheticAnimation(string Name, int Frames, float Duration, AnimationTrack[] Tracks, SyntheticChannel[][] Blocks)
{
    /// <summary>Frames per block; each block after the first repeats the previous one's last frame.</summary>
    public int FramesPerBlock { get; init; }
}

/// <summary>A clip playing parts of animations.</summary>
internal sealed record SyntheticClip(string Name, float Duration, (int Animation, float Start, float End, float Rate)[] Parts);

/// <summary>Builds clip dictionaries the way anim.rpf lays them out, and their channel encodings.</summary>
internal static class AnimationTestData
{
    public const uint Signature = 0x53CFF39F;

    /// <summary>A clip dictionary resource.</summary>
    public static (byte[] System, byte[] Graphics) Dictionary(string name, SyntheticAnimation[] animations, SyntheticClip[] clips, int buckets = 3)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(0x90);
        int pageMap = w.Alloc(0x20);
        w.Pointer(root + 0x08, pageMap);
        w.Pointer(root + 0x38, w.String(name));
        w.U16(root + 0x40, name.Length);
        w.U16(root + 0x42, name.Length + 1);
        int bucketArray = w.Alloc(buckets * 8);
        w.Pointer(root + 0x48, bucketArray);
        w.U32(root + 0x50, (uint)buckets);
        w.U32(root + 0x68, Joaat.HashName(name));

        int[] animationAt = [.. animations.Select(a => WriteAnimation(w, a))];
        var lastInBucket = new int[buckets];
        for (int c = 0; c < clips.Length; c++)
        {
            SyntheticClip clip = clips[c];
            uint key = Joaat.HashName(clip.Name);
            int clipAt = w.Alloc(0x90);
            w.U32(clipAt + 0x10, 1);
            w.U32(clipAt + 0x20, 2);
            w.Pointer(clipAt + 0x28, w.String($"pack:/{clip.Name}.clip"));
            w.U32(clipAt + 0x58, key);
            w.F32(clipAt + 0x78, clip.Duration);
            int holder = w.Alloc(0x20);
            int parts = w.Alloc(clip.Parts.Length * 0x38);
            w.Pointer(holder, parts);
            w.U16(holder + 8, clip.Parts.Length);
            w.U16(holder + 10, clip.Parts.Length);
            w.F32(holder + 0x10, clip.Duration);
            w.Pointer(clipAt + 0x68, holder);
            for (int p = 0; p < clip.Parts.Length; p++)
            {
                (int animation, float start, float end, float rate) = clip.Parts[p];
                int part = parts + (p * 0x38);
                w.Pointer(part, animationAt[animation]);
                w.F32(part + 0x28, start);
                w.F32(part + 0x2C, end);
                w.F32(part + 0x30, rate);
            }

            int node = w.Alloc(0x18);
            w.U32(node, key);
            w.Pointer(node + 8, clipAt);
            int bucket = c % buckets;
            if (lastInBucket[bucket] == 0)
            {
                w.Pointer(bucketArray + (bucket * 8), node);
            }
            else
            {
                w.Pointer(lastInBucket[bucket] + 0x10, node);
            }

            lastInBucket[bucket] = node;
        }

        return w.Finish(pageMap);
    }

    private static int WriteAnimation(ResourceWriter w, SyntheticAnimation animation)
    {
        int at = w.Alloc(0x70);
        w.U16(at + 0x20, 0x150);
        w.U16(at + 0x24, animation.Frames);
        w.U16(at + 0x26, animation.FramesPerBlock > 0 ? animation.FramesPerBlock : animation.Frames);
        w.F32(at + 0x28, animation.Duration);
        w.Pointer(at + 0x30, w.String($"pack:/{animation.Name}.anim"));
        int tracks = w.Alloc(Math.Max(1, animation.Tracks.Length) * 12);
        for (int t = 0; t < animation.Tracks.Length; t++)
        {
            w.U32(tracks + (t * 12), animation.Tracks[t].Bone);
            w.U32(tracks + (t * 12) + 4, animation.Tracks[t].Type);
            w.U32(tracks + (t * 12) + 8, (uint)animation.Tracks[t].Format);
        }

        w.Pointer(at + 0x60, tracks);
        w.U16(at + 0x68, animation.Tracks.Length);
        int blockList = w.Alloc(animation.Blocks.Length * 8);
        w.Pointer(at + 0x50, blockList);
        w.U16(at + 0x58, animation.Blocks.Length);
        int framesPerBlock = animation.FramesPerBlock > 0 ? animation.FramesPerBlock : animation.Frames;
        for (int b = 0; b < animation.Blocks.Length; b++)
        {
            int first = b * (framesPerBlock - 1);
            int frames = Math.Min(framesPerBlock, animation.Frames - first);
            byte[] block = Block(animation.Blocks[b], frames);
            int blockAt = w.Alloc(block.Length);
            block.CopyTo(w.System(blockAt, block.Length));
            w.Pointer(blockList + (b * 8), blockAt);
        }

        return at;
    }

    /// <summary>One block (crAnimSequence) holding the channels for <paramref name="frames"/> frames.</summary>
    public static byte[] Block(SyntheticChannel[] channels, int frames)
    {
        var descriptors = new MemoryStream();
        void U32(uint v) => descriptors.Write(BitConverter.GetBytes(v));
        void F32(float v) => descriptors.Write(BitConverter.GetBytes(v));

        foreach (ConstantQuaternion c in channels.OfType<ConstantQuaternion>())
        {
            F32(c.Value.X);
            F32(c.Value.Y);
            F32(c.Value.Z);
        }

        foreach (ConstantVector c in channels.OfType<ConstantVector>())
        {
            F32(c.Value.X);
            F32(c.Value.Y);
            F32(c.Value.Z);
        }

        foreach (ConstantFloat c in channels.OfType<ConstantFloat>())
        {
            F32(c.Value);
        }

        Quantized[] quantized = [.. channels.OfType<Quantized>()];
        foreach (Quantized c in quantized)
        {
            U32((uint)c.Bits);
            F32(c.Step);
            F32(c.Offset);
        }

        Indexed[] indexed = [.. channels.OfType<Indexed>()];
        foreach (Indexed c in indexed)
        {
            int words = ((c.Table.Length * c.ValueBits) + 31) / 32;
            U32((uint)c.IndexBits);
            U32((uint)c.ValueBits);
            U32((uint)words);
            F32(c.Step);
            F32(c.Offset);
            var lut = new byte[words * 4];
            for (int k = 0; k < c.Table.Length; k++)
            {
                PutBits(lut, (long)k * c.ValueBits, c.ValueBits, (uint)c.Table[k]);
            }

            descriptors.Write(lut);
        }

        foreach (SyntheticChannel c in channels.Where(c => c.Class == 10))
        {
            descriptors.Write(c is Curve curve ? EncodeCurve(curve.Values, curve.Step, curve.Offset) : ((RawCurve)c).Bytes);
        }

        int bitsPerFrame = quantized.Sum(c => c.Bits);
        int indexBits = indexed.Sum(c => c.IndexBits);
        int stride = (bitsPerFrame + indexBits + 7) / 8;
        var bitstream = new byte[frames * stride];
        for (int f = 0; f < frames; f++)
        {
            long bit = (long)f * stride * 8;
            foreach (Quantized c in quantized)
            {
                PutBits(bitstream, bit, c.Bits, (uint)c.Steps[f]);
                bit += c.Bits;
            }

            foreach (Indexed c in indexed)
            {
                PutBits(bitstream, bit, c.IndexBits, (uint)c.Indices[f]);
                bit += c.IndexBits;
            }
        }

        // Counts per class, then each class's slots, padded to four.
        var counts = new int[11];
        foreach (SyntheticChannel c in channels)
        {
            counts[c.Class]++;
        }

        var tables = new MemoryStream();
        foreach (int count in counts)
        {
            tables.Write(BitConverter.GetBytes((ushort)count));
        }

        for (int k = 0; k < 11; k++)
        {
            SyntheticChannel[] ofClass = [.. channels.Where(c => c.Class == k)];
            foreach (SyntheticChannel c in ofClass)
            {
                tables.Write(BitConverter.GetBytes((ushort)c.Slot));
            }

            for (int pad = ofClass.Length; pad % 4 != 0; pad++)
            {
                tables.Write(BitConverter.GetBytes((ushort)0));
            }
        }

        byte[] body = [.. descriptors.ToArray(), .. bitstream, .. tables.ToArray()];
        var block = new byte[0x20 + body.Length];
        body.CopyTo(block, 0x20);
        Span<byte> h = block;
        BinaryPrimitives.WriteUInt32LittleEndian(h, Signature);
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x04..], (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x0C..], (uint)descriptors.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x10..], (uint)block.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[0x16..], (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(h[0x18..], (ushort)stride);
        BinaryPrimitives.WriteUInt16LittleEndian(h[0x1C..], (ushort)bitsPerFrame);
        h[0x1E] = 11;
        return block;
    }

    /// <summary>
    /// A class 10 curve: per superblock of 64 frames an anchor and where its deltas start; per
    /// group of 8 frames a width in unary; the zigzag second differences in 8 interleaved lanes.
    /// </summary>
    public static byte[] EncodeCurve(int[] values, float step, float offset)
    {
        int frames = values.Length;
        int supers = (frames + 63) / 64, groups = (frames + 6) / 8;
        var deltas = new uint[groups * 8];
        for (int t = 1; t < frames; t++)
        {
            int previous = (t - 1) % 64 == 0 ? 0 : values[t - 1] - values[t - 2];
            int d = (values[t] - values[t - 1]) - previous;
            deltas[t - 1] = (uint)((d << 1) ^ (d >> 31));
        }

        var widths = new int[groups];
        for (int g = 0; g < groups; g++)
        {
            uint largest = 0;
            for (int k = 0; k < 8; k++)
            {
                largest = Math.Max(largest, deltas[(g * 8) + k]);
            }

            widths[g] = largest == 0 ? 0 : 32 - BitOperations.LeadingZeroCount(largest);
        }

        var starts = new long[supers];
        long laneBits = 0;
        for (int g = 0; g < groups; g++)
        {
            if (g % 8 == 0)
            {
                starts[g / 8] = laneBits;
            }

            laneBits += widths[g];
        }

        int offsetBits = Math.Max(1, 64 - BitOperations.LeadingZeroCount((ulong)Math.Max(1, starts.Max())));
        int anchorBits = values.Any(v => v < 0) ? 32 : Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(1, values.Max())));
        int laneWords = (int)Math.Max(1, (laneBits + 31) / 32);
        var lanes = new byte[8][];
        for (int lane = 0; lane < 8; lane++)
        {
            lanes[lane] = new byte[laneWords * 4];
        }

        long at = 0;
        for (int g = 0; g < groups; g++)
        {
            for (int lane = 0; lane < 8; lane++)
            {
                PutBits(lanes[lane], at, widths[g], deltas[(g * 8) + lane]);
            }

            at += widths[g];
        }

        long prefixBits = (supers * (long)(offsetBits + anchorBits)) + widths.Sum(w => w + 1L);
        int prefixWords = (int)((prefixBits + 31) / 32);
        var prefix = new byte[prefixWords * 4];
        long bit = 0;
        foreach (long start in starts)
        {
            PutBits(prefix, bit, offsetBits, (uint)start);
            bit += offsetBits;
        }

        for (int s = 0; s < supers; s++)
        {
            PutBits(prefix, bit, anchorBits, (uint)values[s * 64]);
            bit += anchorBits;
        }

        foreach (int width in widths)
        {
            bit += width; // zeros
            PutBits(prefix, bit, 1, 1);
            bit++;
        }

        int words = 4 + prefixWords + (8 * laneWords);
        var channel = new byte[words * 4];
        Span<byte> c = channel;
        BinaryPrimitives.WriteUInt32LittleEndian(c, (uint)words);
        c[4] = (byte)offsetBits;
        c[5] = (byte)anchorBits;
        c[6] = (byte)laneWords;
        BinaryPrimitives.WriteSingleLittleEndian(c[8..], step);
        BinaryPrimitives.WriteSingleLittleEndian(c[12..], offset);
        prefix.CopyTo(channel, 16);
        for (int s = 0; s < laneWords; s++)
        {
            for (int lane = 0; lane < 8; lane++)
            {
                lanes[lane].AsSpan(s * 4, 4).CopyTo(channel.AsSpan(16 + (prefixWords * 4) + (((s * 8) + lane) * 4)));
            }
        }

        return channel;
    }

    /// <summary>Writes the low <paramref name="count"/> bits of a value at a bit position, lowest first.</summary>
    public static void PutBits(byte[] data, long position, int count, uint value)
    {
        for (int i = 0; i < count; i++)
        {
            if (((value >> i) & 1) != 0)
            {
                long at = position + i;
                data[at >> 3] |= (byte)(1 << (int)(at & 7));
            }
        }
    }

    public static AnimationTrack Rotation(string bone) => new(Joaat.HashName(bone), TrackTypes.BoneRotation, TrackFormat.Quaternion);

    public static AnimationTrack Translation(string bone) => new(Joaat.HashName(bone), TrackTypes.BoneTranslation, TrackFormat.Vector3);
}
