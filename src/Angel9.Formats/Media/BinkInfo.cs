using System.Buffers.Binary;
using Angel9.Core.Archives;

namespace Angel9.Formats.Media;

/// <summary>What a Bink 2 header says: size, frames, resolution and frame rate. The video itself cannot be decoded here.</summary>
public sealed record BinkInfo(char Revision, long FileSize, int Frames, int Width, int Height, int RateNumerator, int RateDenominator)
{
    public double FramesPerSecond => RateDenominator > 0 ? RateNumerator / (double)RateDenominator : 0;

    public TimeSpan Duration => FramesPerSecond > 0 ? TimeSpan.FromSeconds(Frames / FramesPerSecond) : TimeSpan.Zero;

    public static BinkInfo? TryRead(ReadOnlySpan<byte> head)
    {
        if (head.Length < 36 || !StoredMedia.IsBink2(head))
        {
            return null;
        }

        return new BinkInfo(
            (char)head[3],
            BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) + 8L,
            (int)BinaryPrimitives.ReadUInt32LittleEndian(head[8..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(head[20..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(head[24..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(head[28..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(head[32..]));
    }
}
