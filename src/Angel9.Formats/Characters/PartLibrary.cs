using System.Runtime.CompilerServices;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Characters;

/// <summary>Which of a part's versions to use.</summary>
public enum PartDetail
{
    /// <summary>The most detailed: a person's second dictionary, a vehicle's "_hi" fragment.</summary>
    High,

    /// <summary>A person's first dictionary (the one with two levels of detail), a vehicle's "_mid".</summary>
    Medium,

    /// <summary>A person's third dictionary, a vehicle's fragment without a suffix.</summary>
    Low,
}

/// <summary>
/// The models of one archive by name, for putting characters and vehicles together: each part
/// is read and decoded once (its most detailed level, textures found but not decoded) and kept.
/// Thread-safe.
/// </summary>
public sealed class PartLibrary
{
    private const int MaxCached = 256;

    private static readonly ConditionalWeakTable<ArchiveIndex, Dictionary<string, ArchiveEntry[]>> ByLabel = [];

    private readonly Dictionary<(string, PartDetail), Model> _models = [];
    private readonly Dictionary<string, Skeleton?> _skeletons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public PartLibrary(IByteSource source, ArchiveIndex index, NameDictionary? names = null, TilingRules? rules = null, ITextureLookup? textures = null)
    {
        Source = source;
        Index = index;
        Names = names ?? NameDictionary.Empty;
        Rules = rules ?? TilingRules.Default;
        Textures = textures;
    }

    public IByteSource Source { get; }

    public ArchiveIndex Index { get; }

    public NameDictionary Names { get; }

    public TilingRules Rules { get; }

    /// <summary>Where textures the models do not embed are looked for, if anywhere.</summary>
    public ITextureLookup? Textures { get; }

    /// <summary>The model entries with this label, in archive order.</summary>
    public IReadOnlyList<ArchiveEntry> Entries(string label) =>
        ByLabel.GetValue(Index, Build).TryGetValue(label, out ArchiveEntry[]? entries) ? entries : [];

    /// <summary>Every model label of the archive that starts with <paramref name="prefix"/>.</summary>
    public IEnumerable<string> Labels(string prefix) =>
        ByLabel.GetValue(Index, Build).Keys.Where(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public bool Has(string label) => Entries(label).Count > 0;

    /// <summary>
    /// A part's entry at a level of detail. A person's or an animal's part is three drawable
    /// dictionaries in a row: the first has two levels of detail, the second the most vertices,
    /// the third the fewest (checked on the full install). A part with another count has one choice.
    /// </summary>
    public static ArchiveEntry? Pick(IReadOnlyList<ArchiveEntry> entries, PartDetail detail) => entries.Count switch
    {
        0 => null,
        3 => entries[detail switch
        {
            PartDetail.High => 1,
            PartDetail.Medium => 0,
            _ => 2,
        }],
        _ => entries[0],
    };

    /// <summary>Reads and decodes a part: its first drawable with geometry, at its most detailed level.</summary>
    /// <exception cref="InvalidDataException">No model has that name, or it does not decode.</exception>
    public Model Load(string label, PartDetail detail, CancellationToken cancellationToken = default)
    {
        var key = (label.ToLowerInvariant(), detail);
        lock (_gate)
        {
            if (_models.TryGetValue(key, out Model? known))
            {
                return known;
            }
        }

        ArchiveEntry entry = Pick(Entries(label), detail) ?? throw new InvalidDataException($"No model in this archive is called {label}.");
        cancellationToken.ThrowIfCancellationRequested();
        ResourceData resource = ResourceAssembler.Assemble(Source, Index, entry, cancellationToken: cancellationToken);
        ModelResource models = ModelResource.TryRead(resource, Names) ?? throw new InvalidDataException($"{label} does not read as a model.");
        DrawableInfo drawable = models.Drawables.FirstOrDefault(d => d.Lods.Count > 0) ?? throw new InvalidDataException($"{label} has no geometry.");
        Model model = models.Decode(drawable, drawable.Lods[0], Names, Rules, ModelResource.TexturesUndecoded, Textures);
        lock (_gate)
        {
            if (_models.Count >= MaxCached)
            {
                _models.Clear();
            }

            _models[key] = model;
        }

        return model;
    }

    /// <summary>The skeleton of the model with this name (a body fragment such as "ambient_malebody"), or null.</summary>
    public Skeleton? Skeleton(string label)
    {
        lock (_gate)
        {
            if (_skeletons.TryGetValue(label, out Skeleton? known))
            {
                return known;
            }
        }

        Skeleton? skeleton = null;
        foreach (ArchiveEntry entry in Entries(label))
        {
            try
            {
                ResourceData system = ResourceAssembler.Assemble(Source, Index, entry, includeGraphics: false);
                if (ModelResource.TryRead(system) is { } models && models.Drawables.Select(models.SkeletonOf).FirstOrDefault(s => s is not null) is { } found)
                {
                    skeleton = found;
                    break;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                // Try the next entry of that name.
            }
        }

        lock (_gate)
        {
            _skeletons[label] = skeleton;
        }

        return skeleton;
    }

    /// <summary>The texture with this asset key wherever the lookup finds it, or null.</summary>
    public TextureHit? Texture(ulong key) => key == 0 ? null : Textures?.Find(new TextureRef(null, null, key));

    private static Dictionary<string, ArchiveEntry[]> Build(ArchiveIndex index) =>
        index.Entries
            .Where(e => e.Category == EntryCategory.Models && e.Label is { Length: > 0 })
            .GroupBy(e => e.Label!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Offset).ToArray(), StringComparer.OrdinalIgnoreCase);
}
