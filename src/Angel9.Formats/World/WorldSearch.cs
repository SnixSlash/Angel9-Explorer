using Angel9.Core.Naming;

namespace Angel9.Formats.World;

/// <summary>A model placed in the world, as search finds it.</summary>
/// <param name="Entities">How many entities place it.</param>
/// <param name="Props">How many batch props place it.</param>
public sealed record WorldModelHit(uint Hash, string Name, bool IsNamed, int Entities, long Props)
{
    public long Placements => Entities + Props;
}

/// <summary>
/// Every model the world places (by entities or prop batches), with how often, searchable by
/// name: words in any order, each matching part of the name; or a hash as 0x12345678.
/// Names come from the world's models and from <paramref name="names"/> (name lists).
/// Built once per world; thread-safe to search.
/// </summary>
public sealed class WorldSearch
{
    private readonly WorldModelHit[] _models;
    private readonly string[] _lower;

    public WorldSearch(WorldIndex world, NameDictionary? names = null)
    {
        var entities = new Dictionary<uint, int>();
        foreach (ref readonly WorldEntity e in world.Entities.AsSpan())
        {
            if (e.Kind != EntityKind.InteriorPlacement)
            {
                entities[e.ArchetypeHash] = entities.GetValueOrDefault(e.ArchetypeHash) + 1;
            }
        }

        var props = new Dictionary<uint, long>();
        foreach (ref readonly PropBatch b in world.Batches.AsSpan())
        {
            props[b.ArchetypeHash] = props.GetValueOrDefault(b.ArchetypeHash) + b.InstanceCount;
        }

        var models = new List<WorldModelHit>(entities.Count + props.Count);
        foreach (uint hash in entities.Keys.Union(props.Keys))
        {
            string? name = world.NameOf(hash) ?? names?.Find(hash);
            models.Add(new WorldModelHit(hash, name ?? $"0x{hash:X8}", name is not null, entities.GetValueOrDefault(hash), props.GetValueOrDefault(hash)));
        }

        models.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        _models = [.. models];
        _lower = [.. _models.Select(m => m.Name.ToLowerInvariant())];
    }

    /// <summary>Models with placements.</summary>
    public int Count => _models.Length;

    /// <summary>
    /// Models whose name holds every word of <paramref name="query"/>: names starting with the
    /// first word come first, then the most placed.
    /// </summary>
    public IReadOnlyList<WorldModelHit> Find(string query, int max = 500)
    {
        string[] words = query.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return [];
        }

        if (words.Length == 1 && TryParseHash(words[0], out uint hash))
        {
            return [.. _models.Where(m => m.Hash == hash)];
        }

        var found = new List<(WorldModelHit Hit, bool Starts)>();
        for (int i = 0; i < _models.Length; i++)
        {
            string name = _lower[i];
            bool all = true;
            foreach (string word in words)
            {
                if (!name.Contains(word, StringComparison.Ordinal))
                {
                    all = false;
                    break;
                }
            }

            if (all)
            {
                found.Add((_models[i], name.StartsWith(words[0], StringComparison.Ordinal)));
            }
        }

        return [.. found
            .OrderByDescending(f => f.Starts)
            .ThenByDescending(f => f.Hit.Placements)
            .ThenBy(f => f.Hit.Name, StringComparer.Ordinal)
            .Take(max)
            .Select(f => f.Hit)];
    }

    /// <summary>The model for a hash, if the world places it.</summary>
    public WorldModelHit? Get(uint hash)
    {
        foreach (WorldModelHit model in _models)
        {
            if (model.Hash == hash)
            {
                return model;
            }
        }

        return null;
    }

    private static bool TryParseHash(string text, out uint hash)
    {
        hash = 0;
        return text.StartsWith("0x", StringComparison.Ordinal) && text.Length is > 2 and <= 10
            && uint.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out hash);
    }
}
