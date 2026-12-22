using System.Buffers.Binary;
using System.Text;

namespace Angel9.Formats.Metadata;

/// <summary>
/// Localised text tables inside metadata resources. As PercyStar reports it (unverified): the
/// first block's type is 0xA8478889; it holds 16-byte rows whose u64 at +8 points (block
/// number in the low 20 bits, offset above) into a string block of type 0x10, where each
/// string runs to a NUL. Rows may repeat or be empty.
/// </summary>
public static class TextTable
{
    public const uint RowsType = 0xA8478889;

    public static bool IsTextTable(MetaDocument document) =>
        document.Blocks.Count > 0 && document.Blocks[0].Type == RowsType;

    /// <summary>
    /// The block that maps each string's label to its row: a hash map in groups of 16 control
    /// bytes (0x80 for an empty slot, else the key's low 7 bits) and 16 entries of 16 bytes
    /// (u32 key, u32 0, u8 1, then the row as a u32 at +11). The key is the joaat of the label
    /// (checked on the game: joaat("radio_flash_fm") gives "Flash FM").
    /// </summary>
    public const uint KeysType = 0x101;

    /// <summary>The table's strings by the joaat of their labels, or null if it is not a text table or has no key block.</summary>
    public static Dictionary<uint, string>? TryReadKeyed(MetaDocument document)
    {
        if (TryRead(document) is not { } strings || document.Blocks.FirstOrDefault(b => b.Type == KeysType) is not { } keys)
        {
            return null;
        }

        var map = new Dictionary<uint, string>();
        ReadOnlySpan<byte> span = keys.Data.Span;
        for (int group = 0; group + 272 <= span.Length; group += 272)
        {
            for (int slot = 0; slot < 16; slot++)
            {
                if (span[group + slot] >= 0x80)
                {
                    continue;
                }

                ReadOnlySpan<byte> entry = span.Slice(group + 16 + (slot * 16), 16);
                uint key = BinaryPrimitives.ReadUInt32LittleEndian(entry);
                int row = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[11..]);
                if (row >= 0 && row < strings.Count)
                {
                    map.TryAdd(key, strings[row]);
                }
            }
        }

        return map;
    }

    /// <summary>The table's strings in row order, or null if it is not a text table or a row does not resolve.</summary>
    public static IReadOnlyList<string>? TryRead(MetaDocument document)
    {
        if (!IsTextTable(document) || document.Blocks[0].Data.Length % 16 != 0)
        {
            return null;
        }

        ReadOnlySpan<byte> rows = document.Blocks[0].Data.Span;
        var strings = new List<string>(rows.Length / 16);
        var decoder = new UTF8Encoding(false, throwOnInvalidBytes: true);
        for (int row = 0; row < rows.Length; row += 16)
        {
            ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(rows[(row + 8)..]);
            if (document.Resolve(pointer) is not { } target || target.Block.Type != MetaTypes.StringHeap)
            {
                return null;
            }

            ReadOnlySpan<byte> text = target.Block.Data.Span[target.Offset..];
            int end = text.IndexOf((byte)0);
            try
            {
                strings.Add(decoder.GetString(end >= 0 ? text[..end] : text));
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        return strings;
    }
}
