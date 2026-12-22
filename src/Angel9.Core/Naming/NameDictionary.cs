using Angel9.Core.Hashing;

namespace Angel9.Core.Naming;

/// <summary>
/// Turns hashes back into names. Formats store names as hashes (32-bit joaat for names and
/// fields, a 64-bit MurmurHash3 key for assets), so a hash can only be named if the name
/// is already known: this holds the names that are, from name lists or harvested from data.
/// Read-only once built, so it can be shared between threads.
/// </summary>
public sealed class NameDictionary
{
    public const int MaxNameLength = 256;

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _byHash = [];
    private readonly Dictionary<ulong, string> _byKey = [];
    private readonly NameDictionary? _under;

    public NameDictionary()
    {
    }

    /// <summary>
    /// A dictionary on top of <paramref name="under"/>: it finds every name that one does, without
    /// copying it, and its own names first. Names <paramref name="under"/> already has are not added.
    /// For a few names over a large list (a million names take about 200 MB).
    /// </summary>
    public NameDictionary(NameDictionary under)
    {
        _under = under;
    }

    public static NameDictionary Empty { get; } = new();

    public int Count => _names.Count + (_under?.Count ?? 0);

    /// <summary>Hashes that two different names share; the first name added keeps the hash.</summary>
    public int Collisions { get; private set; }

    public IEnumerable<string> Names => _under is null
        ? _names.Order(StringComparer.OrdinalIgnoreCase)
        : _names.Concat(_under.Names).Order(StringComparer.OrdinalIgnoreCase);

    /// <summary>True if the name (in any case) is known.</summary>
    public bool Contains(string name) => _names.Contains(name) || (_under?.Contains(name) ?? false);

    /// <summary>Reads names one per line. Blank lines and lines starting with # are skipped.</summary>
    public static NameDictionary Load(IEnumerable<string> paths)
    {
        var dictionary = new NameDictionary();
        foreach (string path in paths)
        {
            using var reader = new StreamReader(path);
            dictionary.AddLines(reader);
        }

        return dictionary;
    }

    /// <summary>
    /// Adds a name. A path also adds its form without the extension and its file stem, since
    /// assets are reportedly hashed without extensions.
    /// </summary>
    /// <returns>False if the name is unusable or already known.</returns>
    public bool Add(string name)
    {
        name = name.Trim().Replace('\\', '/');
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl) || (_under?.Contains(name) ?? false) || !_names.Add(name))
        {
            return false;
        }

        Index(name);
        int dot = name.LastIndexOf('.');
        int slash = name.LastIndexOf('/');
        if (dot > slash + 1)
        {
            Index(name[..dot]);
        }

        if (slash >= 0 && slash < name.Length - 1)
        {
            string file = name[(slash + 1)..];
            int fileDot = file.LastIndexOf('.');
            Index(fileDot > 0 ? file[..fileDot] : file);
        }

        return true;
    }

    /// <returns>How many new names were added.</returns>
    public int AddRange(IEnumerable<string> names) => names.Count(Add);

    /// <summary>
    /// Reads names one per line, skipping blank lines and lines starting with #. A line with tabs
    /// is read as a hash table row, the way gta6-hash-database publishes one: a hash in hex, then
    /// its names separated by "|", then anything else. Rows that do not start with a hash (a
    /// header) are skipped.
    /// </summary>
    /// <returns>How many new names were added.</returns>
    public int AddLines(TextReader reader)
    {
        int added = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int tab = line.IndexOf('\t');
            if (tab < 0)
            {
                added += Add(line) ? 1 : 0;
                continue;
            }

            if (!IsHash(line.AsSpan(0, tab)))
            {
                continue;
            }

            int end = line.IndexOf('\t', tab + 1);
            string names = end < 0 ? line[(tab + 1)..] : line[(tab + 1)..end];
            foreach (string name in names.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                added += Add(name) ? 1 : 0;
            }
        }

        return added;
    }

    /// <summary>8 or 16 hex digits, with or without 0x: a joaat hash or an asset key.</summary>
    private static bool IsHash(ReadOnlySpan<char> text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return text.Length is 8 or 16 && !text.ContainsAnyExcept("0123456789abcdefABCDEF");
    }

    /// <summary>Writes the names, one per line, sorted.</summary>
    public void Save(TextWriter writer)
    {
        foreach (string name in Names)
        {
            writer.WriteLine(name);
        }
    }

    /// <summary>The name with this joaat hash, of the name as written or in lower case, if known.</summary>
    public string? Find(uint hash) => _byHash.GetValueOrDefault(hash) ?? _under?.Find(hash);

    /// <summary>The name with this 64-bit asset key, if known.</summary>
    public string? Find(ulong key) => _byKey.GetValueOrDefault(key) ?? _under?.Find(key);

    /// <summary>The name, or the hash in hex when it is not known.</summary>
    public string Describe(uint hash) => Find(hash) ?? $"0x{hash:X8}";

    public string Describe(ulong key) => Find(key) ?? $"0x{key:X16}";

    private void Index(string name)
    {
        // Data values are reportedly hashed in lower case, schema names (structs, fields,
        // enum values) exactly as written; index both so either kind of hash finds the name.
        uint lower = Joaat.HashName(name);
        if (!_byHash.TryAdd(lower, name) && !string.Equals(_byHash[lower], name, StringComparison.OrdinalIgnoreCase))
        {
            Collisions++;
        }

        uint exact = Joaat.Hash(System.Text.Encoding.UTF8.GetBytes(name));
        if (exact != lower)
        {
            _byHash.TryAdd(exact, name);
        }

        _byKey.TryAdd(Murmur3.AssetKey(name), name);
    }
}
