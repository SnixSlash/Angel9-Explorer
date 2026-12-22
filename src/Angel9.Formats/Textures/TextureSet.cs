namespace Angel9.Formats.Textures;

/// <summary>Several texture sources shown as one list, for example the dictionaries a drawable dictionary's drawables embed.</summary>
public sealed class TextureSet : ITextureSource
{
    private readonly List<(ITextureSource Source, TextureInfo Texture)> _owners = [];

    public TextureSet(IEnumerable<ITextureSource> sources)
    {
        var textures = new List<TextureInfo>();
        foreach (ITextureSource source in sources)
        {
            foreach (TextureInfo texture in source.Textures)
            {
                _owners.Add((source, texture));
                textures.Add(texture with { Index = textures.Count });
            }
        }

        Textures = textures;
    }

    public IReadOnlyList<TextureInfo> Textures { get; }

    public byte[] ReadLevel(TextureInfo texture, int mip, int slice, TilingRules rules)
    {
        if ((uint)texture.Index >= (uint)_owners.Count)
        {
            throw new ArgumentException($"Texture {texture.Index} is not in this set.", nameof(texture));
        }

        (ITextureSource source, TextureInfo original) = _owners[texture.Index];
        return source.ReadLevel(original, mip, slice, rules);
    }
}
