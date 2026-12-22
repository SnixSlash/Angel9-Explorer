using System.Globalization;

namespace Angel9.Core.Archives;

/// <summary>
/// A filter over entries, written as space-separated terms that must all match:
/// <list type="bullet">
/// <item><c>word</c>: the name contains "word" (case-insensitive)</item>
/// <item><c>kind:xml</c>: the kind or type starts with or mentions "xml"</item>
/// <item><c>type:models</c>: the category (models, textures, metadata, text, media, resources, other) or the type ("drawable", "text_table")</item>
/// <item><c>size:&gt;1mb</c>: decoded size; operators &gt; &gt;= &lt; &lt;= =, units b kb mb gb</item>
/// <item><c>-term</c>: any of the above, negated</item>
/// </list>
/// </summary>
public sealed class EntryQuery
{
    private readonly List<(Func<ArchiveEntry, bool> Test, bool Negated)> _terms = [];

    private EntryQuery()
    {
    }

    public static EntryQuery All { get; } = new();

    public bool IsEmpty => _terms.Count == 0;

    public static EntryQuery Parse(string? text)
    {
        var query = new EntryQuery();
        foreach (string raw in (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            bool negated = raw.Length > 1 && raw[0] == '-';
            string term = negated ? raw[1..] : raw;
            query._terms.Add((ParseTerm(term), negated));
        }

        return query;
    }

    public bool Matches(ArchiveEntry entry)
    {
        foreach ((Func<ArchiveEntry, bool> test, bool negated) in _terms)
        {
            if (test(entry) == negated)
            {
                return false;
            }
        }

        return true;
    }

    private static Func<ArchiveEntry, bool> ParseTerm(string term)
    {
        if (term.StartsWith("kind:", StringComparison.OrdinalIgnoreCase) && term.Length > 5)
        {
            string kind = term[5..];
            return entry =>
                entry.Kind.ToString().StartsWith(kind, StringComparison.OrdinalIgnoreCase)
                || entry.Kind.DisplayName().Contains(kind, StringComparison.OrdinalIgnoreCase)
                || entry.TypeName.Contains(kind, StringComparison.OrdinalIgnoreCase);
        }

        if (term.StartsWith("type:", StringComparison.OrdinalIgnoreCase) && term.Length > 5)
        {
            // A category ("models", "textures") or a type ("drawable", "text table" written text_table).
            string type = term[5..].Replace('_', ' ');
            EntryCategory[] categories = [.. Enum.GetValues<EntryCategory>().Where(category =>
                string.Equals(category.Keyword(), type, StringComparison.OrdinalIgnoreCase)
                || string.Equals(category.Keyword(), type + "s", StringComparison.OrdinalIgnoreCase)
                || string.Equals(category.DisplayName(), type, StringComparison.OrdinalIgnoreCase))];
            return categories.Length > 0
                ? entry => categories.Contains(entry.Category)
                : entry => entry.TypeName.StartsWith(type, StringComparison.OrdinalIgnoreCase);
        }

        if (term.StartsWith("size:", StringComparison.OrdinalIgnoreCase)
            && TryParseSizeTest(term[5..], out Func<long, bool>? sizeTest))
        {
            return entry => sizeTest(entry.DecodedSize);
        }

        // Anything else, including a filter we could not parse, is matched against the name.
        return entry => entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || (entry.Label?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static bool TryParseSizeTest(string expression, out Func<long, bool> test)
    {
        test = _ => false;
        string[] operators = [">=", "<=", ">", "<", "="];
        string op = operators.FirstOrDefault(candidate => expression.StartsWith(candidate, StringComparison.Ordinal)) ?? string.Empty;
        if (!TryParseSize(expression[op.Length..], out long size))
        {
            return false;
        }

        test = op switch
        {
            ">=" => value => value >= size,
            "<=" => value => value <= size,
            ">" => value => value > size,
            "<" => value => value < size,
            _ => value => value == size,
        };
        return true;
    }

    /// <summary>Parses "4096", "64kb", "1.5mb" and the like. Units are powers of 1024.</summary>
    public static bool TryParseSize(string text, out long bytes)
    {
        bytes = 0;
        (string Suffix, long Scale)[] units = [("kb", 1L << 10), ("mb", 1L << 20), ("gb", 1L << 30), ("b", 1)];
        long scale = 1;
        foreach ((string suffix, long unitScale) in units)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[..^suffix.Length];
                scale = unitScale;
                break;
            }
        }

        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number)
            || number < 0
            || number * scale > long.MaxValue)
        {
            return false;
        }

        bytes = (long)(number * scale);
        return true;
    }
}
