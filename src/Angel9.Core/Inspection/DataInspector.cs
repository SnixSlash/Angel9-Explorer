using System.Buffers.Binary;
using System.Globalization;

namespace Angel9.Core.Inspection;

/// <param name="Value">Null when there are not enough bytes for the type.</param>
public sealed record InspectedValue(string Type, string? Value);

/// <summary>Reads the bytes at a position as each common number type, for a hex view's side panel.</summary>
public static class DataInspector
{
    /// <summary>The most bytes <see cref="Inspect"/> looks at.</summary>
    public const int MaxBytes = 8;

    /// <summary>Interprets the start of <paramref name="data"/>. Numbers are written without grouping, in invariant form.</summary>
    public static IReadOnlyList<InspectedValue> Inspect(ReadOnlySpan<byte> data, bool bigEndian = false)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        var values = new List<InspectedValue>(12)
        {
            new("Int8", data.Length >= 1 ? ((sbyte)data[0]).ToString(invariant) : null),
            new("UInt8", data.Length >= 1 ? WithHex(data[0], data[0].ToString(invariant), 2) : null),
            new("Int16", data.Length >= 2 ? ((short)U16(data, bigEndian)).ToString(invariant) : null),
            new("UInt16", data.Length >= 2 ? WithHex(U16(data, bigEndian), U16(data, bigEndian).ToString(invariant), 4) : null),
            new("Int32", data.Length >= 4 ? ((int)U32(data, bigEndian)).ToString(invariant) : null),
            new("UInt32", data.Length >= 4 ? WithHex(U32(data, bigEndian), U32(data, bigEndian).ToString(invariant), 8) : null),
            new("Int64", data.Length >= 8 ? ((long)U64(data, bigEndian)).ToString(invariant) : null),
            new("UInt64", data.Length >= 8 ? WithHex(U64(data, bigEndian), U64(data, bigEndian).ToString(invariant), 16) : null),
            new("Float16", data.Length >= 2 ? BitConverter.UInt16BitsToHalf(U16(data, bigEndian)).ToString(invariant) : null),
            new("Float32", data.Length >= 4 ? BitConverter.UInt32BitsToSingle(U32(data, bigEndian)).ToString(invariant) : null),
            new("Float64", data.Length >= 8 ? BitConverter.UInt64BitsToDouble(U64(data, bigEndian)).ToString(invariant) : null),
            new("Binary", data.Length >= 1 ? Convert.ToString(data[0], 2).PadLeft(8, '0') : null),
        };
        return values;
    }

    private static ushort U16(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);

    private static uint U32(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static ulong U64(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(data) : BinaryPrimitives.ReadUInt64LittleEndian(data);

    private static string WithHex(ulong value, string text, int digits) =>
        $"{text} (0x{value.ToString("X" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)})";
}
