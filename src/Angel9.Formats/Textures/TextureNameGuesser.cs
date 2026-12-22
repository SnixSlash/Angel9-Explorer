using System.Collections.Concurrent;
using Angel9.Core.Hashing;

namespace Angel9.Formats.Textures;

/// <summary>
/// Recovers texture names that materials keep only as hashes, by guessing them from the names
/// of the models that use them. A material stores two hashes of a texture's name: the 32-bit
/// joaat and the 64-bit asset key (MurmurHash3). A guess is taken only when both match, so a
/// wrong name would need a 96-bit coincidence.
/// </summary>
/// <remarks>
/// In the game, texture names are mostly the name of a model, or a run of its words, plus a
/// suffix for the map: "tw4_27_house_14_lod" uses "tw4_27_house_14_lod_ab", "…_nm" and "…_ma".
/// The suffixes were found by trying every one- and two-character suffix on the full game (2026-11-27).
/// </remarks>
public static class TextureNameGuesser
{
    /// <summary>
    /// Suffixes tried after each run of words, most common first: colour (_ab), normal (_nm),
    /// two material maps (_ma, _mb), emissive (_em), then rarer ones; "" for the run alone.
    /// </summary>
    public static IReadOnlyList<string> Suffixes { get; } =
    [
        "", "_ab", "_nm", "_ma", "_mb", "_em", "_id", "_cc", "_dl", "_rr", "_l", "_r", "_b", "_d", "_lod", "_slod",
        "_batchlod", "_batchslod", "_a", "_n", "_s", "_m", "_e", "_h", "_ao", "_tn", "_tm", "_dm", "_hm", "_mk", "_op", "_ds",
    ];

    /// <summary>Names with more words than this are not split into runs (there would be too many).</summary>
    public const int MaxWords = 14;

    /// <summary>
    /// Guesses names for the textures in <paramref name="hashByKey"/> (asset key to joaat hash,
    /// as materials store them) from <paramref name="modelNames"/>.
    /// </summary>
    /// <returns>Each texture named, by asset key; names are lower case.</returns>
    public static Dictionary<ulong, string> Guess(IEnumerable<string> modelNames, IReadOnlyDictionary<ulong, uint> hashByKey, CancellationToken cancellationToken = default)
    {
        var hashes = new HashSet<uint>(hashByKey.Values);
        var stems = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in modelNames)
        {
            AddRuns(name.ToLowerInvariant(), stems);
        }

        var found = new ConcurrentDictionary<ulong, string>();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.ForEach(stems, options, stem =>
        {
            foreach (string suffix in Suffixes)
            {
                string candidate = stem + suffix;
                uint hash = Joaat.HashName(candidate);
                if (hashes.Contains(hash) && hashByKey.TryGetValue(Murmur3.AssetKey(candidate), out uint stored) && stored == hash)
                {
                    found.TryAdd(Murmur3.AssetKey(candidate), candidate);
                }
            }
        });

        return new Dictionary<ulong, string>(found);
    }

    /// <summary>Every run of whole words in an underscore-separated name: "a_b_c" gives a, a_b, a_b_c, b, b_c and c.</summary>
    internal static void AddRuns(string name, HashSet<string> runs)
    {
        string[] words = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > MaxWords)
        {
            return;
        }

        for (int first = 0; first < words.Length; first++)
        {
            for (int end = first + 1; end <= words.Length; end++)
            {
                runs.Add(string.Join('_', words, first, end - first));
            }
        }
    }
}
