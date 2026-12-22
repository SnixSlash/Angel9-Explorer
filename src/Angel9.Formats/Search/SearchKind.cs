namespace Angel9.Formats.Search;

/// <summary>
/// What a search item is; each kind keeps its own references (see <see cref="SearchSegment"/>).
/// Saved in the search cache by number: new kinds go at the end.
/// </summary>
public enum SearchKind : byte
{
    /// <summary>A drawable: Ref = entry offset, Info = drawable number in the entry.</summary>
    Model,

    /// <summary>A pool texture: Ref = asset key, Info = pool number (into <see cref="SearchSegment.Sources"/>).</summary>
    PoolTexture,

    /// <summary>A texture in a texture dictionary: Ref = dictionary entry offset, Info = texture number.</summary>
    DictionaryTexture,

    /// <summary>A clip: Ref = clip dictionary entry offset, Info = clip number in the catalogue.</summary>
    Clip,

    /// <summary>A clip dictionary: Ref = entry offset, Info = how many clips.</summary>
    ClipDictionary,

    /// <summary>A model the map places: Ref = props placing it, Info = entities placing it; Hash = its joaat.</summary>
    PlacedModel,

    /// <summary>A map file: Ref = its entry offset, Info = its number in the world; Source = its archive.</summary>
    MapFile,

    /// <summary>A string of a text table: Ref = the table's entry offset, Info = row.</summary>
    Text,

    /// <summary>An archive entry: Ref = offset, Info = <see cref="SearchSegment.PackEntry"/>.</summary>
    Entry,

    /// <summary>A character (its wardrobe): Ref = the wardrobe's entry offset; extra words: what it is (man, woman, dog).</summary>
    Character,

    /// <summary>A sound stream inside an audio container: Ref = the container's entry offset, Hash = the stream's id; extra words: station and kind.</summary>
    AudioStream,
}

/// <summary>The groups results are shown in, in this order.</summary>
public enum SearchGroup : byte
{
    Models,
    Characters,
    Textures,
    Map,
    Clips,
    Sounds,
    Text,
    Files,
}

public static class SearchKinds
{
    public static SearchGroup Group(this SearchKind kind) => kind switch
    {
        SearchKind.Model => SearchGroup.Models,
        SearchKind.Character => SearchGroup.Characters,
        SearchKind.PoolTexture or SearchKind.DictionaryTexture => SearchGroup.Textures,
        SearchKind.PlacedModel or SearchKind.MapFile => SearchGroup.Map,
        SearchKind.Clip or SearchKind.ClipDictionary => SearchGroup.Clips,
        SearchKind.AudioStream => SearchGroup.Sounds,
        SearchKind.Text => SearchGroup.Text,
        _ => SearchGroup.Files,
    };

    public static string Title(this SearchGroup group) => group switch
    {
        SearchGroup.Models => "Models",
        SearchGroup.Characters => "Characters",
        SearchGroup.Textures => "Textures",
        SearchGroup.Map => "Map",
        SearchGroup.Clips => "Clips",
        SearchGroup.Sounds => "Sounds",
        SearchGroup.Text => "Text",
        _ => "Files",
    };

    /// <summary>A word for one item of the kind, for lists that mix kinds.</summary>
    public static string Noun(this SearchKind kind) => kind switch
    {
        SearchKind.Model => "model",
        SearchKind.PoolTexture => "pool texture",
        SearchKind.DictionaryTexture => "texture",
        SearchKind.Clip => "clip",
        SearchKind.ClipDictionary => "clip dictionary",
        SearchKind.PlacedModel => "placed model",
        SearchKind.MapFile => "map file",
        SearchKind.Text => "string",
        SearchKind.Character => "character",
        SearchKind.AudioStream => "sound",
        _ => "file",
    };

    public const int GroupCount = 8;
}
