using System.Globalization;
using Angel9.Core;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels.Search;

/// <summary>A row of the search palette: a group's title, a result, a "show all" link, a command or a note.</summary>
public abstract class PaletteRow
{
    /// <summary>Rows the arrows stop on.</summary>
    public virtual bool IsSelectable => true;

    /// <summary>The group the row belongs to, for Tab; null for rows outside groups.</summary>
    public SearchGroup? Group { get; init; }

    /// <summary>For screen readers and UI automation.</summary>
    public virtual string AccessibleName => ToString() ?? string.Empty;
}

/// <summary>A group's title and how many it found.</summary>
public sealed class PaletteHeaderRow(string title, string count) : PaletteRow
{
    public string Title { get; } = title;

    public string Count { get; } = count;

    public override string ToString() => $"{Title} {Count}";

    public override bool IsSelectable => false;
}

/// <summary>A note between rows: no results, a hint.</summary>
public sealed class PaletteNoteRow(string text) : PaletteRow
{
    public string Text { get; } = text;

    public override string ToString() => Text;

    public override bool IsSelectable => false;
}

/// <summary>
/// A place to go: a search result or a recent item. The name is split around the typed word so
/// the view can show it in bold.
/// </summary>
public sealed class PaletteItemRow : PaletteRow
{
    public PaletteItemRow(NavTarget target, string name, string context, string badge, string? word)
    {
        Target = target;
        Context = context;
        Badge = badge;
        int at = string.IsNullOrEmpty(word) ? -1 : name.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            Before = name;
        }
        else
        {
            Before = name[..at];
            Match = name.Substring(at, word!.Length);
            After = name[(at + word.Length)..];
        }

        Name = name;
    }

    public NavTarget Target { get; }

    public string Name { get; }

    public string Before { get; } = string.Empty;

    public string Match { get; } = string.Empty;

    public string After { get; } = string.Empty;

    /// <summary>Where it is and what it is, to tell it from others of the same name.</summary>
    public string Context { get; }

    /// <summary>A short label for its kind ("MDL", "TEX").</summary>
    public string Badge { get; }

    /// <summary>For screen readers and UI automation.</summary>
    public override string AccessibleName => $"{Name}, {Context}";

    public override string ToString() => AccessibleName;
}

/// <summary>Shows a group whole, or (when it is shown whole) goes back to every group.</summary>
public sealed class PaletteMoreRow(string text, bool back) : PaletteRow
{
    public string Text { get; } = text;

    public bool Back { get; } = back;

    public override string ToString() => Text;
}

/// <summary>Something to do rather than a place: copy a hash.</summary>
public sealed class PaletteCommandRow(string title, string context, string copy) : PaletteRow
{
    public string Title { get; } = title;

    public string Context { get; } = context;

    /// <summary>The text Enter copies.</summary>
    public string Copy { get; } = copy;

    public override string ToString() => $"{Title}, {Context}";
}

/// <summary>A command to run: switch views, a map layer, the time of day, export, settings.</summary>
public sealed class PaletteActionRow(PaletteCommand command) : PaletteRow
{
    public PaletteCommand Command { get; } = command;

    public string Title { get; } = command.Title;

    /// <summary>The key that does the same, and for a switch whether it is on.</summary>
    public string Context { get; } = string.Join(" · ", new[] { command.State?.Invoke(), command.Shortcut }.Where(s => !string.IsNullOrEmpty(s)));

    public override string AccessibleName => Context.Length == 0 ? Title : $"{Title}, {Context}";

    public override string ToString() => AccessibleName;
}

/// <summary>Turns search hits into places, with the words that tell them apart.</summary>
public static class SearchTargets
{
    public static string Badge(SearchKind kind) => kind switch
    {
        SearchKind.Model => "MDL",
        SearchKind.PoolTexture or SearchKind.DictionaryTexture => "TEX",
        SearchKind.Clip => "CLIP",
        SearchKind.ClipDictionary => "ANIM",
        SearchKind.PlacedModel => "MAP",
        SearchKind.MapFile => "YMAP",
        SearchKind.Text => "TXT",
        SearchKind.Character => "CHAR",
        SearchKind.AudioStream => "SND",
        _ => "FILE",
    };

    public static string Badge(NavTarget target) => target switch
    {
        ModelTarget => "MDL",
        PoolTextureTarget or DictionaryTextureTarget => "TEX",
        ClipTarget { Clip: null } => "ANIM",
        ClipTarget => "CLIP",
        PlacedModelTarget or PlacementTarget => "MAP",
        MapFileTarget => "YMAP",
        TextTarget => "TXT",
        CoordinatesTarget => "XYZ",
        SoundTarget => "SND",
        EntryTarget { Category: Angel9.Core.EntryCategory.Characters } => "CHAR",
        _ => "FILE",
    };

    /// <summary>The place a hit stands for, its name as shown, and what tells it apart.</summary>
    public static (NavTarget Target, string Name, string Context) Describe(SearchHit hit)
    {
        SearchSegment segment = hit.Segment;
        int item = hit.Item;
        string name = segment.NameAt(item);
        string archive = Path.GetFileName(segment.Source);
        long reference = segment.RefAt(item);
        int info = segment.InfoAt(item);
        (NavTarget target, string shown, string context) = hit.Kind switch
        {
            SearchKind.Model => ((NavTarget)new ModelTarget(segment.Source, reference, info, name), name, $"model · {archive}"),
            SearchKind.PoolTexture => PoolTexture(segment, item, name),
            SearchKind.DictionaryTexture => DictionaryTexture(segment, item, name),
            SearchKind.Clip => (new ClipTarget(segment.Source, reference, segment.ExtraAt(item), name), name, $"clip · {segment.ExtraAt(item)}"),
            SearchKind.ClipDictionary => (new ClipTarget(segment.Source, reference, name, null), name, $"clip dictionary, {info:N0} clips · {archive}"),
            SearchKind.PlacedModel => (new PlacedModelTarget((uint)segment.HashAt(item), name, info, reference), name, Placements(info, reference)),
            SearchKind.MapFile => MapFile(segment, item, name),
            SearchKind.Text => Text(segment, item, name),
            SearchKind.Character => (new EntryTarget(segment.Source, reference, name, Angel9.Core.EntryCategory.Characters), name, $"character, {segment.ExtraAt(item)} · {archive}"),
            SearchKind.AudioStream => Sound(segment, item, name),
            _ => Entry(segment, item, name),
        };

        return (target, shown, hit.ByHash ? context + " · its hash matches" : context);
    }

    private static (NavTarget, string, string) PoolTexture(SearchSegment segment, int item, string name)
    {
        ulong key = segment.HashAt(item);
        (int pool, int index) = SearchSources.PoolTextureAt(segment, item);
        string place = pool < segment.Sources.Count ? PoolPlace(segment.Sources[pool], index) : "a pool";
        bool named = !(name.Length == 16 && ulong.TryParse(name, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong parsed) && parsed == key);
        return (new PoolTextureTarget(key, named ? name : null, place), named ? name : $"0x{key:X16}", named ? $"pool texture · {place}" : $"unnamed pool texture · {place}");
    }

    private static (NavTarget, string, string) DictionaryTexture(SearchSegment segment, int item, string name)
    {
        (string dictionary, int texture) = ArchiveSearchContent.TextureAt(segment, item);
        return (new DictionaryTextureTarget(segment.Source, segment.RefAt(item), dictionary, texture, name, segment.HashAt(item)), name, $"texture in {dictionary} · {Path.GetFileName(segment.Source)}");
    }

    private static (NavTarget, string, string) MapFile(SearchSegment segment, int item, string name)
    {
        (int archive, _) = SearchSources.MapFileAt(segment, item);
        string path = archive < segment.Sources.Count ? segment.Sources[archive] : segment.Source;
        return (new MapFileTarget((uint)segment.HashAt(item), name, path, segment.RefAt(item)), name, $"map file · {Path.GetFileName(path)}");
    }

    /// <summary>A stream in its container: the station and kind tell it apart, and its length.</summary>
    private static (NavTarget, string, string) Sound(SearchSegment segment, int item, string title)
    {
        string extra = segment.ExtraAt(item);
        int seconds = segment.InfoAt(item);
        string length = seconds > 0 ? $", {seconds / 60}:{seconds % 60:D2}" : string.Empty;
        var target = new SoundTarget(segment.Source, segment.RefAt(item), (uint)segment.HashAt(item), title, extra);
        return (target, title, $"sound{length} · {extra} · {Path.GetFileName(segment.Source)}");
    }

    private static (NavTarget, string, string) Text(SearchSegment segment, int item, string text)
    {
        (string table, int row) = ArchiveSearchContent.StringAt(segment, item);
        return (new TextTarget(segment.Source, segment.RefAt(item), table, row, text), text, $"{table}, row {row + 1:N0} · {Path.GetFileName(segment.Source)}");
    }

    private static (NavTarget, string, string) Entry(SearchSegment segment, int item, string name)
    {
        (FileKind kind, ContentKind content, EntryCategory category) = SearchSegment.UnpackEntry(segment.InfoAt(item));
        long offset = segment.RefAt(item);
        return (new EntryTarget(segment.Source, offset, name, category), name, $"{ContentKindExtensions.TypeName(kind, content)} · {Path.GetFileName(segment.Source)} at 0x{offset:X}");
    }

    /// <summary>"interiors/ttdb_interiors_3_3 #001234": the pool's folder, its name and the texture's position.</summary>
    public static string PoolPlace(string poolPath, int index)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(poolPath) ?? string.Empty);
        string name = Path.GetFileNameWithoutExtension(poolPath);
        return folder.Length == 0 ? $"{name} #{index:D6}" : $"{folder}/{name} #{index:D6}";
    }

    public static string Placements(int entities, long props) =>
        props == 0 ? $"placed {entities:N0} {(entities == 1 ? "time" : "times")}"
        : entities == 0 ? $"{props:N0} props"
        : $"placed {entities:N0} {(entities == 1 ? "time" : "times")} and as {props:N0} props";
}
