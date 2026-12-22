using Angel9.Formats.Models;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Resources;

/// <summary>The textures a resource holds: a texture dictionary's, or those a model embeds.</summary>
/// <param name="Kind">"texture dictionary", a model kind such as "drawable", or null if the resource is neither.</param>
/// <param name="Textures">Null if there are none.</param>
public sealed record ResourceTextures(string? Kind, ITextureSource? Textures)
{
    public const string DictionaryKind = "texture dictionary";

    public bool Embedded => Kind is not null and not DictionaryKind;

    public static ResourceTextures Find(ResourceData resource)
    {
        if (TextureDictionary.TryRead(resource) is { } dictionary)
        {
            return new ResourceTextures(DictionaryKind, dictionary);
        }

        return ModelResource.TryRead(resource) is { } model ? new ResourceTextures(model.Kind, model.EmbeddedTextures()) : new ResourceTextures(null, null);
    }

    /// <summary>"texture dictionary, 12 textures" or "drawable, 3 embedded textures".</summary>
    public string Describe() => $"{Kind}, {Textures?.Textures.Count ?? 0:N0} {(Embedded ? "embedded " : string.Empty)}textures";
}
