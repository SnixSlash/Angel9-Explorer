using System.Globalization;
using Angel9.Formats.Scripts;
using Angel9.Formats.Search;

namespace Angel9.App.ViewModels.Search;

/// <summary>What a script entry is linked to: the places a script-data tree names, and the models, textures, clips and map files its hashes name.</summary>
public sealed partial class RelatedViewModel
{
    /// <summary>The kinds whose search items carry a joaat or an asset key that a script's hash can match.</summary>
    private static readonly SearchKind[] Linkable =
        [SearchKind.Model, SearchKind.PlacedModel, SearchKind.PoolTexture, SearchKind.DictionaryTexture, SearchKind.Clip, SearchKind.ClipDictionary, SearchKind.MapFile];

    private async Task<List<RelatedSection>> ForScriptAsync(EntryTarget entry, Snapshot s)
    {
        ScriptPreviewViewModel? preview = main.SelectedFile?.ScriptPreview;
        bool shown = preview?.Entry is { } loaded && loaded.Offset == entry.Offset
            && string.Equals(preview.ArchivePath, entry.ArchivePath, StringComparison.OrdinalIgnoreCase);
        if (!shown || preview!.Tree is not { } tree || preview.Summary is not { } summary)
        {
            return shown && preview!.Graph is not null
                ? [new RelatedSection("Links", [], "The object graph's records are typed by hashes nobody has named yet, so Angel9 links them to nothing.")]
                : shown && preview!.IsProtected
                    ? [new RelatedSection("Links", [], "A protected file is encrypted, so nothing in it can be linked.")]
                    : [new RelatedSection("Links", [], "Open the Script tab to list the places and names in it.")];
        }

        (List<RelatedSection> sections, Dictionary<ulong, NavTarget> links) = await Task.Run(() => ScriptLinks(tree, summary, s));
        if (ReferenceEquals(preview.Tree, tree))
        {
            preview.Links = links;
        }

        return sections;
    }

    private static (List<RelatedSection>, Dictionary<ulong, NavTarget>) ScriptLinks(ScriptDataTree tree, ScriptDataSummary summary, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        var places = summary.Positions.Take(MaxLinks)
            .Select(p => new RelatedLink(p.Label, string.Create(CultureInfo.InvariantCulture, $"{p.Position.X:0}, {p.Position.Y:0}, {p.Position.Z:0}"), "XYZ", new CoordinatesTarget(p.Position.X, p.Position.Y, null)))
            .ToList();
        sections.Add(new RelatedSection(
            summary.Positions.Count == 0 ? "Places" : $"Places ({summary.Positions.Count:N0})",
            places,
            summary.Positions.Count == 0 ? "It names no position." : summary.Positions.Count > places.Count ? $"The first {places.Count:N0} of {summary.Positions.Count:N0}; each marks its point on the 2D map." : "Each marks its point on the 2D map."));

        // Every hash the tree's values carry: the joaat, and the asset key beside it.
        var wanted = new HashSet<ulong>();
        foreach (ScriptAttribute attribute in tree.Attributes)
        {
            if (attribute.Kind != ScriptValueKind.Hash || attribute.ValueHash == 0)
            {
                continue;
            }

            wanted.Add(attribute.ValueHash);
            if (tree.Hash64(attribute) is { } key and not 0)
            {
                wanted.Add(key);
            }
        }

        var links = new Dictionary<ulong, NavTarget>();
        var found = new List<RelatedLink>();
        foreach (SearchSegment segment in s.Search.Segments)
        {
            if (Array.IndexOf(Linkable, segment.Kind) < 0)
            {
                continue;
            }

            for (int i = 0; i < segment.Count; i++)
            {
                ulong hash = segment.HashAt(i);
                if (hash == 0 || !wanted.Contains(hash) || links.ContainsKey(hash))
                {
                    continue;
                }

                (NavTarget target, string name, string context) = SearchTargets.Describe(new SearchHit(segment, i, 0, ByHash: true));
                links[hash] = target;
                if (found.Count < MaxLinks)
                {
                    found.Add(new RelatedLink(name, context, SearchTargets.Badge(segment.Kind), target));
                }
            }
        }

        sections.Add(new RelatedSection(
            links.Count == 0 ? "Names it links" : $"Names it links ({links.Count:N0})",
            found,
            links.Count == 0 ? $"None of its {wanted.Count:N0} hashes names a model, texture, clip or map file in what is open." : null));
        return (sections, links);
    }
}
