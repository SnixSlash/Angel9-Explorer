// The BCPack decoder is a port of bcpack-rs by Ahmet Dedeler
// (https://github.com/Ahmet-Dedeler/bcpack-rs, commit 7b2b421, MIT OR Apache-2.0, used under MIT),
// whose entropy layer is Microsoft's silicon-rans (MIT). See THIRD-PARTY-NOTICES.md.

namespace Angel9.Formats.Textures.BcPack;

/// <summary>A decoded BCPack chunk: BC blocks in stream order, which is the texture's stored (tiled) order.</summary>
/// <param name="UnfittedBlocks">Blocks that depend on a table value not yet determined; their pixels may be off.</param>
public sealed record BcPackResult(byte[] Data, int UnfittedBlocks);

/// <summary>
/// Decodes Xbox Series BCPack, the rANS codec the console's decompression unit applies to BC1–BC7
/// texture data in <c>.ttpf</c> pools. BC1, BC3, BC4, BC5 and BC7 decode. BC6H blocks are rebuilt
/// too (<see cref="Bc6HRebuild"/>), but a chunk is returned only if none of its blocks depends on
/// the encoder's unknown preset tables.
/// </summary>
public static class BcPackDecoder
{
    /// <summary>Largest chunk this decoder accepts, unpacked.</summary>
    public const int MaxUnpackedBytes = 256 << 20;

    /// <summary>
    /// True if any chunk of the mode decodes. BC6H chunks decode only when none of their blocks
    /// depends on the encoder's preset tables, which are not known; no chunk of the game is like that.
    /// </summary>
    public static bool CanRebuild(BcPackMode mode) => mode != BcPackMode.Bc6H;

    /// <summary>The mode of a pool chunk codec (1, 3, 4, 5, 6 or 7), or null.</summary>
    public static BcPackMode? ModeOfPoolCodec(int codec) => BcPackFormat.FromPoolCodec(codec);

    /// <summary>Decodes a chunk to its <paramref name="unpackedLength"/> bytes of BC blocks.</summary>
    /// <param name="length">How many bytes of <paramref name="chunk"/> are the chunk; trailing zeros are allowed.</param>
    /// <exception cref="InvalidDataException">The stream does not decode.</exception>
    /// <exception cref="NotSupportedException">BC6H, whose blocks cannot be rebuilt yet.</exception>
    public static BcPackResult Decode(BcPackMode mode, byte[] chunk, int length, int unpackedLength)
    {
        int blockBytes = BcPackFormat.BlockBytes(mode);
        if (unpackedLength <= 0 || unpackedLength > MaxUnpackedBytes || unpackedLength % blockBytes != 0)
        {
            throw new InvalidDataException($"{unpackedLength:N0} bytes is not a whole number of {mode} blocks.");
        }

        LaneOutput lanes = RansDecoder.DecodeSlice(chunk, length, BcPackFormat.AlphabetBits(mode), unpackedLength / 8);
        (byte[] blocks, int unfitted) = mode switch
        {
            BcPackMode.Bc1 => Bc1Rebuild.Assemble(lanes, Bc1Window.Default, Bc1QuadTable.Default),
            BcPackMode.Bc6H => Bc6HRebuild.Assemble(lanes, Bc6HPresets.Unknown),
            BcPackMode.Bc7 => Bc7(lanes),
            _ => BcnRebuild.Assemble(lanes, BcnTables.For(mode)),
        };

        if (mode == BcPackMode.Bc6H && unfitted > 0)
        {
            // Better nothing than wrong colours: nearly every block of real chunks is affected.
            int blockCount = unpackedLength / blockBytes;
            throw new NotSupportedException(
                $"This level is compressed with Xbox BCPack BC6H. Its blocks are rebuilt, but {100.0 * unfitted / blockCount:0}% of them "
                + "start from preset values the console's encoder keeps, which are not known yet.");
        }

        return new BcPackResult(blocks, unfitted);

        static (byte[], int) Bc7(LaneOutput lanes)
        {
            (byte[] blocks, int unfitted, _) = Bc7Rebuild.Assemble(lanes, Bc7Tables.Default);
            return (blocks, unfitted);
        }
    }
}
