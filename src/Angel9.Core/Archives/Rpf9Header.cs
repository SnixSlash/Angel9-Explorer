using System.Buffers.Binary;

namespace Angel9.Core.Archives;

/// <summary>
/// The readable start of an RPF9 archive. Only fields that independent sources agree on
/// are modelled, and none has been checked against real files yet; see docs/format-notes.md.
/// </summary>
/// <param name="DataOffset">
/// Reported: byte length of the header and index region. Payload data starts here.
/// </param>
public readonly record struct Rpf9Header(uint DataOffset)
{
    /// <summary>Number of bytes <see cref="TryRead"/> needs.</summary>
    public const int Size = 8;

    /// <summary>On-disk magic: the ASCII bytes "9FPR" (0x52504639 as a little-endian u32).</summary>
    public static ReadOnlySpan<byte> Magic => "9FPR"u8;

    public static bool HasMagic(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    public static bool TryRead(ReadOnlySpan<byte> data, out Rpf9Header header)
    {
        if (data.Length < Size || !HasMagic(data))
        {
            header = default;
            return false;
        }

        header = new Rpf9Header(BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
        return true;
    }
}
