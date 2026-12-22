using System.Text;

namespace Angel9.Formats.Search;

/// <summary>
/// Items of one kind from one source (an archive's entries, the pools' textures, a world's map
/// files), held for fast substring search: every item's text, lower-cased UTF-8, in one buffer
/// with a newline after each, so a word is found in all of them with one vectorised scan. An
/// item's text is its name, then optionally a tab and more words to match (a clip's dictionary).
/// Each item keeps two numbers whose meaning depends on <see cref="Kind"/> (see
/// <see cref="SearchKind"/>) and, where it has one, a hash (joaat or asset key) to find it by.
/// Immutable once built; thread-safe to search.
/// </summary>
public sealed class SearchSegment
{
    /// <summary>About this much text per unit of parallel work.</summary>
    internal const int ChunkBytes = 96 * 1024;

    private readonly byte[] _text;
    private readonly int[] _starts;
    private readonly DisplayText? _display;
    private readonly long[] _refs;
    private readonly int[] _infos;
    private readonly ulong[]? _hashes;

    /// <summary>The items whose own text differs from the lower-cased one (upper case, some accents), with that text.</summary>
    /// <param name="Items">Ascending item numbers.</param>
    /// <param name="Starts">Where each one's text starts in <paramref name="Text"/>, and a last end.</param>
    internal sealed record DisplayText(int[] Items, byte[] Text, int[] Starts);

    internal SearchSegment(SearchKind kind, string source, IReadOnlyList<string> sources, byte[] text, int[] starts, DisplayText? display, long[] refs, int[] infos, ulong[]? hashes)
    {
        Kind = kind;
        Source = source;
        Sources = sources;
        _text = text;
        _starts = starts;
        _display = display;
        _refs = refs;
        _infos = infos;
        _hashes = hashes;
        Chunks = MakeChunks(starts);
        _initials = new byte[starts.Length - 1];
        for (int i = 0; i < _initials.Length; i++)
        {
            _initials[i] = text[starts[i]];
        }
    }

    // Each item's first byte: a typed letter finds the names starting with it without a text scan.
    private readonly byte[] _initials;

    internal ReadOnlySpan<byte> Initials => _initials;

    public SearchKind Kind { get; }

    /// <summary>Where the items come from: an archive's path, or a name such as "pools".</summary>
    public string Source { get; }

    /// <summary>More places items refer to by number (the pools, for pool textures).</summary>
    public IReadOnlyList<string> Sources { get; }

    public int Count => _starts.Length - 1;

    /// <summary>Bytes held, roughly.</summary>
    public long Bytes => _text.LongLength + (_starts.LongLength * 4) + _initials.LongLength
        + (_display is { } display ? display.Text.LongLength + ((display.Items.LongLength + display.Starts.LongLength) * 4) : 0)
        + (_refs.LongLength * 8) + (_infos.LongLength * 4) + ((_hashes?.LongLength ?? 0) * 8);

    internal ReadOnlySpan<byte> Text => _text;

    internal ReadOnlySpan<int> Starts => _starts;

    internal ReadOnlySpan<ulong> Hashes => _hashes;

    internal bool HasHashes => _hashes is not null;

    /// <summary>Item ranges of about <see cref="ChunkBytes"/> of text, as [first, end).</summary>
    internal (int First, int End)[] Chunks { get; }

    public long RefAt(int item) => _refs[item];

    public int InfoAt(int item) => _infos[item];

    public ulong HashAt(int item) => _hashes is null ? 0 : _hashes[item];

    /// <summary>The item's name as shown (in its own case).</summary>
    public string NameAt(int item) => Part(item, extra: false);

    /// <summary>The words after the name, or an empty string.</summary>
    public string ExtraAt(int item) => Part(item, extra: true);

    /// <summary>The item's lower-cased search text (name, tab, extra), without the newline.</summary>
    internal ReadOnlySpan<byte> SearchText(int item) => _text.AsSpan(_starts[item], _starts[item + 1] - _starts[item] - 1);

    private string Part(int item, bool extra)
    {
        int own = _display is null ? -1 : Array.BinarySearch(_display.Items, item);
        ReadOnlySpan<byte> text = own < 0
            ? _text.AsSpan(_starts[item], _starts[item + 1] - _starts[item] - 1)
            : _display!.Text.AsSpan(_display.Starts[own], _display.Starts[own + 1] - _display.Starts[own] - 1);
        int tab = text.IndexOf((byte)'\t');
        if (extra)
        {
            return tab < 0 ? string.Empty : Encoding.UTF8.GetString(text[(tab + 1)..]);
        }

        return Encoding.UTF8.GetString(tab < 0 ? text : text[..tab]);
    }

    /// <summary>An entry's file kind, content kind and category in one number.</summary>
    public static int PackEntry(Core.FileKind kind, Core.ContentKind content, Core.EntryCategory category) =>
        (byte)kind | ((byte)content << 8) | ((byte)category << 16);

    public static (Core.FileKind Kind, Core.ContentKind Content, Core.EntryCategory Category) UnpackEntry(int info) =>
        ((Core.FileKind)(byte)info, (Core.ContentKind)(byte)(info >> 8), (Core.EntryCategory)(byte)(info >> 16));

    private static (int, int)[] MakeChunks(int[] starts)
    {
        int count = starts.Length - 1;
        var chunks = new List<(int, int)>();
        int first = 0;
        while (first < count)
        {
            // The first item whose start is a chunk's worth of text further on.
            int target = starts[first] + ChunkBytes;
            int end = Array.BinarySearch(starts, first + 1, count - first, target);
            end = end >= 0 ? end : ~end;
            end = Math.Clamp(end, first + 1, count);
            chunks.Add((first, end));
            first = end;
        }

        return [.. chunks];
    }

    // ---- Cache ----

    private const uint Magic = 0x52533945; // "E9SR"

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Magic);
        writer.Write((byte)Kind);
        writer.Write(Source);
        writer.Write(Sources.Count);
        foreach (string source in Sources)
        {
            writer.Write(source);
        }

        WriteArray(writer, _text);
        WriteArray(writer, _starts);
        writer.Write(_display is not null);
        if (_display is not null)
        {
            WriteArray(writer, _display.Items);
            WriteArray(writer, _display.Text);
            WriteArray(writer, _display.Starts);
        }

        WriteArray(writer, _refs);
        WriteArray(writer, _infos);
        writer.Write(_hashes is not null);
        if (_hashes is not null)
        {
            WriteArray(writer, _hashes);
        }
    }

    /// <exception cref="InvalidDataException">The data is not a segment written by <see cref="Write"/>.</exception>
    internal static SearchSegment Read(BinaryReader reader)
    {
        if (reader.ReadUInt32() != Magic)
        {
            throw new InvalidDataException("Not a search segment.");
        }

        var kind = (SearchKind)reader.ReadByte();
        string source = reader.ReadString();
        string[] sources = new string[Check(reader.ReadInt32(), 1 << 20)];
        for (int i = 0; i < sources.Length; i++)
        {
            sources[i] = reader.ReadString();
        }

        byte[] text = ReadArray<byte>(reader);
        int[] starts = ReadArray<int>(reader);
        DisplayText? display = reader.ReadBoolean() ? new DisplayText(ReadArray<int>(reader), ReadArray<byte>(reader), ReadArray<int>(reader)) : null;

        long[] refs = ReadArray<long>(reader);
        int[] infos = ReadArray<int>(reader);
        ulong[]? hashes = reader.ReadBoolean() ? ReadArray<ulong>(reader) : null;
        int count = starts.Length - 1;
        if (count < 0 || refs.Length != count || infos.Length != count || (hashes is not null && hashes.Length != count)
            || starts[^1] != text.Length
            || (display is not null && (display.Starts.Length != display.Items.Length + 1 || display.Starts[^1] != display.Text.Length
                || display.Items.Any(i => (uint)i >= (uint)count))))
        {
            throw new InvalidDataException("The search segment's arrays do not agree.");
        }

        return new SearchSegment(kind, source, sources, text, starts, display, refs, infos, hashes);
    }

    private static int Check(int count, int max) => count >= 0 && count <= max ? count : throw new InvalidDataException("A count in the search cache is out of range.");

    private static void WriteArray<T>(BinaryWriter writer, T[] values)
        where T : unmanaged
    {
        writer.Write(values.Length);
        writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
    }

    private static T[] ReadArray<T>(BinaryReader reader)
        where T : unmanaged
    {
        int length = Check(reader.ReadInt32(), int.MaxValue / 16);
        var values = new T[length];
        Span<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan());
        int done = 0;
        while (done < bytes.Length)
        {
            int read = reader.Read(bytes[done..]);
            if (read <= 0)
            {
                throw new InvalidDataException("The search cache ends early.");
            }

            done += read;
        }

        return values;
    }
}

/// <summary>Collects items for a <see cref="SearchSegment"/>.</summary>
/// <param name="capacity">How many items are coming, if known: buffers are sized for them, so building makes less garbage.</param>
public sealed class SearchSegmentBuilder(SearchKind kind, string source, IReadOnlyList<string>? sources = null, int capacity = 0)
{
    private byte[] _text = new byte[Math.Max(4096, capacity * 28)];
    private int _length;
    private byte[] _display = new byte[4096];
    private int _displayLength;
    private readonly List<int> _starts = new(capacity + 1) { 0 };

    // The items whose own case differs from the lower-cased text, and where their own text starts.
    private readonly List<int> _displayItems = [];
    private readonly List<int> _displayStarts = [0];
    private readonly List<long> _refs = new(capacity);
    private readonly List<int> _infos = new(capacity);
    private readonly List<ulong> _hashes = new(capacity);
    private bool _anyHash;
    private char[] _lower = new char[256];

    public int Count => _refs.Count;

    /// <summary>Adds an item. Its name and extra words may not hold tabs or newlines; they become spaces.</summary>
    public void Add(ReadOnlySpan<char> name, long reference, int info, ulong hash = 0, ReadOnlySpan<char> extra = default)
    {
        int start = _length, displayStart = _displayLength;
        Append(name);
        if (!extra.IsEmpty)
        {
            Put((byte)'\t');
            Append(extra);
        }

        Put((byte)'\n');

        // Its own text is kept only if lower case changed it: most names are lower case already.
        if (_text.AsSpan(start, _length - start).SequenceEqual(_display.AsSpan(displayStart, _displayLength - displayStart)))
        {
            _displayLength = displayStart;
        }
        else
        {
            _displayItems.Add(_refs.Count);
            _displayStarts.Add(_displayLength);
        }

        _starts.Add(_length);
        _refs.Add(reference);
        _infos.Add(info);
        _hashes.Add(hash);
        _anyHash |= hash != 0;
    }

    public SearchSegment Build()
    {
        bool display = _displayItems.Count > 0;
        return new SearchSegment(
            kind,
            source,
            sources ?? [],
            _text.AsSpan(0, _length).ToArray(),
            [.. _starts],
            display ? new SearchSegment.DisplayText([.. _displayItems], _display.AsSpan(0, _displayLength).ToArray(), [.. _displayStarts]) : null,
            [.. _refs],
            [.. _infos],
            _anyHash ? [.. _hashes] : null);
    }

    private void Append(ReadOnlySpan<char> text)
    {
        if (text.Length > _lower.Length)
        {
            _lower = new char[Math.Max(text.Length, _lower.Length * 2)];
        }

        Span<char> lower = _lower.AsSpan(0, text.Length);
        text.ToLowerInvariant(lower);
        WriteUtf8(lower, ref _text, ref _length);
        WriteUtf8(text, ref _display, ref _displayLength);
    }

    private void Put(byte value)
    {
        Ensure(ref _text, _length + 1);
        _text[_length++] = value;
        Ensure(ref _display, _displayLength + 1);
        _display[_displayLength++] = value;
    }

    private static void WriteUtf8(ReadOnlySpan<char> text, ref byte[] buffer, ref int length)
    {
        Ensure(ref buffer, length + Encoding.UTF8.GetMaxByteCount(text.Length));
        int written = Encoding.UTF8.GetBytes(text, buffer.AsSpan(length));
        foreach (ref byte b in buffer.AsSpan(length, written))
        {
            if (b is (byte)'\t' or (byte)'\n' or (byte)'\r')
            {
                b = (byte)' ';
            }
        }

        length += written;
    }

    private static void Ensure(ref byte[] buffer, int length)
    {
        if (length > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(length, (int)Math.Min(Array.MaxLength, (long)buffer.Length * 2)));
        }
    }
}
