using System.Globalization;
using System.Text.Json.Serialization;
using Angel9.Core;

namespace Angel9.App.ViewModels.Search;

/// <summary>
/// A place Angel9 can show: a model, a texture, a clip, a placement, a map file, a string, an
/// entry or a point on the map. Search results, Related links, history and recent items are
/// all these. Value equality: the same place compares equal, so history does not repeat it.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ModelTarget), "model")]
[JsonDerivedType(typeof(PoolTextureTarget), "poolTexture")]
[JsonDerivedType(typeof(DictionaryTextureTarget), "dictionaryTexture")]
[JsonDerivedType(typeof(EntryTarget), "entry")]
[JsonDerivedType(typeof(TextTarget), "text")]
[JsonDerivedType(typeof(ClipTarget), "clip")]
[JsonDerivedType(typeof(PlacedModelTarget), "placedModel")]
[JsonDerivedType(typeof(PlacementTarget), "placement")]
[JsonDerivedType(typeof(MapFileTarget), "mapFile")]
[JsonDerivedType(typeof(CoordinatesTarget), "coordinates")]
[JsonDerivedType(typeof(HomeTarget), "home")]
[JsonDerivedType(typeof(SoundTarget), "sound")]
public abstract record NavTarget
{
    /// <summary>What it is called.</summary>
    [JsonIgnore]
    public abstract string Title { get; }

    /// <summary>One word for what kind of thing it is.</summary>
    [JsonIgnore]
    public abstract string Kind { get; }

    /// <summary>Where it is, to tell it from others of the same name.</summary>
    [JsonIgnore]
    public abstract string Where { get; }

    /// <summary>Shows in the Map rather than the Files view.</summary>
    [JsonIgnore]
    public virtual bool OnMap => false;

    public override string ToString() => $"{Title} ({Kind}, {Where})";

    protected static string FileName(string path) => Path.GetFileName(path);
}

/// <summary>A drawable, shown in the Model tab.</summary>
public sealed record ModelTarget(string ArchivePath, long EntryOffset, int Drawable, string Name) : NavTarget
{
    public override string Title => Name;

    public override string Kind => "Model";

    public override string Where => FileName(ArchivePath);
}

/// <summary>A texture of a pool, shown in the Textures tab among its pool's.</summary>
public sealed record PoolTextureTarget(ulong Key, string? Name, string? Pool) : NavTarget
{
    public override string Title => Name ?? $"0x{Key:X16}";

    public override string Kind => "Texture";

    public override string Where => Pool ?? "texture pools";
}

/// <summary>A texture of a texture dictionary, shown in the Textures tab with the dictionary.</summary>
public sealed record DictionaryTextureTarget(string ArchivePath, long EntryOffset, string Dictionary, int Texture, string Name, ulong Key) : NavTarget
{
    public override string Title => Name;

    public override string Kind => "Texture";

    public override string Where => $"{Dictionary} · {FileName(ArchivePath)}";
}

/// <summary>
/// An archive entry, shown in the tab that suits it. The category is saved by name in recent
/// items, so adding a category does not shift the ones saved before.
/// </summary>
public sealed record EntryTarget(
    string ArchivePath,
    long Offset,
    string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<EntryCategory>))] EntryCategory Category) : NavTarget
{
    public override string Title => Name;

    public override string Kind => Category switch
    {
        EntryCategory.Models => "Model file",
        EntryCategory.Animations => "Clip dictionary",
        EntryCategory.Characters => "Character",
        EntryCategory.Collisions => "Collision bounds",
        EntryCategory.Navigation => "Navmesh tile",
        EntryCategory.Textures => "Texture file",
        EntryCategory.Metadata => "Metadata",
        EntryCategory.Text => "Text file",
        EntryCategory.AudioVideo => "Media",
        EntryCategory.Scripts => "Script",
        _ => "File",
    };

    public override string Where => FileName(ArchivePath);

    /// <summary>The preview tab that shows an entry of this category.</summary>
    public PreviewTab Tab => Category switch
    {
        EntryCategory.Models or EntryCategory.Animations or EntryCategory.Characters or EntryCategory.Collisions or EntryCategory.Navigation => PreviewTab.Model,
        EntryCategory.Textures => PreviewTab.Textures,
        EntryCategory.Metadata or EntryCategory.Text => PreviewTab.Text,
        EntryCategory.AudioVideo => PreviewTab.Media,
        EntryCategory.Scripts => PreviewTab.Script,
        _ => PreviewTab.Hex,
    };
}

/// <summary>A string of a text table, shown selected in the Text tab.</summary>
public sealed record TextTarget(string ArchivePath, long Offset, string Table, int Row, string Text) : NavTarget
{
    public override string Title => Text.Length > 120 ? Text[..117] + "…" : Text;

    public override string Kind => "String";

    public override string Where => $"{Table}, row {Row + 1:N0} · {FileName(ArchivePath)}";
}

/// <summary>A clip (or, with no clip, a clip dictionary), played on a model that fits it.</summary>
public sealed record ClipTarget(string ArchivePath, long DictionaryOffset, string Dictionary, string? Clip) : NavTarget
{
    public override string Title => Clip ?? Dictionary;

    public override string Kind => Clip is null ? "Clip dictionary" : "Clip";

    public override string Where => Clip is null ? FileName(ArchivePath) : $"{Dictionary} · {FileName(ArchivePath)}";
}

/// <summary>A model the map places, with all its placements shown on the map.</summary>
public sealed record PlacedModelTarget(uint Hash, string Name, int Entities, long Props) : NavTarget
{
    public override string Title => Name;

    public override string Kind => "Placed model";

    public override string Where => Props == 0 ? $"{Entities:N0} placements" : Entities == 0 ? $"{Props:N0} props" : $"{Entities:N0} placements + {Props:N0} props";

    public override bool OnMap => true;
}

/// <summary>One placement, flown to in the map's 3D view.</summary>
public sealed record PlacementTarget(bool IsProp, long Index, int Batch, string Name, float X, float Y, float Z) : NavTarget
{
    public override string Title => Name;

    public override string Kind => IsProp ? "Prop" : "Placement";

    public override string Where => string.Create(CultureInfo.InvariantCulture, $"{X:0}, {Y:0}, {Z:0}");

    public override bool OnMap => true;
}

/// <summary>A map file: its area on the map, with its entities marked.</summary>
public sealed record MapFileTarget(uint Hash, string Name, string ArchivePath, long EntryOffset) : NavTarget
{
    public override string Title => Name;

    public override string Kind => "Map file";

    public override string Where => FileName(ArchivePath);

    public override bool OnMap => true;
}

/// <summary>A stream inside an audio container: the container in the Media tab, with the stream selected.</summary>
/// <param name="Stream">The stream's id (its low 29 bits are what the container lists).</param>
/// <param name="Station">Where it belongs (a radio station and the track's kind), to tell it apart.</param>
public sealed record SoundTarget(string ArchivePath, long ContainerOffset, uint Stream, string Name, string? Station) : NavTarget
{
    public override string Title => Name;

    public override string Kind => "Sound";

    public override string Where => string.IsNullOrEmpty(Station) ? FileName(ArchivePath) : $"{Station} · {FileName(ArchivePath)}";
}

/// <summary>The overview of the open game. A place for Back and Forward only: it is not kept as a recent item.</summary>
public sealed record HomeTarget : NavTarget
{
    public static HomeTarget Instance { get; } = new();

    public override string Title => "Overview";

    public override string Kind => "Overview";

    public override string Where => "the open game";
}

/// <summary>A point on the map: the 2D map centred on it, or with a height, the 3D view above it.</summary>
public sealed record CoordinatesTarget(float X, float Y, float? Z) : NavTarget
{
    public override string Title => Z is { } z
        ? string.Create(CultureInfo.InvariantCulture, $"{X:0.##}, {Y:0.##}, {z:0.##}")
        : string.Create(CultureInfo.InvariantCulture, $"{X:0.##}, {Y:0.##}");

    public override string Kind => "Map point";

    public override string Where => Z is null ? "2D map" : "3D view";

    public override bool OnMap => true;
}
