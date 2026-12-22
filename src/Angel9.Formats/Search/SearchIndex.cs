using System.Diagnostics;

namespace Angel9.Formats.Search;

/// <summary>One item found.</summary>
/// <param name="ByHash">Found because its hash is what was typed (or what the typed name hashes to), not by its text.</param>
public readonly record struct SearchHit(SearchSegment Segment, int Item, int Score, bool ByHash)
{
    public SearchKind Kind => Segment.Kind;

    public string Name => Segment.NameAt(Item);
}

/// <summary>A group's best hits and how many matched in all.</summary>
public sealed record SearchGroupResult(SearchGroup Group, int Count, IReadOnlyList<SearchHit> Hits)
{
    /// <summary>The best hit is named exactly what was typed, or starts with it.</summary>
    public bool HasStrongHit => Hits.Count > 0 && Hits[0].Score >= SearchIndex.PrefixScore - 300;
}

public sealed record SearchResults(SearchQuery Query, IReadOnlyList<SearchGroupResult> Groups, TimeSpan Elapsed)
{
    public static SearchResults Empty(SearchQuery query) => new(query, [], TimeSpan.Zero);

    public int Total => Groups.Sum(g => g.Count);
}

/// <summary>
/// Every searchable item of the open game, as segments (see <see cref="SearchSegment"/>).
/// A search scans all the text at once, in parallel chunks, for the longest typed word (a
/// vectorised byte search), checks each candidate for the other words, and keeps the best few
/// of each group with how many matched; hash values are matched in the same pass. Immutable:
/// a new index replaces the old one when sources change.
/// </summary>
public sealed class SearchIndex
{
    internal const int ExactScore = 4000;
    internal const int PrefixScore = 2000;
    private const int BoundaryScore = 1000;
    private const int InNameScore = 500;
    private const int HashScore = 3500;

    private readonly SearchSegment[] _segments;
    private readonly Dictionary<SearchSegment, int> _order = new(ReferenceEqualityComparer.Instance);
    private readonly (int Segment, int First, int End)[] _work;

    public SearchIndex(IEnumerable<SearchSegment> segments)
    {
        _segments = [.. segments.Where(s => s.Count > 0)];
        var work = new List<(int, int, int)>();
        for (int s = 0; s < _segments.Length; s++)
        {
            _order[_segments[s]] = s;
            foreach ((int first, int end) in _segments[s].Chunks)
            {
                work.Add((s, first, end));
            }
        }

        // Large chunks first, so the last to finish are small.
        _work = [.. work.OrderByDescending(w => _segments[w.Item1].Starts[w.Item3] - _segments[w.Item1].Starts[w.Item2])];
    }

    public static SearchIndex Empty { get; } = new([]);

    public IReadOnlyList<SearchSegment> Segments => _segments;

    public int Count => _segments.Sum(s => s.Count);

    public long Bytes => _segments.Sum(s => s.Bytes);

    /// <summary>How many items of each kind there are.</summary>
    public IReadOnlyDictionary<SearchKind, int> CountByKind() =>
        _segments.GroupBy(s => s.Kind).ToDictionary(g => g.Key, g => g.Sum(s => s.Count));

    /// <summary>
    /// Finds the items whose text holds every word of <paramref name="query"/> (and none of its
    /// excluded words), or whose hash is one the query stands for. Each group keeps its
    /// <paramref name="perGroup"/> best: named exactly as typed, then starting with the first
    /// word, then with a word starting at a word boundary, then shorter names first.
    /// </summary>
    /// <param name="only">Search only this group (when a group is shown whole).</param>
    /// <exception cref="OperationCanceledException">The token was cancelled (a newer query came).</exception>
    public SearchResults Search(SearchQuery query, int perGroup = 8, SearchGroup? only = null, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        if (query.IsEmpty || _segments.Length == 0)
        {
            return SearchResults.Empty(query);
        }

        var partials = new Partial?[_work.Length];
        if (query.Words.Count > 0)
        {
            byte[] anchor = query.Words.MaxBy(w => w.Length)!;
            var options = new ParallelOptions { CancellationToken = cancellationToken };
            Parallel.For(0, _work.Length, options, i =>
            {
                (int s, int first, int end) = _work[i];
                SearchSegment segment = _segments[s];
                if (only is { } group && segment.Kind.Group() != group)
                {
                    return;
                }

                partials[i] = query.IsInitial
                    ? ScanInitials(segment, first, end, query, perGroup)
                    : ScanChunk(segment, first, end, query, anchor, perGroup, cancellationToken);
            });
        }

        // Hash values: few items have them, and a scan of the hash arrays is quick.
        var byHash = new List<SearchHit>();
        if (query.Hashes.Count > 0)
        {
            for (int s = 0; s < _segments.Length; s++)
            {
                SearchSegment segment = _segments[s];
                if (!segment.HasHashes || (only is { } group && segment.Kind.Group() != group))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                FindHashes(segment, query, byHash);
            }
        }

        // Join the chunks' results by group.
        var counts = new int[SearchKinds.GroupCount];
        var best = new List<SearchHit>[SearchKinds.GroupCount];
        foreach (Partial? partial in partials)
        {
            if (partial is null || partial.Count == 0)
            {
                continue;
            }

            int g = (int)partial.Segment.Kind.Group();
            counts[g] += partial.Count;
            (best[g] ??= []).AddRange(partial.Top);
        }

        foreach (SearchHit hit in byHash)
        {
            int g = (int)hit.Kind.Group();
            counts[g]++;
            (best[g] ??= []).Add(hit);
        }

        var groups = new List<SearchGroupResult>();
        for (int g = 0; g < SearchKinds.GroupCount; g++)
        {
            if (counts[g] == 0)
            {
                continue;
            }

            List<SearchHit> hits = best[g]!;
            hits.Sort(Compare);
            if (hits.Count > perGroup)
            {
                hits.RemoveRange(perGroup, hits.Count - perGroup);
            }

            groups.Add(new SearchGroupResult((SearchGroup)g, counts[g], hits));
        }

        return new SearchResults(query, groups, clock.Elapsed);
    }

    /// <summary>Best first; equal scores in index order, so results do not shuffle between runs.</summary>
    private int Compare(SearchHit a, SearchHit b)
    {
        int byScore = b.Score.CompareTo(a.Score);
        if (byScore != 0)
        {
            return byScore;
        }

        int bySegment = _order[a.Segment].CompareTo(_order[b.Segment]);
        return bySegment != 0 ? bySegment : a.Item.CompareTo(b.Item);
    }

    private sealed class Partial(SearchSegment segment, int capacity)
    {
        public SearchSegment Segment { get; } = segment;

        public int Count;

        /// <summary>The best hits so far, best first, at most <c>capacity</c>.</summary>
        public readonly List<SearchHit> Top = new(Math.Min(capacity, 64));

        public bool IsFull => Top.Count == capacity;

        /// <summary>The lowest score kept, once full.</summary>
        public int Lowest => Top[^1].Score;

        /// <summary>Keeps the hit if it is among the best so far (it is counted apart).</summary>
        public void Offer(SearchHit hit)
        {
            if (Top.Count == capacity && hit.Score <= Top[^1].Score)
            {
                return;
            }

            int at = Top.Count;
            while (at > 0 && Top[at - 1].Score < hit.Score)
            {
                at--;
            }

            Top.Insert(at, hit);
            if (Top.Count > capacity)
            {
                Top.RemoveAt(Top.Count - 1);
            }
        }
    }

    private static Partial ScanChunk(SearchSegment segment, int first, int end, SearchQuery query, byte[] anchor, int perGroup, CancellationToken cancellationToken)
    {
        var partial = new Partial(segment, perGroup);
        ReadOnlySpan<byte> text = segment.Text;
        ReadOnlySpan<int> starts = segment.Starts;
        int limit = starts[end];
        int position = starts[first];
        int item = first;
        int checks = 0;

        // One word and nothing excluded: finding the word in an item is the whole match.
        bool verify = query.Words.Count > 1 || query.Excluded.Count > 0;
        byte[] firstWord = query.Words[0];

        // The best score an item can reach: named as typed if it starts with the first word,
        // otherwise a word at a boundary; names are at least as long as what they hold.
        int bestStarting = ExactScore + InNameScore - query.Phrase.Length;
        int bestOther = BoundaryScore + InNameScore - anchor.Length;
        while (position < limit)
        {
            int found = text[position..limit].IndexOf(anchor);
            if (found < 0)
            {
                break;
            }

            found += position;

            // The item holding the find: usually the next one or close to it.
            if (starts[item + 1] <= found)
            {
                int at = starts[(item + 1)..(end + 1)].BinarySearch(found);
                item += 1 + (at >= 0 ? at : ~at - 1);
            }

            int itemEnd = starts[item + 1] - 1;
            ReadOnlySpan<byte> candidate = text[starts[item]..itemEnd];
            if (!verify || Matches(candidate, query))
            {
                // Scored only if it could be kept: with a million matches most cannot.
                partial.Count++;
                if (!partial.IsFull || (candidate.StartsWith(firstWord) ? bestStarting : bestOther) > partial.Lowest)
                {
                    partial.Offer(new SearchHit(segment, item, Score(candidate, query), ByHash: false));
                }
            }

            position = itemEnd + 1;
            item++;
            if ((++checks & 0x3FFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return partial;
    }

    /// <summary>A single typed letter: the items whose name starts with it, from each item's first byte.</summary>
    private static Partial ScanInitials(SearchSegment segment, int first, int end, SearchQuery query, int perGroup)
    {
        var partial = new Partial(segment, perGroup);
        ReadOnlySpan<byte> initials = segment.Initials[first..end];
        byte letter = query.Words[0][0];
        int at = 0;
        while (at < initials.Length)
        {
            int found = initials[at..].IndexOf(letter);
            if (found < 0)
            {
                break;
            }

            int item = first + at + found;
            at += found + 1;
            partial.Count++;
            partial.Offer(new SearchHit(segment, item, Score(segment.SearchText(item), query), ByHash: false));
        }

        return partial;
    }

    /// <summary>Every wanted word appears and no excluded one does.</summary>
    internal static bool Matches(ReadOnlySpan<byte> text, SearchQuery query)
    {
        foreach (byte[] word in query.Words)
        {
            if (text.IndexOf(word) < 0)
            {
                return false;
            }
        }

        foreach (byte[] word in query.Excluded)
        {
            if (text.IndexOf(word) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static int Score(ReadOnlySpan<byte> text, SearchQuery query)
    {
        int tab = text.IndexOf((byte)'\t');
        ReadOnlySpan<byte> name = tab < 0 ? text : text[..tab];
        int score = 0;
        byte[] first = query.Words[0];
        if (name.SequenceEqual(query.Phrase))
        {
            score += ExactScore;
        }
        else if (name.StartsWith(first))
        {
            score += PrefixScore;
        }
        else
        {
            int at = name.IndexOf(first);
            if (at > 0 && !IsWordByte(name[at - 1]))
            {
                score += BoundaryScore;
            }
        }

        bool allInName = true;
        foreach (byte[] word in query.Words)
        {
            if (name.IndexOf(word) < 0)
            {
                allInName = false;
                break;
            }
        }

        if (allInName)
        {
            score += InNameScore;
        }

        return score - Math.Min(name.Length, 300);
    }

    private static bool IsWordByte(byte b) => b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or >= 0x80;

    private static void FindHashes(SearchSegment segment, SearchQuery query, List<SearchHit> into)
    {
        ReadOnlySpan<ulong> hashes = segment.Hashes;
        IReadOnlyList<ulong> wanted = query.Hashes;
        ulong a = wanted[0], b = wanted.Count > 1 ? wanted[1] : a, c = wanted.Count > 2 ? wanted[2] : a;
        int offset = 0;
        while (offset < hashes.Length)
        {
            int found = hashes[offset..].IndexOfAny(a, b, c);
            if (found < 0)
            {
                break;
            }

            int item = offset + found;
            offset = item + 1;

            // Found by its text as well: it is counted there already.
            if (query.Words.Count > 0 && Matches(segment.SearchText(item), query))
            {
                continue;
            }

            into.Add(new SearchHit(segment, item, HashScore, ByHash: true));
        }
    }
}
