using System.Runtime.CompilerServices;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Characters;

/// <summary>One drawable an outfit puts on, with the textures and tint it is worn with.</summary>
/// <param name="Category">The slot it fills (a name hash: "shoes", "HAIR"…).</param>
/// <param name="Item">The item the outfit names.</param>
/// <param name="Variant">The variant worn (<see cref="Wardrobe.Base"/> unless the outfit says otherwise).</param>
/// <param name="DrawableKey">The drawable dictionary's asset key, or 0 if no item in the chain names one.</param>
/// <param name="Drawable">Its name where the archive has a model of that name, otherwise null.</param>
/// <param name="Colour">The colour map to draw it with, 0 for its own.</param>
/// <param name="Normal">The normal map to draw it with, 0 for its own.</param>
/// <param name="Tint">An RGB colour (0xRRGGBB) the item sets, or null.</param>
public sealed record WardrobePart(uint Category, uint Item, uint Variant, ulong DrawableKey, string? Drawable, ulong Colour, ulong Normal, uint? Tint)
{
    /// <summary>The drawable's name, or its key where no model has that name.</summary>
    public string DrawableText => Drawable ?? (DrawableKey == 0 ? "nothing" : $"0x{DrawableKey:X16}");
}

/// <summary>A character: one wardrobe, named from the parts that are its own. Its items are read when it is shown.</summary>
/// <param name="EntryOffset">The wardrobe's entry in its archive.</param>
/// <param name="Name">"cs_artim", "crm_dog_poodlestandard_f_00", or for an ambient person their body and a number.</param>
/// <param name="Body">The body code most of its parts are made for ("mr1" a man, "fr1" a woman…), or null (animals).</param>
/// <param name="Named">True if the name comes from its parts; false for the made-up ones of ambient people.</param>
public sealed record CharacterInfo(long EntryOffset, string Name, string? Body, bool Named)
{
    /// <summary>"man", "dog"…: what the character is, for lists.</summary>
    public string Kind => Body is null ? WardrobeCatalogue.AnimalKind(Name) : WardrobeCatalogue.BodyText(Body);
}

/// <summary>What one wardrobe adds to a catalogue's indexes: its ids and the drawables it names, without its items.</summary>
/// <param name="Drawables">The drawables' asset keys, each once, ascending.</param>
public sealed record WardrobeSummary(long EntryOffset, uint[] Items, uint[] Outfits, ulong[] Drawables)
{
    public static WardrobeSummary Of(Wardrobe wardrobe) => new(
        wardrobe.EntryOffset,
        [.. wardrobe.Items.Select(i => i.Id)],
        [.. wardrobe.Outfits.Select(o => o.Id)],
        [.. wardrobe.Items.SelectMany(i => i.Layers).Select(l => l.Drawable).Where(k => k != 0).Distinct().Order()]);
}

/// <summary>
/// Every wardrobe of an archive, kept small: the characters and their names, which wardrobe
/// defines each item and outfit (an outfit may name items another wardrobe defines), and which
/// wardrobes name each drawable, all as sorted arrays (about 10 MB for packs.rpf's 2,715). A
/// wardrobe's items are read from the archive when they are asked for, and the last few kept.
/// Thread-safe.
/// </summary>
public sealed class WardrobeCatalogue
{
    private const int MaxDepth = 16;
    private const int KeptWardrobes = 64;

    private static readonly ConditionalWeakTable<ArchiveIndex, Task<WardrobeCatalogue>> ByIndex = [];

    private readonly long[] _offsets;
    private readonly CharacterInfo[] _bySlot;
    private readonly ulong[] _items;
    private readonly ulong[] _outfits;
    private readonly ulong[] _wornKeys;
    private readonly int[] _wornSlots;
    private readonly IReadOnlyDictionary<ulong, string> _names;
    private readonly Func<long, Wardrobe?> _load;
    private readonly Dictionary<int, (Wardrobe? Wardrobe, long Used)> _kept = [];
    private readonly Lock _gate = new();
    private long _clock;

    /// <param name="offsets">Each wardrobe's entry, ascending: a wardrobe's slot is its place here.</param>
    /// <param name="bySlot">Each wardrobe's character, in slot order.</param>
    /// <param name="items">(item id &lt;&lt; 32) | slot of the first wardrobe defining it, ascending.</param>
    /// <param name="outfits">The same for outfits.</param>
    /// <param name="wornKeys">Drawable keys, ascending, once per wardrobe naming them.</param>
    /// <param name="wornSlots">The wardrobe naming each of <paramref name="wornKeys"/>.</param>
    /// <param name="load">Reads the wardrobe at an entry offset, or returns null.</param>
    internal WardrobeCatalogue(long[] offsets, CharacterInfo[] bySlot, ulong[] items, ulong[] outfits, ulong[] wornKeys, int[] wornSlots,
        IReadOnlyDictionary<ulong, string> names, Func<long, Wardrobe?> load)
    {
        _offsets = offsets;
        _bySlot = bySlot;
        _items = items;
        _outfits = outfits;
        _wornKeys = wornKeys;
        _wornSlots = wornSlots;
        _names = names;
        _load = load;
        Characters = [.. bySlot.OrderByDescending(c => c.Named).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A catalogue of wardrobes already read, all kept.</summary>
    /// <param name="names">Drawable names by asset key, from the archive's models.</param>
    public WardrobeCatalogue(IReadOnlyList<Wardrobe> wardrobes, IReadOnlyDictionary<ulong, string>? names = null)
        : this(Index([.. wardrobes.Select(WardrobeSummary.Of)], names ?? new Dictionary<ulong, string>()), names ?? new Dictionary<ulong, string>(), Lookup(wardrobes))
    {
    }

    private WardrobeCatalogue(Indexes indexes, IReadOnlyDictionary<ulong, string> names, Func<long, Wardrobe?> load)
        : this(indexes.Offsets, indexes.BySlot, indexes.Items, indexes.Outfits, indexes.WornKeys, indexes.WornSlots, names, load)
    {
    }

    public static WardrobeCatalogue Empty { get; } = new([]);

    /// <summary>One per wardrobe: named characters first, by name.</summary>
    public IReadOnlyList<CharacterInfo> Characters { get; }

    /// <summary>Items and outfits indexed, and drawable references: what the catalogue holds besides its names.</summary>
    public (int Items, int Outfits, int Worn) Counts => (_items.Length, _outfits.Length, _wornKeys.Length);

    internal long[] Offsets => _offsets;

    internal CharacterInfo[] BySlot => _bySlot;

    internal ulong[] ItemIndex => _items;

    internal ulong[] OutfitIndex => _outfits;

    internal ulong[] WornKeys => _wornKeys;

    internal int[] WornSlots => _wornSlots;

    /// <summary>The name of a drawable by its asset key, if the archive has a model of that name.</summary>
    public string? DrawableName(ulong key) => key != 0 && _names.TryGetValue(key, out string? name) ? name : null;

    /// <summary>Model names by asset key: every labelled model entry of the index.</summary>
    public static Dictionary<ulong, string> ModelNames(ArchiveIndex index)
    {
        var names = new Dictionary<ulong, string>();
        foreach (ArchiveEntry entry in index.Entries)
        {
            if (entry.Category == EntryCategory.Models && entry.Label is { Length: > 0 } label)
            {
                names.TryAdd(Murmur3.AssetKey(label), label);
            }
        }

        return names;
    }

    /// <summary>
    /// The archive's catalogue, made once in the background and shared by whoever asks: from
    /// <paramref name="cache"/> when it holds one for this version of the archive, otherwise read
    /// (and then cached).
    /// </summary>
    public static Task<WardrobeCatalogue> For(IByteSource archive, ArchiveIndex index, WardrobeCatalogueCache? cache = null) =>
        ByIndex.GetValue(index, i => Task.Run(() => archive is FileByteSource file
            ? WardrobeCatalogueCache.LoadOrBuild(file, i, cache)
            : Read(archive, i)));

    /// <summary>
    /// True if the archive has models that look like characters' parts (a body code such as
    /// "_mr1_", or an animal's "crm_…_f_00_…"): only those archives are worth reading wardrobes from.
    /// </summary>
    public static bool HasCharacterParts(ArchiveIndex index) =>
        index.Entries.Any(e => e.Content == ContentKind.DrawableDictionary && e.Label is { } label
            && (label.Contains("_mr1_", StringComparison.Ordinal) || label.Contains("_fr1_", StringComparison.Ordinal) || CharacterPrefix(label) is not null));

    /// <summary>
    /// Reads every wardrobe among the archive's metadata resources (on a few threads) and keeps
    /// only what the indexes need; wardrobes are read again when asked for.
    /// </summary>
    public static WardrobeCatalogue Read(IByteSource archive, ArchiveIndex index, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArchiveEntry[] entries = [.. index.Entries.Where(e => e.Content == ContentKind.Metadata)];
        var found = new WardrobeSummary?[entries.Length];
        int done = 0;

        // Few threads: every resource read is a burst of buffers, and more at once leave the
        // process holding more memory after they are freed.
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 4) };
        Parallel.For(0, entries.Length, options, () => new MetaView(), (i, _, view) =>
        {
            if (ReadOne(archive, index, entries[i], view, cancellationToken) is { } wardrobe)
            {
                found[i] = WardrobeSummary.Of(wardrobe);
            }

            int count = Interlocked.Increment(ref done);
            if (count % 256 == 0)
            {
                progress?.Report(count * 100 / Math.Max(1, entries.Length));
            }

            return view;
        }, _ => { });

        Dictionary<ulong, string> names = ModelNames(index);
        return new WardrobeCatalogue(Index([.. found.OfType<WardrobeSummary>()], names), names, Reader(archive, index));
    }

    /// <summary>A catalogue made from indexes a cache kept, reading wardrobes from the archive.</summary>
    internal static WardrobeCatalogue FromIndexes(IByteSource archive, ArchiveIndex index, long[] offsets, CharacterInfo[] bySlot, ulong[] items, ulong[] outfits, ulong[] wornKeys, int[] wornSlots) =>
        new(offsets, bySlot, items, outfits, wornKeys, wornSlots, ModelNames(index), Reader(archive, index));

    /// <summary>Reads one wardrobe by its entry offset.</summary>
    private static Func<long, Wardrobe?> Reader(IByteSource archive, ArchiveIndex index)
    {
        var entries = new Dictionary<long, ArchiveEntry>();
        foreach (ArchiveEntry entry in index.Entries)
        {
            if (entry.Content is ContentKind.Metadata or ContentKind.Wardrobe)
            {
                entries.TryAdd(entry.Offset, entry);
            }
        }

        return offset => entries.TryGetValue(offset, out ArchiveEntry? entry) ? ReadOne(archive, index, entry, new MetaView(), default) : null;
    }

    private static Wardrobe? ReadOne(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, MetaView view, CancellationToken cancellationToken)
    {
        try
        {
            ResourceData resource = MetaResource.Assemble(archive, index, entry, cancellationToken);
            return view.Open(resource) && view.HasBlockOfType(Wardrobe.RootType) ? Wardrobe.Read(view, entry.Offset) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null; // not a wardrobe, or one that cannot be read
        }
    }

    private static Func<long, Wardrobe?> Lookup(IReadOnlyList<Wardrobe> wardrobes)
    {
        var byOffset = new Dictionary<long, Wardrobe>();
        foreach (Wardrobe wardrobe in wardrobes)
        {
            byOffset.TryAdd(wardrobe.EntryOffset, wardrobe);
        }

        return offset => byOffset.GetValueOrDefault(offset);
    }

    /// <summary>The character whose wardrobe is at this entry, or null.</summary>
    public CharacterInfo? CharacterAt(long entryOffset) => SlotOf(entryOffset) is int slot and >= 0 ? _bySlot[slot] : null;

    /// <summary>A character's wardrobe, read from the archive (or kept from the last few asked for); null if it cannot be read.</summary>
    public Wardrobe? WardrobeOf(CharacterInfo character) => SlotOf(character.EntryOffset) is int slot and >= 0 ? Load(slot) : null;

    /// <summary>The characters whose items name this drawable (by name), their own characters first.</summary>
    public IReadOnlyList<CharacterInfo> Wearing(string drawable)
    {
        var wearing = new HashSet<CharacterInfo>();
        ulong key = Murmur3.AssetKey(drawable);
        for (int i = LowerBound(_wornKeys, key); i < _wornKeys.Length && _wornKeys[i] == key; i++)
        {
            wearing.Add(_bySlot[_wornSlots[i]]);
        }

        // And the character its name starts with ("cs_artim" for "cs_artim_head_…", whose look
        // may use a shared head with its own textures).
        string? prefix = CharacterPrefix(drawable);
        if (prefix is not null)
        {
            wearing.UnionWith(_bySlot.Where(c => c.Name.Equals(prefix, StringComparison.OrdinalIgnoreCase) || c.Name.StartsWith(prefix + " (", StringComparison.OrdinalIgnoreCase)));
        }

        return [.. wearing
            .OrderByDescending(c => prefix is not null && c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.Named)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The item with this id: the wardrobe's own first, then the first wardrobe defining it.</summary>
    public WardrobeItem? Item(uint id, Wardrobe? wardrobe = null) =>
        wardrobe?.ItemById(id) ?? (Owner(_items, id) is int slot and >= 0 ? Load(slot)?.ItemById(id) : null);

    /// <summary>The outfit with this id: the wardrobe's own first, then the first wardrobe defining it.</summary>
    public WardrobeOutfit? Outfit(uint id, Wardrobe? wardrobe = null) =>
        wardrobe?.OutfitById(id) ?? (Owner(_outfits, id) is int slot and >= 0 ? Load(slot)?.OutfitById(id) : null);

    /// <summary>
    /// A wardrobe's whole looks: outfits no other outfit of it includes, those with the most parts
    /// first (a character's full look before a lone accessory set).
    /// </summary>
    public IReadOnlyList<WardrobeOutfit> Looks(Wardrobe wardrobe)
    {
        var included = new HashSet<uint>();
        foreach (WardrobeOutfit outfit in wardrobe.Outfits)
        {
            foreach (WardrobeRef part in outfit.Parts)
            {
                if (Outfit(part.Id, wardrobe) is not null)
                {
                    included.Add(part.Id);
                }
            }
        }

        return [.. wardrobe.Outfits.Where(o => !included.Contains(o.Id))
            .Select(o => (Outfit: o, Count: Resolve(wardrobe, o).Count(p => p.DrawableKey != 0)))
            .Where(o => o.Count > 0)
            .OrderByDescending(o => o.Count)
            .Select(o => o.Outfit)];
    }

    /// <summary>Every drawable an outfit puts on, its included outfits followed, in order.</summary>
    public IReadOnlyList<WardrobePart> Resolve(Wardrobe wardrobe, WardrobeOutfit outfit) => Resolve(wardrobe, outfit, out _);

    /// <inheritdoc cref="Resolve(Wardrobe, WardrobeOutfit)"/>
    /// <param name="missing">How many parts name an item or outfit no wardrobe has.</param>
    public IReadOnlyList<WardrobePart> Resolve(Wardrobe wardrobe, WardrobeOutfit outfit, out int missing)
    {
        var parts = new List<WardrobePart>();
        var seen = new HashSet<uint>();
        int unknown = 0;
        Walk(outfit, 0);
        missing = unknown;
        return parts;

        void Walk(WardrobeOutfit current, int depth)
        {
            if (depth > MaxDepth || !seen.Add(current.Id))
            {
                return;
            }

            foreach (WardrobeRef reference in current.Parts)
            {
                if (Outfit(reference.Id, wardrobe) is { } nested)
                {
                    Walk(nested, depth + 1);
                }
                else if (Wear(reference.Id, reference.Variant, wardrobe) is { } part)
                {
                    parts.Add(part);
                }
                else
                {
                    unknown++;
                }
            }
        }
    }

    /// <summary>
    /// An item worn in a variant: its layer for that variant (or <see cref="Wardrobe.Base"/>),
    /// with what each item it is built on sets where it sets nothing itself. Null if the item is unknown.
    /// </summary>
    public WardrobePart? Wear(uint id, uint variant, Wardrobe? wardrobe = null)
    {
        WardrobeItem? item = Item(id, wardrobe);
        if (item is null)
        {
            return null;
        }

        uint wanted = variant == 0 ? Wardrobe.Base : variant;
        List<WardrobeItem> chain = Chain(item, wardrobe);

        // The variant asked for if any item of the chain has it, otherwise the base one.
        if (!chain.Any(c => c.Layers.Any(l => l.Variant == wanted)))
        {
            wanted = Wardrobe.Base;
        }

        ulong drawable = 0, colour = 0, normal = 0;
        uint category = 0;
        uint? tint = null;
        foreach (WardrobeItem link in chain)
        {
            category = category == 0 ? link.Category : category;
            tint ??= link.Tint;
            WardrobeLayer? layer = link.Layers.FirstOrDefault(l => l.Variant == wanted) ?? (link.Layers.Count == 1 ? link.Layers[0] : null);
            if (layer is null)
            {
                continue;
            }

            drawable = drawable == 0 ? layer.Drawable : drawable;
            colour = colour == 0 ? layer.Colour : colour;
            normal = normal == 0 ? layer.Normal : normal;
        }

        return new WardrobePart(category, id, wanted, drawable, DrawableName(drawable), colour, normal, tint);
    }

    /// <summary>The variants an item can be worn in, base first: those any item of its chain has a layer for.</summary>
    public IReadOnlyList<uint> Variants(uint id, Wardrobe? wardrobe = null)
    {
        var variants = new List<uint> { Wardrobe.Base };
        if (Item(id, wardrobe) is { } item)
        {
            foreach (WardrobeItem link in Chain(item, wardrobe))
            {
                foreach (WardrobeLayer layer in link.Layers)
                {
                    if (!variants.Contains(layer.Variant))
                    {
                        variants.Add(layer.Variant);
                    }
                }
            }
        }

        return variants;
    }

    /// <summary>
    /// Items of the wardrobe that can stand in for a worn one: those in the same category that
    /// show a drawable, the worn one included. What a slot picker offers.
    /// </summary>
    public IReadOnlyList<WardrobePart> Alternatives(Wardrobe wardrobe, uint category)
    {
        var seen = new HashSet<(ulong, ulong, ulong)>();
        var parts = new List<WardrobePart>();
        foreach (WardrobeItem item in wardrobe.Items)
        {
            if (Wear(item.Id, Wardrobe.Base, wardrobe) is { DrawableKey: not 0 } part && part.Category == category && seen.Add((part.DrawableKey, part.Colour, part.Normal)))
            {
                parts.Add(part);
            }
        }

        return parts;
    }

    private List<WardrobeItem> Chain(WardrobeItem item, Wardrobe? wardrobe)
    {
        var chain = new List<WardrobeItem>();
        for (WardrobeItem? at = item; at is not null && chain.Count < MaxDepth && !chain.Contains(at); at = at.Parent == 0 ? null : Item(at.Parent, wardrobe))
        {
            chain.Add(at);
        }

        return chain;
    }

    private int SlotOf(long entryOffset)
    {
        int slot = Array.BinarySearch(_offsets, entryOffset);
        return slot >= 0 ? slot : -1;
    }

    /// <summary>The slot of the first wardrobe defining <paramref name="id"/> in a packed index, or -1.</summary>
    private static int Owner(ulong[] index, uint id)
    {
        int at = LowerBound(index, (ulong)id << 32);
        return at < index.Length && (uint)(index[at] >> 32) == id ? (int)(uint)index[at] : -1;
    }

    /// <summary>The first position whose value is at least <paramref name="value"/>.</summary>
    private static int LowerBound(ulong[] values, ulong value)
    {
        int low = 0, high = values.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (values[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>The wardrobe in a slot: kept if read lately, otherwise read (and the least recently used of too many dropped).</summary>
    private Wardrobe? Load(int slot)
    {
        lock (_gate)
        {
            if (_kept.TryGetValue(slot, out var kept))
            {
                _kept[slot] = (kept.Wardrobe, ++_clock);
                return kept.Wardrobe;
            }
        }

        Wardrobe? wardrobe = _load(_offsets[slot]);
        lock (_gate)
        {
            if (_kept.Count >= KeptWardrobes)
            {
                int oldest = _kept.MinBy(k => k.Value.Used).Key;
                _kept.Remove(oldest);
            }

            _kept[slot] = (wardrobe, ++_clock);
        }

        return wardrobe;
    }

    /// <summary>The sorted arrays a catalogue keeps, made from its wardrobes' summaries.</summary>
    private sealed record Indexes(long[] Offsets, CharacterInfo[] BySlot, ulong[] Items, ulong[] Outfits, ulong[] WornKeys, int[] WornSlots);

    private static Indexes Index(IReadOnlyList<WardrobeSummary> summaries, IReadOnlyDictionary<ulong, string> names)
    {
        WardrobeSummary[] ordered = [.. summaries.OrderBy(s => s.EntryOffset)];
        long[] offsets = [.. ordered.Select(s => s.EntryOffset)];

        ulong[] items = Packed(ordered, s => s.Items);
        ulong[] outfits = Packed(ordered, s => s.Outfits);

        // (drawable, wardrobe) once each, by drawable.
        int worn = ordered.Sum(s => s.Drawables.Length);
        var pairs = new (ulong Key, int Slot)[worn];
        int at = 0;
        for (int slot = 0; slot < ordered.Length; slot++)
        {
            foreach (ulong key in ordered[slot].Drawables)
            {
                pairs[at++] = (key, slot);
            }
        }

        Array.Sort(pairs);
        ulong[] wornKeys = [.. pairs.Select(p => p.Key)];
        int[] wornSlots = [.. pairs.Select(p => p.Slot)];
        return new Indexes(offsets, Name(ordered, wornKeys, names), items, outfits, wornKeys, wornSlots);
    }

    /// <summary>Each id once, with the first (lowest) slot defining it: (id &lt;&lt; 32) | slot, ascending.</summary>
    private static ulong[] Packed(WardrobeSummary[] ordered, Func<WardrobeSummary, uint[]> ids)
    {
        var packed = new List<ulong>(ordered.Sum(s => ids(s).Length));
        for (int slot = 0; slot < ordered.Length; slot++)
        {
            foreach (uint id in ids(ordered[slot]))
            {
                packed.Add(((ulong)id << 32) | (uint)slot);
            }
        }

        packed.Sort();
        var first = new List<ulong>(packed.Count);
        foreach (ulong value in packed)
        {
            if (first.Count == 0 || (uint)(first[^1] >> 32) != (uint)(value >> 32))
            {
                first.Add(value);
            }
        }

        return [.. first];
    }

    /// <summary>
    /// Names each wardrobe after the prefix its own parts (those no other wardrobe names) share
    /// most, else the one all its parts share; an ambient person by its body and slot.
    /// </summary>
    private static CharacterInfo[] Name(WardrobeSummary[] ordered, ulong[] wornKeys, IReadOnlyDictionary<ulong, string> names)
    {
        string? NameOf(ulong key) => names.TryGetValue(key, out string? name) ? name : null;
        int Users(ulong key)
        {
            int start = LowerBound(wornKeys, key), end = start;
            while (end < wornKeys.Length && wornKeys[end] == key)
            {
                end++;
            }

            return end - start;
        }

        var characters = new CharacterInfo[ordered.Length];
        var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int w = 0; w < ordered.Length; w++)
        {
            string[] drawables = [.. ordered[w].Drawables.Select(NameOf).OfType<string>()];

            // The body its parts are made for. Accessories of the regular build ("fr1") are shared
            // by every build, so a heavy or a child's build that any part names wins.
            string? body = drawables
                .Select(n => n.Split('_').Select(BodyCode).FirstOrDefault(c => c is not null))
                .OfType<string>()
                .GroupBy(c => c)
                .OrderByDescending(g => g.Key[1] != 'r')
                .ThenByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();

            string[] own = [.. ordered[w].Drawables.Where(k => Users(k) == 1).Select(NameOf).OfType<string>()];
            string? prefix = MostCommon(own) ?? MostCommon(drawables);
            string name = prefix ?? $"{BodyText(body)} {w + 1:D4}";
            int count = taken.GetValueOrDefault(name);
            taken[name] = count + 1;
            characters[w] = new CharacterInfo(ordered[w].EntryOffset, count == 0 ? name : $"{name} ({count + 1})", body, prefix is not null);
        }

        return characters;

        static string? MostCommon(IEnumerable<string> names) =>
            names.Select(CharacterPrefix).OfType<string>().GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Length).Select(g => g.Key).FirstOrDefault();
    }

    /// <summary>
    /// The part of a drawable's name before what the part is: "cs_artim" for
    /// "cs_artim_head_mr1_cau_000_m_eyes_full", "crm_dog_poodlestandard_f_00" for
    /// "crm_dog_poodlestandard_f_00_body_00"; null for a part anyone may wear
    /// ("tshirtcrewneck_mr1_000_…", "head_mr1_cau_000_m_full").
    /// </summary>
    public static string? CharacterPrefix(string? drawable)
    {
        if (string.IsNullOrEmpty(drawable))
        {
            return null;
        }

        string[] words = drawable.Split('_');
        for (int i = 0; i < words.Length; i++)
        {
            // A person's part: "<character>_<kind>_<body code>_…".
            if (BodyCode(words[i]) is not null)
            {
                return i >= 2 ? string.Join('_', words[..(i - 1)]) : null;
            }

            // An animal's part: "<group>_<species>_<breed>_<sex>_<number>_<part>_…".
            if (i >= 2 && words[0].Length == 3 && words[0].StartsWith("cr", StringComparison.Ordinal) && words[i] is "m" or "f" && i + 1 < words.Length && words[i + 1].Length == 2 && words[i + 1].All(char.IsAsciiDigit))
            {
                return string.Join('_', words[..(i + 2)]);
            }
        }

        return null;
    }

    /// <summary>"mr1", "fr1", "mb1"…: a body code (sex, build, version), or null.</summary>
    public static string? BodyCode(string word) =>
        word.Length == 3 && word[0] is 'm' or 'f' && word[1] is 'r' or 'b' or 'o' or 'k' or 'c' or 'i' && char.IsAsciiDigit(word[2]) ? word : null;

    /// <summary>What a category hash is called, where it is known.</summary>
    public static string CategoryName(uint category) => Known.TryGetValue(category, out string? name) ? name : $"0x{category:X8}";

    /// <summary>What a variant hash is called, where it is known.</summary>
    public static string VariantName(uint variant) => Known.TryGetValue(variant, out string? name) ? name : $"0x{variant:X8}";

    /// <summary>Category and variant names that matched hashes on the full install.</summary>
    private static readonly Dictionary<uint, string> Known = Named(
        "BASE", "LEFT", "RIGHT",
        "shoes", "pants", "HAIR", "eyes", "teeth", "tshirts", "boots", "shirts", "shorts", "tanktops", "gloves", "fullbody");

    private static Dictionary<uint, string> Named(params string[] names)
    {
        var map = new Dictionary<uint, string>();
        foreach (string name in names)
        {
            map.TryAdd(Joaat.HashName(name), name);
        }

        return map;
    }

    /// <summary>"man", "woman", "heavy man"… for a body code; "character" when there is none.</summary>
    public static string BodyText(string? body) => body switch
    {
        null => "character",
        _ => (body[1] switch
        {
            'b' => "built ",
            'o' => "heavy ",
            _ => string.Empty,
        }) + (body[1] switch
        {
            'k' or 'c' => body[0] == 'm' ? "boy" : "girl",
            'i' => "infant",
            _ => body[0] == 'm' ? "man" : "woman",
        }),
    };

    /// <summary>"dog", "fish"…: the second word of an animal's name ("crm_dog_poodlestandard_f_00"), or "animal".</summary>
    public static string AnimalKind(string name)
    {
        string[] words = name.Split('_');
        return words.Length >= 3 && words[0].Length == 3 && words[0].StartsWith("cr", StringComparison.Ordinal) ? words[1] : "animal";
    }
}
