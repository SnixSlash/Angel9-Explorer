using System.Buffers.Binary;
using System.Text;

namespace Angel9.Formats.Resources;

/// <summary>
/// A resource's two parts, decoded: the system part (structures, addressed by pointers from
/// 0x50000000) and the graphics part (pixel and vertex data, from 0x60000000). Pointers map
/// to offsets by subtracting the base, as all three reference tools do (reported, unverified).
/// </summary>
public sealed class ResourceData
{
    public const ulong SystemBase = 0x5000_0000;
    public const ulong GraphicsBase = 0x6000_0000;

    // The highest pointers other tools accept in each part.
    private const ulong SystemLimit = 0x5800_0000;
    private const ulong GraphicsLimit = 0x7000_0000;

    public ResourceData(byte[] system, byte[] graphics, IReadOnlyList<string>? notes = null)
        : this((ReadOnlyMemory<byte>)system, graphics, notes)
    {
    }

    /// <summary>Wraps parts held elsewhere, such as a reader's reused buffers, without copying them.</summary>
    public ResourceData(ReadOnlyMemory<byte> system, ReadOnlyMemory<byte> graphics, IReadOnlyList<string>? notes = null)
    {
        System = system;
        Graphics = graphics;
        Notes = notes ?? [];
    }

    public ReadOnlyMemory<byte> System { get; }

    public ReadOnlyMemory<byte> Graphics { get; }

    /// <summary>Anything odd found while putting the resource together.</summary>
    public IReadOnlyList<string> Notes { get; }

    public static bool IsSystemPointer(ulong value) => value is >= SystemBase and < SystemLimit;

    public static bool IsGraphicsPointer(ulong value) => value is >= GraphicsBase and < GraphicsLimit;

    /// <summary>The system offset a pointer refers to, checked to leave <paramref name="size"/> bytes.</summary>
    /// <exception cref="InvalidDataException">Not a system pointer, or out of range.</exception>
    public int SystemOffset(ulong pointer, int size = 1)
    {
        if (!IsSystemPointer(pointer))
        {
            throw new InvalidDataException($"0x{pointer:X} is not a system pointer.");
        }

        long offset = (long)(pointer - SystemBase);
        CheckSystem(offset, size);
        return (int)offset;
    }

    public long GraphicsOffset(ulong pointer)
    {
        if (!IsGraphicsPointer(pointer))
        {
            throw new InvalidDataException($"0x{pointer:X} is not a graphics pointer.");
        }

        return (long)(pointer - GraphicsBase);
    }

    public byte U8(long offset) => Span(offset, 1)[0];

    public ushort U16(long offset) => BinaryPrimitives.ReadUInt16LittleEndian(Span(offset, 2));

    public uint U32(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(Span(offset, 4));

    public ulong U64(long offset) => BinaryPrimitives.ReadUInt64LittleEndian(Span(offset, 8));

    public float F32(long offset) => BinaryPrimitives.ReadSingleLittleEndian(Span(offset, 4));

    /// <summary>The system offset that the pointer stored at <paramref name="offset"/> refers to.</summary>
    public int Pointer(long offset, int size = 1) => SystemOffset(U64(offset), size);

    /// <summary>Reads a NUL-terminated UTF-8 string of at most <paramref name="maxLength"/> bytes.</summary>
    /// <exception cref="InvalidDataException">No terminator, not UTF-8, or control characters.</exception>
    public string CString(long offset, int maxLength = 1024)
    {
        CheckSystem(offset, 1);
        ReadOnlySpan<byte> rest = System.Span[(int)offset..];
        rest = rest[..Math.Min(rest.Length, maxLength)];
        int end = rest.IndexOf((byte)0);
        if (end <= 0)
        {
            throw new InvalidDataException($"No string at system offset 0x{offset:X}.");
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(rest[..end]);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException($"The string at system offset 0x{offset:X} is not UTF-8.");
        }

        if (text.Any(char.IsControl))
        {
            throw new InvalidDataException($"The string at system offset 0x{offset:X} has control characters.");
        }

        return text;
    }

    private ReadOnlySpan<byte> Span(long offset, int size)
    {
        CheckSystem(offset, size);
        return System.Span.Slice((int)offset, size);
    }

    private void CheckSystem(long offset, int size)
    {
        if (offset < 0 || size < 0 || offset > System.Length - size)
        {
            throw new InvalidDataException($"System offset 0x{offset:X} (+{size}) is outside the {System.Length}-byte system part.");
        }
    }
}
