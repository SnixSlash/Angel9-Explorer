// The naming rules (file name and name attributes, root elements, texture name prefixes, first
// lines) are ported from OpenRPF9's FileNaming.cs (MIT, see THIRD-PARTY-NOTICES.md).

using System.Text;
using System.Text.RegularExpressions;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Inspection;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Naming;

/// <summary>
/// Guesses readable names for carved entries from what is in them: an XML document's file
/// name, name attribute or root element; a texture dictionary's shared texture-name prefix;
/// a model's drawable name; a text file's first line. Guesses only: several entries can get the same label.
/// </summary>
public sealed partial class ContentNamer : IEntryNamer
{
    public const int MaxLabelLength = 64;

    /// <summary>Enough for the system part of a typical texture dictionary.</summary>
    public int HeadLength => 64 * 1024;

    /// <summary>Bump when the rules change, so cached labels are rebuilt.</summary>
    public int Version => 6;

    public EntryHint Describe(ReadOnlySpan<byte> head, FileKind kind)
    {
        (string? stem, ContentKind content) = kind switch
        {
            FileKind.Resource when Metadata.MetaResource.LooksLikeMeta(head) => DescribeMetadata(head),
            FileKind.Resource => DescribeResource(head, cutShort: head.Length >= HeadLength),
            FileKind.Rbf => (Metadata.RbfFile.RootName(head) is { } root ? PascalToSnake(StripTypePrefix(root)) : null, ContentKind.Other),
            FileKind.Xml => (XmlStem(Text(head, 4096)), ContentKind.Other),
            FileKind.Unknown when TextPreview.IsLikelyText(head[..Math.Min(head.Length, 512)], cutShort: true) => (TextStem(Text(head, 8192)), ContentKind.Text),
            _ => (null, ContentKind.Other),
        };
        return new EntryHint(stem is null ? null : Sanitize(stem), content);
    }

    /// <summary>The label <see cref="Describe"/> would give, or null.</summary>
    public string? Suggest(ReadOnlySpan<byte> head, FileKind kind) => Describe(head, kind).Label;

    /// <summary>
    /// Reads the whole system part of a model or texture dictionary that its first block did not
    /// name, and of a resource whose first block was too short to tell what it is. In real files
    /// a model's drawable names often lie past the first block.
    /// </summary>
    public EntryHint? Refine(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, CancellationToken cancellationToken)
    {
        bool worth = entry.Kind == FileKind.Resource && entry.Content switch
        {
            ContentKind.NotChecked => true,
            ContentKind.Drawable or ContentKind.DrawableDictionary or ContentKind.Fragment or ContentKind.TextureDictionary => entry.Label is null,
            _ => false,
        };
        if (!worth)
        {
            return null;
        }

        try
        {
            ResourceData system = ResourceAssembler.Assemble(archive, index, entry, cancellationToken, includeGraphics: false);
            (string? stem, ContentKind content) = DescribeResource(system.System.Span, cutShort: false);
            string? label = stem is null ? null : Sanitize(stem);
            return label == entry.Label && content == entry.Content ? null : new EntryHint(label, content);
        }
        catch (InvalidDataException)
        {
            return entry.Content == ContentKind.NotChecked ? new EntryHint(null, ContentKind.Other) : null;
        }
    }

    /// <summary>A texture dictionary or a model, named; anything else is another resource.</summary>
    /// <param name="cutShort">The data goes on past <paramref name="head"/>, so what was not recognised may still be one of these.</param>
    private static (string? Stem, ContentKind Content) DescribeResource(ReadOnlySpan<byte> head, bool cutShort)
    {
        var resource = new ResourceData(head.ToArray(), []);
        if (TextureDictionary.LooksLikeDictionary(resource))
        {
            return (TextureDictionaryStem(head), ContentKind.TextureDictionary);
        }

        if (ModelResource.TryRead(resource) is { } model)
        {
            ContentKind content = model.Kind switch
            {
                "fragment" => ContentKind.Fragment,
                "drawable dictionary" => ContentKind.DrawableDictionary,
                _ => ContentKind.Drawable,
            };
            return (ModelStem(model, head), content);
        }

        return (null, cutShort ? ContentKind.NotChecked : ContentKind.Other);
    }

    /// <summary>Lower case letters and digits joined by single underscores, at most <see cref="MaxLabelLength"/> long.</summary>
    public static string? Sanitize(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (char raw in name)
        {
            char c = char.ToLowerInvariant(raw);
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(c);
            }
            else if (c is '_' or '-' or ' ' or '.' or '/' or '\\' && builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        string stem = builder.ToString().Trim('_');
        if (stem.Length > MaxLabelLength)
        {
            int cut = stem.LastIndexOf('_', MaxLabelLength - 1);
            stem = (cut > 8 ? stem[..cut] : stem[..MaxLabelLength]).Trim('_');
        }

        return stem.Length < 3 ? null : stem;
    }

    /// <summary>
    /// Prefers a file name attribute, then a name attribute that is not a hash, then the
    /// root element (well-known ones get short names, others become snake_case).
    /// </summary>
    internal static string? XmlStem(string text)
    {
        if (FileNameAttribute().Match(text) is { Success: true } file && StemFromPath(file.Groups[1].Value) is { } fromFile)
        {
            return fromFile;
        }

        if (NameAttribute().Match(text) is { Success: true } name && !HexNumber().IsMatch(name.Groups[1].Value)
            && StemFromPath(name.Groups[1].Value) is { } fromName)
        {
            return fromName;
        }

        if (RootElement().Match(text) is { Success: true } root)
        {
            string element = root.Groups[1].Value;
            return KnownRoot(element) ?? PascalToSnake(StripTypePrefix(element));
        }

        return null;
    }

    /// <summary>One texture's name, or the prefix the textures share (at least 4 characters).</summary>
    internal static string? TextureDictionaryStem(ReadOnlySpan<byte> head)
    {
        TextureDictionary? dictionary;
        try
        {
            dictionary = TextureDictionary.TryRead(new ResourceData(head.ToArray(), []));
        }
        catch (InvalidDataException)
        {
            return null; // its tables lie past the part that was decoded
        }

        if (dictionary is null)
        {
            return null;
        }

        string[] names = [.. dictionary.Textures.Select(t => t.Name).Where(n => !Placeholder().IsMatch(n)).Take(32)];
        return SharedStem(names); // the type column already says what it is; no name is better than "texture_dictionary"
    }

    /// <summary>A model is named after its drawable, or the prefix its drawables' names share.</summary>
    internal static string? ModelStem(ReadOnlySpan<byte> head) =>
        ModelResource.TryRead(new ResourceData(head.ToArray(), [])) is { } model ? ModelStem(model, head) : null;

    private static string? ModelStem(ModelResource model, ReadOnlySpan<byte> head)
    {
        string[] names =
        [
            .. model.Drawables
                .Select(d => ModelName(d.Name))
                .Where(n => n.Length > 0 && n != model.Kind && !HexNumber().IsMatch(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(32),
        ];

        // The name strings often lie past the first block; look for any "name.#dr" there instead.
        if (names.Length == 0)
        {
            names = [.. ModelNameText().Matches(Encoding.Latin1.GetString(head)).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(32)];
        }

        return SharedStem(names);
    }

    /// <summary>"prop_bin.#dr" and "prop_bin [2]" become "prop_bin".</summary>
    private static string ModelName(string name)
    {
        int cut = name.IndexOf(".#", StringComparison.Ordinal);
        name = cut >= 0 ? name[..cut] : name;
        cut = name.IndexOf(" [", StringComparison.Ordinal);
        return (cut >= 0 ? name[..cut] : name).Trim();
    }

    /// <summary>The one name, or the whole-word prefix several names share (at least 4 characters).</summary>
    private static string? SharedStem(string[] names)
    {
        if (names.Length <= 1)
        {
            return names.FirstOrDefault();
        }

        string prefix = names[0];
        foreach (string other in names.Skip(1))
        {
            int same = 0;
            while (same < Math.Min(prefix.Length, other.Length) && char.ToLowerInvariant(prefix[same]) == char.ToLowerInvariant(other[same]))
            {
                same++;
            }

            prefix = prefix[..same];
        }

        // Cut back to a whole word: "vehicle_paint_a" and "vehicle_paint_b" share "vehicle_paint".
        int underscore = prefix.LastIndexOf('_');
        if (underscore > 0)
        {
            prefix = prefix[..underscore];
        }

        prefix = prefix.Trim('_', '-', ' ');
        return prefix.Length >= 4 ? prefix : null;
    }

    /// <summary>A text table is named by its first string with letters in it; other metadata just says so.</summary>
    internal static string? MetadataStem(ReadOnlySpan<byte> head) => DescribeMetadata(head).Stem;

    private static (string? Stem, ContentKind Content) DescribeMetadata(ReadOnlySpan<byte> head)
    {
        try
        {
            if (Metadata.MetaResource.TryRead(new ResourceData(head.ToArray(), [])) is { } document
                && Metadata.TextTable.TryRead(document) is { } strings)
            {
                string? first = strings.FirstOrDefault(s => s.Any(char.IsAsciiLetter) && s.Length <= 80);
                return (first is null ? null : $"text_{first}", ContentKind.TextTable);
            }
        }
        catch (InvalidDataException)
        {
            // Its tables lie past the part that was decoded.
        }

        return (null, ContentKind.Metadata);
    }

    internal static string? TextStem(string text)
    {
        int newline = text.IndexOf('\n');
        string line = (newline >= 0 ? text[..newline] : text).Trim();
        return line.Length is >= 3 and <= 60 ? line : null;
    }

    private static string Text(ReadOnlySpan<byte> head, int maxBytes)
    {
        ReadOnlySpan<byte> data = head[..Math.Min(head.Length, maxBytes)];
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            data = data[3..];
        }

        return Encoding.UTF8.GetString(data).Trim('\uFEFF', ' ', '\t', '\r', '\n', '\0');
    }

    private static string? StemFromPath(string value)
    {
        string v = value.Trim();
        int slash = Math.Max(v.LastIndexOf('/'), v.LastIndexOf('\\'));
        if (slash >= 0)
        {
            v = v[(slash + 1)..];
        }

        int dot = v.LastIndexOf('.');
        if (dot > 0)
        {
            v = v[..dot];
        }

        return v.Length is >= 3 and <= 80 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ') ? v : null;
    }

    private static string? KnownRoot(string root) => root switch
    {
        "CMapData" => "map_data",
        "CVehicleModelInfo__InitDataList" => "vehicles",
        "CPedModelInfo__InitDataList" => "peds",
        "CWeaponInfoBlob" => "weapons",
        "CHandlingDataMgr" => "handling",
        "CMapParentTxds" => "texture_relationships",
        "CVehicleColors" => "vehicle_colors",
        "CVehicleModelInfoVarGlobal" => "vehicle_globals",
        "CScenarioPointManifest" => "scenario_points",
        "CTimeCycleMods" => "time_cycle",
        "CGameDataMgr" => "game_data",
        _ => null,
    };

    /// <summary>"CVehicleColors" → "VehicleColors": a leading C before a capital is a type prefix.</summary>
    private static string StripTypePrefix(string root) =>
        root.Length > 2 && root[0] == 'C' && char.IsAsciiLetterUpper(root[1]) ? root[1..] : root;

    private static string PascalToSnake(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))
            {
                bool previousLower = i > 0 && (char.IsAsciiLetterLower(value[i - 1]) || char.IsAsciiDigit(value[i - 1]));
                bool nextLower = i + 1 < value.Length && char.IsAsciiLetterLower(value[i + 1]);
                bool previousUpper = i > 0 && char.IsAsciiLetterUpper(value[i - 1]);
                if (builder.Length > 0 && builder[^1] != '_' && (previousLower || (previousUpper && nextLower)))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsAsciiLetterLower(c))
            {
                builder.Append(c);
            }
            else if (c is '_' or ' ' or '-' or '.' && builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        return builder.ToString().Trim('_');
    }

    [GeneratedRegex("\\b(?:filename|fileName|FileName)\\s*=\\s*[\"']([^\"']{1,160})[\"']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileNameAttribute();

    [GeneratedRegex("\\b(?:name|Name)\\s*=\\s*[\"']([^\"']{1,160})[\"']", RegexOptions.CultureInvariant)]
    private static partial Regex NameAttribute();

    [GeneratedRegex("^\\s*(?:<\\?xml[^>]*\\?>\\s*)?(?:<!--[\\s\\S]*?-->\\s*)*<([A-Za-z_][A-Za-z0-9_.:-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex RootElement();

    [GeneratedRegex("^\\s*(?:0x)?[0-9A-Fa-f]{8,16}\\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HexNumber();

    [GeneratedRegex(@"([A-Za-z0-9_-]{2,96})\.#(?:dr|ft|dd)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ModelNameText();

    [GeneratedRegex("^texture_[0-9A-Fa-f]{3,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
