using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Angel9.Core.Hashing;

namespace Angel9.Formats.Search;

/// <summary>
/// What was typed into the search box, taken apart: words that must all appear (any case, any
/// order), words after a "-" that must not, the hashes the text stands for (a typed 0x… number,
/// and the joaat and asset key of a single typed name), and map coordinates ("x, y" or "x, y, z").
/// </summary>
public sealed partial class SearchQuery
{
    private SearchQuery(string text)
    {
        Text = text;
        string trimmed = text.Trim();
        var words = new List<byte[]>();
        var excluded = new List<byte[]>();
        var shown = new List<string>();
        foreach (string word in trimmed.ToLowerInvariant().Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length > 1 && word[0] == '-')
            {
                excluded.Add(Encoding.UTF8.GetBytes(word[1..]));
            }
            else
            {
                words.Add(Encoding.UTF8.GetBytes(word));
                shown.Add(word);
            }
        }

        Words = [.. words];
        Excluded = [.. excluded];
        Phrase = Encoding.UTF8.GetBytes(string.Join(' ', shown));

        // Hashes: a typed number, or what a single name hashes to.
        var hashes = new List<ulong>();
        if (TryParseHex(trimmed, out ulong value))
        {
            hashes.Add(value);
            HexValue = value;
        }
        else if (shown.Count == 1 && excluded.Count == 0 && trimmed.Length >= 2)
        {
            Joaat = Angel9.Core.Hashing.Joaat.HashName(trimmed);
            AssetKey = Murmur3.AssetKey(trimmed.ToLowerInvariant());
            hashes.Add(Joaat.Value);
            hashes.Add(AssetKey.Value);
        }

        Hashes = [.. hashes.Where(h => h != 0).Distinct()];
        Coordinates = TryParseCoordinates(trimmed);
    }

    /// <summary>The text as typed.</summary>
    public string Text { get; }

    /// <summary>Lower-case UTF-8 words that must all appear.</summary>
    public IReadOnlyList<byte[]> Words { get; }

    /// <summary>Lower-case UTF-8 words that must not appear.</summary>
    public IReadOnlyList<byte[]> Excluded { get; }

    /// <summary>The wanted words joined by single spaces: an item named exactly this ranks first.</summary>
    public byte[] Phrase { get; }

    /// <summary>Hash values an item may have to match: a typed number, or the joaat and asset key of the typed name.</summary>
    public IReadOnlyList<ulong> Hashes { get; }

    /// <summary>The typed number, when the text is one (0x1234ABCD, or 8 or 16 hex digits).</summary>
    public ulong? HexValue { get; }

    /// <summary>joaat of the typed name, when it is a single word.</summary>
    public uint? Joaat { get; }

    /// <summary>The asset key (first 64 bits of MurmurHash3 of the lower-cased name), when it is a single word.</summary>
    public ulong? AssetKey { get; }

    /// <summary>Map coordinates, when the text is two or three numbers.</summary>
    public Vector3? Coordinates { get; }

    /// <summary>True when the coordinates had no height.</summary>
    public bool IsFlat => Coordinates is { } c && float.IsNaN(c.Z);

    public bool IsEmpty => Words.Count == 0 && Hashes.Count == 0;

    /// <summary>
    /// A single letter or digit: it finds the names that start with it, not every name holding it
    /// (over half of everything holds an "a"). One more letter searches inside names.
    /// </summary>
    public bool IsInitial => Words.Count == 1 && Words[0].Length == 1 && Excluded.Count == 0 && Words[0][0] < 0x80;

    public static SearchQuery Parse(string text) => new(text ?? string.Empty);

    /// <summary>0x then 1–16 hex digits, or exactly 8 or 16 hex digits with at least one digit and one letter.</summary>
    public static bool TryParseHex(string text, out ulong value)
    {
        value = 0;
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
            return span.Length is > 0 and <= 16 && ulong.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        return span.Length is 8 or 16
            && span.ContainsAnyInRange('a', 'f') | span.ContainsAnyInRange('A', 'F')
            && span.ContainsAnyInRange('0', '9')
            && ulong.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>"x, y" or "x, y, z" (commas, semicolons or spaces between; a dot for decimals). Z is NaN when not given.</summary>
    public static Vector3? TryParseCoordinates(string text)
    {
        Match match = CoordinatePattern().Match(text);
        if (!match.Success)
        {
            return null;
        }

        static float Number(Group group) => float.Parse(group.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return new Vector3(Number(match.Groups[1]), Number(match.Groups[2]), match.Groups[3].Success ? Number(match.Groups[3]) : float.NaN);
    }

    [GeneratedRegex(@"^\s*\(?\s*(-?\d{1,6}(?:\.\d+)?)\s*(?:[,;]\s*|\s+)(-?\d{1,6}(?:\.\d+)?)(?:\s*(?:[,;]\s*|\s+)(-?\d{1,6}(?:\.\d+)?))?\s*\)?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex CoordinatePattern();
}
