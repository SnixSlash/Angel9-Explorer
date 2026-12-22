using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Textures;

/// <summary>A drawable whose materials use textures.</summary>
/// <param name="EntryOffset">The model resource it is in, by the entry's offset in the archive.</param>
/// <param name="Drawable">Its index among the resource's drawables.</param>
/// <param name="Name">The drawable's name without its type suffix.</param>
/// <param name="FirstRef">Its first texture in <see cref="ArchiveTextureUsage.Refs"/>.</param>
/// <param name="RefCount">How many textures it uses, each once.</param>
public readonly record struct UsageModel(long EntryOffset, int Drawable, string Name, int FirstRef, int RefCount);

/// <summary>One texture a drawable uses.</summary>
/// <param name="Texture">Index into <see cref="ArchiveTextureUsage.Keys"/> and the lists beside it.</param>
public readonly record struct UsageRef(int Texture);

/// <summary>How far <see cref="ArchiveTextureUsage.Harvest"/> has got.</summary>
public readonly record struct UsageProgress(int Done, int Total);

/// <summary>
/// Which textures the models in one archive use: every drawable of every drawable, fragment and
/// drawable dictionary, with each texture its materials refer to (asset key, name hash and, when
/// stored as text, name). Also the names of the textures the archive's texture dictionaries and
/// models embed, and names guessed for the others from the models' names. Built by reading only
/// the system part of each resource.
/// </summary>
public sealed class ArchiveTextureUsage
{
    /// <summary>Bump when harvesting would find something different, so cached results are rebuilt.</summary>
    public const int Version = 4;

    /// <summary>Resources read in parallel before their results join the tables.</summary>
    private const int HarvestBatch = 4096;

    private readonly UsageModel[] _models;
    private readonly UsageRef[] _refs;
    private readonly ulong[] _keys;
    private readonly uint[] _hashes;
    private readonly int[] _textureNames;
    private readonly int[] _textureParameters;
    private readonly string[] _names;
    private readonly uint[] _parameters;

    internal ArchiveTextureUsage(
        string archivePath,
        FileStamp stamp,
        UsageModel[] models,
        UsageRef[] refs,
        ulong[] keys,
        uint[] hashes,
        int[] textureNames,
        int[] textureParameters,
        string[] names,
        uint[] parameters,
        string[] embeddedNames,
        string[] guessedNames,
        int resources,
        int failed)
    {
        ArchivePath = archivePath;
        Stamp = stamp;
        _models = models;
        _refs = refs;
        _keys = keys;
        _hashes = hashes;
        _textureNames = textureNames;
        _textureParameters = textureParameters;
        _names = names;
        _parameters = parameters;
        EmbeddedNames = embeddedNames;
        GuessedNames = guessedNames;
        ResourcesRead = resources;
        ResourcesFailed = failed;
    }

    public string ArchivePath { get; }

    /// <summary>The archive's size and time when it was read.</summary>
    public FileStamp Stamp { get; }

    /// <summary>Drawables that use at least one texture, in archive order.</summary>
    public IReadOnlyList<UsageModel> Models => _models;

    public IReadOnlyList<UsageRef> Refs => _refs;

    /// <summary>The asset keys of the textures used, 0 where a material keeps none.</summary>
    public IReadOnlyList<ulong> Keys => _keys;

    internal ulong[] KeyArray => _keys;

    /// <summary>The name hashes (joaat) of the textures used, 0 where a material keeps none; same order as <see cref="Keys"/>.</summary>
    public IReadOnlyList<uint> Hashes => _hashes;

    /// <summary>Per texture, its name in <see cref="Names"/> when a material keeps it as text; -1 otherwise.</summary>
    public IReadOnlyList<int> TextureNames => _textureNames;

    /// <summary>
    /// Per texture, the shader parameter (in <see cref="Parameters"/>) it fills where it is first
    /// used: a texture is the same kind of map wherever it is used, so one per texture is kept
    /// rather than one per use (ten million uses in the full game's largest archive).
    /// </summary>
    public IReadOnlyList<int> TextureParameters => _textureParameters;

    /// <summary>Texture names that materials keep as text.</summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>Shader parameter hashes (joaat of "diffusetex" and so on), 0 for a slot no parameter names.</summary>
    public IReadOnlyList<uint> Parameters => _parameters;

    /// <summary>Names of the textures the archive's texture dictionaries and models embed.</summary>
    public IReadOnlyList<string> EmbeddedNames { get; }

    /// <summary>
    /// Names of used textures that materials keep only as hashes, recovered from the models'
    /// names; each matches both stored hashes (see <see cref="TextureNameGuesser"/>).
    /// </summary>
    public IReadOnlyList<string> GuessedNames { get; }

    /// <summary>Model and texture dictionary resources looked at.</summary>
    public int ResourcesRead { get; }

    /// <summary>Of those, how many could not be read.</summary>
    public int ResourcesFailed { get; }

    /// <summary>The name a material keeps as text for this texture, or null.</summary>
    public string? NameOf(int texture) => _textureNames[texture] >= 0 ? _names[_textureNames[texture]] : null;

    /// <summary>The joaat of the shader parameter a texture fills (see <see cref="TextureParameters"/>).</summary>
    public uint ParameterOf(int texture) => _parameters[_textureParameters[texture]];

    /// <summary>A model's textures.</summary>
    public ReadOnlySpan<UsageRef> RefsOf(UsageModel model) => _refs.AsSpan(model.FirstRef, model.RefCount);

    /// <summary>
    /// Reads every model and texture dictionary resource of an archive, several at once. A
    /// resource that cannot be read is counted and skipped.
    /// </summary>
    /// <param name="index">The archive's index; a scan with <see cref="Naming.ContentNamer"/> says which entries are models.</param>
    /// <param name="maxThreads">How many resources to read at once; 0 for every core but one.</param>
    public static ArchiveTextureUsage Harvest(
        IByteSource source,
        ArchiveIndex index,
        string archivePath,
        FileStamp stamp,
        IProgress<UsageProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxThreads = 0)
    {
        ArchiveEntry[] roots = [.. index.Entries.Where(entry => ResourceAssembler.LooksLikeRoot(entry) && entry.Content
            is ContentKind.Drawable or ContentKind.DrawableDictionary or ContentKind.Fragment or ContentKind.TextureDictionary or ContentKind.NotChecked)];
        int done = 0, failed = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxThreads > 0 ? maxThreads : Math.Max(1, Environment.ProcessorCount - 1),
        };
        progress?.Report(new UsageProgress(0, roots.Length));

        // In batches, each added to the compact tables before the next is read: kept whole, the
        // slots of the full game's largest archive (eleven million) held gigabytes until the end.
        var builder = new Builder();
        var found = new Found?[Math.Min(HarvestBatch, roots.Length)];
        for (int start = 0; start < roots.Length; start += HarvestBatch)
        {
            int count = Math.Min(HarvestBatch, roots.Length - start);
            Parallel.For(0, count, options, i =>
            {
                try
                {
                    found[i] = Read(source, index, roots[start + i], cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
                {
                    found[i] = null;
                    Interlocked.Increment(ref failed);
                }

                if (Interlocked.Increment(ref done) % 256 == 0)
                {
                    progress?.Report(new UsageProgress(done, roots.Length));
                }
            });

            for (int i = 0; i < count; i++)
            {
                if (found[i] is { } item)
                {
                    builder.Add(roots[start + i].Offset, item.Drawables, item.Slots, item.TextureNames);
                }

                found[i] = null;
            }
        }

        progress?.Report(new UsageProgress(roots.Length, roots.Length));
        return builder.Build(archivePath, stamp, roots.Length, failed, cancellationToken: cancellationToken);
    }

    /// <summary>What one resource holds: its drawables' texture slots, or the names of the textures it keeps.</summary>
    private sealed record Found(IReadOnlyList<DrawableInfo> Drawables, IReadOnlyList<MaterialTexture> Slots, IReadOnlyList<string> TextureNames);

    private static Found? Read(IByteSource source, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken)
    {
        ResourceData system = ResourceAssembler.Assemble(source, index, root, cancellationToken, includeGraphics: false);
        if (root.Content is ContentKind.TextureDictionary or ContentKind.NotChecked && TextureDictionary.TryRead(system) is { } dictionary)
        {
            return new Found([], [], [.. dictionary.Textures.Select(t => t.Name).Where(n => !PlaceholderNames.IsPlaceholder(n))]);
        }

        if (ModelResource.TryRead(system) is not { } model)
        {
            return null;
        }

        IReadOnlyList<string> embedded = model.EmbeddedTextures() is { } textures
            ? [.. textures.Textures.Select(t => t.Name).Where(n => !PlaceholderNames.IsPlaceholder(n))]
            : [];
        return new Found(model.Drawables, model.TextureSlots(), embedded);
    }

    /// <summary>Collects resources into the flat tables, sharing names, keys and parameters.</summary>
    internal sealed class Builder
    {
        private readonly List<UsageModel> _models = [];
        private readonly List<UsageRef> _refs = [];
        private readonly List<ulong> _keys = [];
        private readonly List<uint> _hashes = [];
        private readonly List<int> _textureNames = [];
        private readonly List<int> _textureParameters = [];
        private readonly Dictionary<(ulong, uint), int> _textureIndex = [];
        private readonly List<string> _names = [];
        private readonly Dictionary<string, int> _nameIndex = new(StringComparer.Ordinal);
        private readonly List<uint> _parameters = [];
        private readonly Dictionary<uint, int> _parameterIndex = [];
        private readonly SortedSet<string> _embedded = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="entryOffset">The resource's entry; resources must come in archive order.</param>
        public void Add(long entryOffset, IReadOnlyList<DrawableInfo> drawables, IReadOnlyList<MaterialTexture> slots, IEnumerable<string> embeddedNames)
        {
            foreach (string name in embeddedNames)
            {
                _embedded.Add(name);
            }

            // Each texture once per drawable, with the first shader parameter it fills: one
            // texture in many materials of a drawable is common.
            var seen = new HashSet<int>();
            for (int d = 0; d < drawables.Count; d++)
            {
                int first = _refs.Count;
                seen.Clear();
                foreach (MaterialTexture slot in slots)
                {
                    if (slot.Drawable != d)
                    {
                        continue;
                    }

                    TextureRef texture = slot.Texture;
                    ulong key = texture.AssetKey ?? 0;
                    uint hash = texture.NameHash ?? 0;
                    if (key == 0 && hash == 0 && texture.Name is null)
                    {
                        continue;
                    }

                    int at = TextureIndex(key, hash, slot.Parameter);
                    if (texture.Name is { } name && _textureNames[at] < 0)
                    {
                        _textureNames[at] = NameIndex(name);
                    }

                    if (seen.Add(at))
                    {
                        _refs.Add(new UsageRef(at));
                    }
                }

                if (_refs.Count > first)
                {
                    _models.Add(new UsageModel(entryOffset, drawables[d].Index, drawables[d].ShortName, first, _refs.Count - first));
                }
            }
        }

        /// <param name="guess">Also guess names for textures known only by hashes, from the models' names (see <see cref="TextureNameGuesser"/>).</param>
        public ArchiveTextureUsage Build(string archivePath, FileStamp stamp, int resources, int failed, bool guess = true, CancellationToken cancellationToken = default)
        {
            string[] guessed = [];
            if (guess)
            {
                // Only textures with both hashes can be checked, and only unnamed ones need it.
                var hashByKey = new Dictionary<ulong, uint>();
                for (int i = 0; i < _keys.Count; i++)
                {
                    if (_keys[i] != 0 && _hashes[i] != 0 && _textureNames[i] < 0)
                    {
                        hashByKey.TryAdd(_keys[i], _hashes[i]);
                    }
                }

                guessed = [.. TextureNameGuesser.Guess(_models.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase), hashByKey, cancellationToken)
                    .Values.Order(StringComparer.Ordinal)];
            }

            return new(
                archivePath,
                stamp,
                [.. _models],
                [.. _refs],
                [.. _keys],
                [.. _hashes],
                [.. _textureNames],
                [.. _textureParameters],
                [.. _names],
                [.. _parameters],
                [.. _embedded],
                guessed,
                resources,
                failed);
        }

        private int TextureIndex(ulong key, uint hash, uint parameter)
        {
            if (!_textureIndex.TryGetValue((key, hash), out int at))
            {
                at = _keys.Count;
                _textureIndex.Add((key, hash), at);
                _keys.Add(key);
                _hashes.Add(hash);
                _textureNames.Add(-1);
                _textureParameters.Add(ParameterIndex(parameter));
            }

            return at;
        }

        private int NameIndex(string name)
        {
            if (!_nameIndex.TryGetValue(name, out int at))
            {
                at = _names.Count;
                _nameIndex.Add(name, at);
                _names.Add(name);
            }

            return at;
        }

        private int ParameterIndex(uint parameter)
        {
            if (!_parameterIndex.TryGetValue(parameter, out int at))
            {
                at = _parameters.Count;
                _parameterIndex.Add(parameter, at);
                _parameters.Add(parameter);
            }

            return at;
        }
    }
}

/// <summary>A drawable that uses a texture, and where to find it.</summary>
/// <param name="EntryOffset">The model resource's entry, by its offset in the archive.</param>
/// <param name="Drawable">The drawable's index in that resource.</param>
public sealed record TextureUser(string ArchivePath, long EntryOffset, int Drawable, string Name)
{
    public string ArchiveName => Path.GetFileName(ArchivePath);

    public override string ToString() => $"{Name} ({ArchiveName})";
}

/// <summary>A texture a model uses, as the usage index knows it.</summary>
/// <param name="Name">The name, if a material keeps it as text or the index found it otherwise.</param>
/// <param name="Parameter">joaat of the first shader parameter it fills, 0 if none names it.</param>
public sealed record UsedTexture(ulong AssetKey, uint NameHash, string? Name, uint Parameter)
{
    public TextureRef Reference => new(Name, NameHash == 0 ? null : NameHash, AssetKey == 0 ? null : AssetKey);

    /// <summary>The shader parameter's name when it is a known one ("diffusetex"), else its hash.</summary>
    public string Role => ShaderParameters.Describe(Parameter);
}

/// <summary>Names of the shader parameters that take textures, as far as they are known.</summary>
public static class ShaderParameters
{
    private static readonly Dictionary<uint, string> Known = BuildKnown();

    /// <summary>"diffusetex", or the hash in hex; "slot" when no parameter names it.</summary>
    public static string Describe(uint parameter) =>
        parameter == 0 ? "slot" : Known.TryGetValue(parameter, out string? name) ? name : $"0x{parameter:X8}";

    private static Dictionary<uint, string> BuildKnown()
    {
        string[] names =
        [
            "diffusetex", "diffusetexture", "diffusetex2", "diffusetex3", "diffusetexture2", "diffusetexture3",
            "bumptex", "bumptexture", "normaltexture", "normaltex",
            "spectex", "speculartex", "speculartexture", "detailtex", "detailtexture", "emissivetex",
            "tintpalettetex", "dirttex", "damagetex", "wrinkletex", "heighttex", "environmenttex",
            "distancemaptex", "platebgtex", "lookuptex", "noisetex", "masktex", "colortex",
        ];
        var known = new Dictionary<uint, string>();
        foreach (string name in names)
        {
            known.TryAdd(Joaat.HashName(name), name);
        }

        known.TryAdd(0x346394EA, "layer 0 diffuse"); // rpf9-explorer: lyr0diffusetex
        known.TryAdd(0x7D4F12E2, "layer 1 diffuse");
        return known;
    }
}

/// <summary>Where the usage index got a texture's name from.</summary>
public enum TextureNameOrigin
{
    /// <summary>A material keeps the name as text.</summary>
    Material,

    /// <summary>A texture dictionary or a model embeds a texture of that name.</summary>
    Embedded,

    /// <summary>Guessed from the names of the models using it; both stored hashes match.</summary>
    Guessed,
}

/// <summary>
/// Which models use which textures, over many archives: from a texture's asset key to the
/// drawables using it, and from a drawable to its textures. Also names textures: a name a
/// material keeps as text, the name of a texture embedded in a dictionary or model, or a name
/// guessed from the models using it (<see cref="TextureNameGuesser"/>) names the texture for
/// every model and pool that refers to it by key. Read-only once built, so it can be shared
/// between threads.
/// </summary>
public sealed class TextureUsageIndex
{
    private readonly ArchiveTextureUsage[] _archives;
    private readonly ulong[][] _keys;
    private readonly int[] _modelBase;
    private readonly Dictionary<ulong, (string Name, TextureNameOrigin Origin)> _names = [];

    // Per key: its first user and how many there are, as model numbers across all archives (and
    // the last one counted). The full list is found by a scan when asked for: keeping it for
    // every key cost 40 MB on the full game, for a list wanted one texture at a time.
    private readonly Dictionary<ulong, (int First, int Last, int Count)> _byKey = [];

    public TextureUsageIndex(IEnumerable<ArchiveTextureUsage> archives)
    {
        _archives = [.. archives];
        _keys = [.. _archives.Select(KeysOf)];
        _modelBase = new int[_archives.Length + 1];
        for (int a = 0; a < _archives.Length; a++)
        {
            _modelBase[a + 1] = _modelBase[a] + _archives[a].Models.Count;
        }

        // Names, surest first: kept as text by materials, embedded textures' names, then guesses.
        foreach (ArchiveTextureUsage archive in _archives)
        {
            for (int t = 0; t < archive.Keys.Count; t++)
            {
                if (archive.NameOf(t) is { } name)
                {
                    _names.TryAdd(Murmur3.AssetKey(name), (name, TextureNameOrigin.Material));
                    if (archive.Keys[t] is not 0 and var key)
                    {
                        _names.TryAdd(key, (name, TextureNameOrigin.Material));
                    }
                }
            }
        }

        foreach (ArchiveTextureUsage archive in _archives)
        {
            foreach (string name in archive.EmbeddedNames)
            {
                _names.TryAdd(Murmur3.AssetKey(name), (name, TextureNameOrigin.Embedded));
            }
        }

        foreach (ArchiveTextureUsage archive in _archives)
        {
            foreach (string name in archive.GuessedNames)
            {
                _names.TryAdd(Murmur3.AssetKey(name), (name, TextureNameOrigin.Guessed));
            }
        }

        // Users by key, in model order. A model lists each texture once, but two of its textures
        // can share a key (the same key with another hash): the model then counts once.
        for (int a = 0; a < _archives.Length; a++)
        {
            ArchiveTextureUsage archive = _archives[a];
            ulong[] keys = _keys[a];
            for (int m = 0; m < archive.Models.Count; m++)
            {
                int number = _modelBase[a] + m;
                foreach (UsageRef reference in archive.RefsOf(archive.Models[m]))
                {
                    if (keys[reference.Texture] is not 0 and var key)
                    {
                        ref (int First, int Last, int Count) users = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_byKey, key, out bool known);
                        if (!known)
                        {
                            users = (number, number, 1);
                        }
                        else if (users.Last != number)
                        {
                            users = (users.First, number, users.Count + 1);
                        }
                    }
                }
            }
        }
    }

    public static TextureUsageIndex Empty { get; } = new([]);

    public IReadOnlyList<ArchiveTextureUsage> Archives => _archives;

    /// <summary>Drawables that use at least one texture.</summary>
    public int ModelCount => _modelBase[^1];

    /// <summary>Distinct textures used, by asset key.</summary>
    public int TextureCount => _byKey.Count;

    /// <summary>Asset keys the index has a name for.</summary>
    public int NameCount => _names.Count;

    /// <summary>The name of the texture with this asset key, if the index knows it.</summary>
    public string? NameOf(ulong key) => _names.TryGetValue(key, out var named) ? named.Name : null;

    /// <summary>Where the name of the texture with this asset key came from, if the index knows it.</summary>
    public TextureNameOrigin? NameOriginOf(ulong key) => _names.TryGetValue(key, out var named) ? named.Origin : null;

    /// <summary>Every texture name the index knows, one per asset key.</summary>
    public IEnumerable<string> Names => _names.Values.Select(named => named.Name);

    /// <summary>How many drawables use the texture with this asset key.</summary>
    public int UserCount(ulong key) => _byKey.TryGetValue(key, out var users) ? users.Count : 0;

    /// <summary>The first drawable that uses the texture with this asset key, in archive order, or null.</summary>
    public TextureUser? FirstUserOf(ulong key) => _byKey.TryGetValue(key, out var users) ? UserOf(users.First) : null;

    /// <summary>
    /// The drawables that use the texture with this asset key, in archive order. Found by going
    /// through the archives that use it: about 20 ms on the full game.
    /// </summary>
    public IReadOnlyList<TextureUser> UsersOf(ulong key)
    {
        if (!_byKey.TryGetValue(key, out var known))
        {
            return [];
        }

        var users = new List<TextureUser>(known.Count);
        var textures = new HashSet<int>();
        for (int a = ArchiveOf(known.First); a < _archives.Length && _modelBase[a] <= known.Last; a++)
        {
            ArchiveTextureUsage archive = _archives[a];
            ulong[] keys = _keys[a];
            textures.Clear();
            for (int t = 0; t < keys.Length; t++)
            {
                if (keys[t] == key)
                {
                    textures.Add(t);
                }
            }

            if (textures.Count == 0)
            {
                continue;
            }

            foreach (UsageModel model in archive.Models)
            {
                foreach (UsageRef reference in archive.RefsOf(model))
                {
                    if (textures.Contains(reference.Texture))
                    {
                        users.Add(new TextureUser(archive.ArchivePath, model.EntryOffset, model.Drawable, model.Name));
                        break;
                    }
                }
            }
        }

        return users;
    }

    /// <summary>The archive that model number <paramref name="model"/> is in.</summary>
    private int ArchiveOf(int model)
    {
        int a = Array.BinarySearch(_modelBase, model);
        a = a >= 0 ? a : ~a - 1;
        while (a + 1 < _archives.Length && _modelBase[a + 1] <= model)
        {
            a++; // past archives without models, which share a base
        }

        return a;
    }

    /// <summary>The textures a drawable uses, named where the index can; empty if it is not indexed.</summary>
    public IReadOnlyList<UsedTexture> TexturesOf(string archivePath, long entryOffset, int drawable)
    {
        foreach (ArchiveTextureUsage archive in _archives)
        {
            if (!SamePath(archive.ArchivePath, archivePath))
            {
                continue;
            }

            int at = FindModel(archive, entryOffset, drawable);
            if (at < 0)
            {
                return [];
            }

            UsageModel model = archive.Models[at];
            var textures = new List<UsedTexture>(model.RefCount);
            foreach (UsageRef reference in archive.RefsOf(model))
            {
                ulong key = archive.Keys[reference.Texture];
                string? name = archive.NameOf(reference.Texture) ?? (key == 0 ? null : NameOf(key));
                textures.Add(new UsedTexture(key, archive.Hashes[reference.Texture], name, archive.ParameterOf(reference.Texture)));
            }

            return textures;
        }

        return [];
    }

    /// <summary>
    /// The asset keys of the textures used by drawables whose name contains <paramref name="text"/>
    /// (any case), and how many drawables matched.
    /// </summary>
    public (HashSet<ulong> Keys, int Models) KeysUsedBy(string text)
    {
        var found = new HashSet<ulong>();
        int matched = 0;
        for (int a = 0; a < _archives.Length; a++)
        {
            ArchiveTextureUsage archive = _archives[a];
            ulong[] keys = _keys[a];
            foreach (UsageModel model in archive.Models)
            {
                if (model.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                    foreach (UsageRef reference in archive.RefsOf(model))
                    {
                        if (keys[reference.Texture] != 0)
                        {
                            found.Add(keys[reference.Texture]);
                        }
                    }
                }
            }
        }

        return (found, matched);
    }

    private TextureUser UserOf(int model)
    {
        int a = ArchiveOf(model);
        ArchiveTextureUsage usage = _archives[a];
        UsageModel m = usage.Models[model - _modelBase[a]];
        return new TextureUser(usage.ArchivePath, m.EntryOffset, m.Drawable, m.Name);
    }

    /// <summary>
    /// The asset key of each of an archive's textures; a name kept as text gives one when the
    /// material keeps no key. The archive's own list when no texture needs that.
    /// </summary>
    private static ulong[] KeysOf(ArchiveTextureUsage archive)
    {
        ulong[] stored = archive.KeyArray;
        if (!archive.TextureNames.Any(name => name >= 0))
        {
            return stored;
        }

        ulong[] keys = new ulong[stored.Length];
        for (int t = 0; t < keys.Length; t++)
        {
            keys[t] = stored[t] != 0 ? stored[t] : archive.NameOf(t) is { } name ? Murmur3.AssetKey(name) : 0;
        }

        return keys;
    }

    private static int FindModel(ArchiveTextureUsage archive, long entryOffset, int drawable)
    {
        // Models are in archive order: find the entry's first by binary search, then its drawable.
        IReadOnlyList<UsageModel> models = archive.Models;
        int low = 0, high = models.Count;
        while (low < high)
        {
            int mid = (low + high) >>> 1;
            if (models[mid].EntryOffset < entryOffset)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        for (int i = low; i < models.Count && models[i].EntryOffset == entryOffset; i++)
        {
            if (models[i].Drawable == drawable)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
