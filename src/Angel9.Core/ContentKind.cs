namespace Angel9.Core;

/// <summary>
/// What an entry holds, as far as the start of its data tells. Finer than
/// <see cref="FileKind"/>: models, texture dictionaries and metadata are all resources.
/// </summary>
public enum ContentKind : byte
{
    /// <summary>Not looked at, or too little of the data was seen to tell.</summary>
    NotChecked,

    /// <summary>Looked at; nothing more specific than its file kind.</summary>
    Other,

    Drawable,
    DrawableDictionary,
    Fragment,
    TextureDictionary,

    /// <summary>A metadata (0DRP) resource that is not a text table.</summary>
    Metadata,

    TextTable,

    /// <summary>Plain text that is not XML.</summary>
    Text,

    /// <summary>
    /// A clip dictionary (animations). The scan does not tell these apart; the animation
    /// catalogue names them after the scan, in memory only.
    /// </summary>
    ClipDictionary,

    /// <summary>
    /// Collision bounds: a composite of BVH geometry, as the game stores map and model collision.
    /// Like clip dictionaries, typed after the scan (by the physics catalogue), in memory only.
    /// </summary>
    Bounds,

    /// <summary>A navigation mesh tile: 128 m by 128 m of the world. Typed after the scan, like <see cref="Bounds"/>.</summary>
    NavMesh,

    /// <summary>
    /// A ray-tracing acceleration structure (the <c>*_bvh4</c> archives): built for the GPU and
    /// filled in from the model at run time, it holds no geometry of its own.
    /// </summary>
    RayTracingBvh,

    /// <summary>
    /// A character's wardrobe: the metadata listing the parts a person or an animal is made of and
    /// the outfits it wears. Typed after the scan (by the wardrobe catalogue), in memory only.
    /// </summary>
    Wardrobe,

    /// <summary>A tree of script data (script.rpf's PSIN files). Typed after the scan by the script catalogue, in memory only.</summary>
    ScriptData,

    /// <summary>The object graph of script.rpf. Typed after the scan, like <see cref="ScriptData"/>.</summary>
    ScriptObjectGraph,

    /// <summary>
    /// A compiled script, which the game keeps encrypted: listed by the script catalogue from where it is
    /// stored, and not decrypted.
    /// </summary>
    ProtectedScript,
}

/// <summary>The groups entries are browsed by.</summary>
public enum EntryCategory
{
    Models,
    Characters,
    Animations,
    Scripts,
    Collisions,
    Navigation,
    Textures,
    Metadata,
    Text,
    AudioVideo,
    Resources,
    Other,
}

public static class ContentKindExtensions
{
    /// <summary>The group an entry of this file kind and content belongs to.</summary>
    public static EntryCategory Category(FileKind kind, ContentKind content) => content switch
    {
        ContentKind.Drawable or ContentKind.DrawableDictionary or ContentKind.Fragment => EntryCategory.Models,
        ContentKind.ClipDictionary => EntryCategory.Animations,
        ContentKind.Wardrobe => EntryCategory.Characters,
        ContentKind.ScriptData or ContentKind.ScriptObjectGraph or ContentKind.ProtectedScript => EntryCategory.Scripts,
        ContentKind.Bounds => EntryCategory.Collisions,
        ContentKind.NavMesh => EntryCategory.Navigation,
        ContentKind.TextureDictionary => EntryCategory.Textures,
        ContentKind.Metadata => EntryCategory.Metadata,
        ContentKind.TextTable or ContentKind.Text => EntryCategory.Text,
        _ => kind switch
        {
            FileKind.TexturePool => EntryCategory.Textures,
            FileKind.Psin or FileKind.Rbf => EntryCategory.Metadata,
            FileKind.Xml => EntryCategory.Text,
            FileKind.Audio or FileKind.Video => EntryCategory.AudioVideo,
            FileKind.Resource => EntryCategory.Resources,
            _ => EntryCategory.Other,
        },
    };

    /// <summary>What to call an entry of this file kind and content: "Drawable", "Text table", "XML".</summary>
    public static string TypeName(FileKind kind, ContentKind content) => content switch
    {
        ContentKind.Drawable => "Drawable",
        ContentKind.DrawableDictionary => "Drawable dictionary",
        ContentKind.Fragment => "Fragment",
        ContentKind.TextureDictionary => "Texture dictionary",
        ContentKind.Metadata => "Metadata (0DRP)",
        ContentKind.TextTable => "Text table",
        ContentKind.Text => "Text",
        ContentKind.ClipDictionary => "Clip dictionary",
        ContentKind.Bounds => "Collision bounds",
        ContentKind.NavMesh => "Navmesh tile",
        ContentKind.RayTracingBvh => "Ray-tracing BVH",
        ContentKind.Wardrobe => "Character wardrobe",
        ContentKind.ScriptData => "Script data",
        ContentKind.ScriptObjectGraph => "Script object graph",
        ContentKind.ProtectedScript => "Protected script file",
        _ => kind.DisplayName(),
    };

    public static string DisplayName(this EntryCategory category) => category switch
    {
        EntryCategory.Models => "Models",
        EntryCategory.Characters => "Characters",
        EntryCategory.Animations => "Animations",
        EntryCategory.Scripts => "Scripts",
        EntryCategory.Collisions => "Collisions",
        EntryCategory.Navigation => "Navmeshes",
        EntryCategory.Textures => "Textures",
        EntryCategory.Metadata => "Metadata",
        EntryCategory.Text => "Text and XML",
        EntryCategory.AudioVideo => "Audio and video",
        EntryCategory.Resources => "Other resources",
        _ => "Other data",
    };

    /// <summary>The word the filter understands for the category (<c>type:models</c>).</summary>
    public static string Keyword(this EntryCategory category) => category switch
    {
        EntryCategory.AudioVideo => "media",
        EntryCategory.Resources => "resources",
        EntryCategory.Animations => "anims",
        EntryCategory.Navigation => "navmesh",
        _ => category.ToString().ToLowerInvariant(),
    };
}
