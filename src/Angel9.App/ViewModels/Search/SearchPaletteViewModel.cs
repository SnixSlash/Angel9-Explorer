using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Formats.Search;

namespace Angel9.App.ViewModels.Search;

/// <summary>
/// The search palette (Ctrl+K): one box over everything in the open game. Results update as you
/// type, grouped by kind with how many each group found; the arrows move, Tab jumps to the next
/// group, Enter opens, Escape closes. Empty, it lists the recent items. Two or three numbers go
/// to that point on the map.
/// </summary>
public sealed partial class SearchPaletteViewModel : ObservableObject
{
    /// <summary>Results shown per group before "Show all".</summary>
    public const int PerGroup = 6;

    /// <summary>Results shown when one group is shown whole.</summary>
    public const int Whole = 500;

    private readonly SearchIndexViewModel _index;
    private readonly Navigator _navigator;
    private CancellationTokenSource? _running;
    private int _version;

    public SearchPaletteViewModel(SearchIndexViewModel index, Navigator navigator)
    {
        _index = index;
        _navigator = navigator;
        index.PropertyChanged += OnIndexChanged;
        navigator.Recent.CollectionChanged += (_, _) =>
        {
            if (IsOpen && string.IsNullOrWhiteSpace(Query))
            {
                Refresh();
            }
        };
    }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<PaletteRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial PaletteRow? SelectedRow { get; set; }

    /// <summary>How many were found and how long it took, or what the index is doing.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The group shown whole, if one is.</summary>
    [ObservableProperty]
    public partial SearchGroup? ExpandedGroup { get; private set; }

    /// <summary>Finishes when the results for the last query are shown; for tests.</summary>
    public Task Searching { get; private set; } = Task.CompletedTask;

    /// <summary>The last search's results, for tests and measurements.</summary>
    public SearchResults? LastResults { get; private set; }

    /// <summary>Asks the view to put text on the clipboard.</summary>
    public event EventHandler<string>? CopyRequested;

    public static string Hint => "↑↓ move · Tab next group · Enter open · Esc close · > commands only · 0x… finds a hash · x, y goes there on the map · F1 all keys";

    /// <summary>Most commands shown beside search results; typing &gt; first shows every match.</summary>
    public const int CommandsBeside = 4;

    /// <summary>What the palette can do besides going places (switch views, layers, export, settings).</summary>
    public IReadOnlyList<PaletteCommand> Commands { get; set; } = [];

    /// <summary>A command made from what is typed ("time 14:30"), if it is one.</summary>
    public Func<string, PaletteCommand?>? CommandFromQuery { get; set; }

    /// <summary>
    /// The commands that match what is typed: those whose title starts with it first, then the
    /// others whose words start with each typed word. Strong ones go before the search results.
    /// </summary>
    internal (List<PaletteRow> Before, List<PaletteRow> After) CommandRows(string text, bool all)
    {
        var before = new List<PaletteRow>();
        var after = new List<PaletteRow>();
        string query = text.Trim();
        string[] words = PaletteCommand.Split(query);
        var matches = new List<(PaletteCommand Command, int Score)>();
        if (CommandFromQuery?.Invoke(query) is { } made)
        {
            matches.Add((made, 3));
        }

        foreach (PaletteCommand command in Commands)
        {
            if (command.IsAvailable() && command.Title.Length > 0 && command.Match(query, words) is > 0 and var score)
            {
                matches.Add((command, score));
            }
        }

        if (matches.Count == 0)
        {
            return (before, after);
        }

        List<(PaletteCommand Command, int Score)> shown = [.. matches.OrderByDescending(m => m.Score).Take(all ? int.MaxValue : CommandsBeside)];
        bool strong = all || shown[0].Score >= 2;
        List<PaletteRow> target = strong ? before : after;
        target.Add(new PaletteHeaderRow("Commands", all ? $"{matches.Count:N0}" : matches.Count > shown.Count ? $"{shown.Count} of {matches.Count:N0}, type > for all" : $"{matches.Count:N0}"));
        target.AddRange(shown.Select(m => new PaletteActionRow(m.Command)));
        return (before, after);
    }

    public void Open(string? text = null)
    {
        if (text is not null)
        {
            Query = text;
        }

        ExpandedGroup = null;
        IsOpen = true;
        Refresh();
    }

    public void Close() => IsOpen = false;

    partial void OnQueryChanged(string value)
    {
        ExpandedGroup = null;
        Refresh();
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            _running?.Cancel();
        }
    }

    partial void OnSelectedRowChanged(PaletteRow? oldValue, PaletteRow? newValue)
    {
        // A click on a title or a note selects the result after it instead.
        if (newValue is { IsSelectable: false })
        {
            int at = IndexOf(newValue);
            SelectedRow = Next(at, oldValue is not null && IndexOf(oldValue) > at ? -1 : 1) ?? oldValue;
        }
    }

    private void OnIndexChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchIndexViewModel.Index) && IsOpen)
        {
            Refresh(keepSelection: true);
        }
        else if (e.PropertyName is nameof(SearchIndexViewModel.StatusText) or nameof(SearchIndexViewModel.IsBuilding) && IsOpen && LastResults is null)
        {
            StatusText = IndexStatus();
        }
    }

    private string IndexStatus() => _index.IsBuilding ? $"{_index.StatusText} {_index.Index.Count:N0} items so far." : _index.StatusText;

    /// <summary>Searches again for what is typed, in the background; a newer query cancels an older one.</summary>
    public void Refresh(bool keepSelection = false)
    {
        _running?.Cancel();
        int version = ++_version;
        string text = Query;
        if (string.IsNullOrWhiteSpace(text))
        {
            LastResults = null;
            ShowRows(RecentRows(), keepSelection);
            StatusText = IndexStatus();
            Searching = Task.CompletedTask;
            return;
        }

        if (text.TrimStart().StartsWith('>'))
        {
            // Commands only.
            LastResults = null;
            (List<PaletteRow> commands, _) = CommandRows(text.TrimStart()[1..], all: true);
            if (commands.Count == 0)
            {
                commands.Add(new PaletteNoteRow("No command matches. Try map, layer, time, export, settings or open."));
            }

            ShowRows(commands, keepSelection);
            StatusText = $"{commands.OfType<PaletteActionRow>().Count():N0} commands. Enter runs one.";
            Searching = Task.CompletedTask;
            return;
        }

        (List<PaletteRow> before, List<PaletteRow> after) = ExpandedGroup is null ? CommandRows(text, all: false) : ([], []);
        var query = SearchQuery.Parse(text);
        if (query.Coordinates is not null)
        {
            // Numbers match hashes and names by the thousand; two or three of them mean a place.
            LastResults = SearchResults.Empty(query);
            ShowRows([.. before, .. BuildRows(LastResults, null), .. after], keepSelection);
            StatusText = "Enter goes there on the map.";
            Searching = Task.CompletedTask;
            return;
        }

        var cancel = _running = new CancellationTokenSource();
        SearchIndex index = _index.Index;
        SearchGroup? only = ExpandedGroup;
        Searching = RunAsync(index, query, only, version, keepSelection, before, after, cancel.Token);
    }

    private async Task RunAsync(SearchIndex index, SearchQuery query, SearchGroup? only, int version, bool keepSelection, List<PaletteRow> before, List<PaletteRow> after, CancellationToken cancellationToken)
    {
        SearchResults results;
        List<PaletteRow> rows;
        try
        {
            (results, rows) = await Task.Run(
                () =>
                {
                    SearchResults found = index.Search(query, only is null ? PerGroup : Whole, only, cancellationToken);
                    return (found, BuildRows(found, only));
                },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (version != _version)
        {
            return;
        }

        LastResults = results;
        if (before.Count + after.Count > 0 && results.Groups.Count == 0)
        {
            // A command matched: "nothing matches" would mislead.
            rows.RemoveAll(r => r is PaletteNoteRow);
        }

        ShowRows([.. before, .. rows, .. after], keepSelection);
        string building = _index.IsBuilding ? $" Still indexing ({_index.StatusText.TrimEnd('…', '.')})." : string.Empty;
        bool commands = before.Count + after.Count > 0;
        StatusText = results.Total == 0 && query.Coordinates is null
            ? commands
                ? $"Commands only: nothing else matches in {index.Count:N0} items ({results.Elapsed.TotalMilliseconds:0} ms).{building}"
                : $"Nothing matches in {index.Count:N0} items ({results.Elapsed.TotalMilliseconds:0} ms).{building}"
            : $"{results.Total:N0} matches in {index.Count:N0} items, {results.Elapsed.TotalMilliseconds:0} ms.{building}";
    }

    private void ShowRows(IReadOnlyList<PaletteRow> rows, bool keepSelection)
    {
        PaletteRow? keep = keepSelection ? SelectedRow : null;
        Rows = rows;
        SelectedRow = (keep is PaletteItemRow item ? rows.OfType<PaletteItemRow>().FirstOrDefault(r => Equals(r.Target, item.Target)) : null)
            ?? rows.FirstOrDefault(r => r.IsSelectable);
    }

    private List<PaletteRow> RecentRows()
    {
        var rows = new List<PaletteRow>();
        if (_navigator.Recent.Count == 0)
        {
            rows.Add(new PaletteNoteRow("Type to search models, textures, clips, collision, placed models and map files, strings and files. Places you go to are listed here. Type > for commands: map layers, time of day, export, settings."));
            return rows;
        }

        rows.Add(new PaletteHeaderRow("Recent", $"{_navigator.Recent.Count:N0}"));
        foreach (NavTarget target in _navigator.Recent)
        {
            rows.Add(new PaletteItemRow(target, target.Title, $"{target.Kind} · {target.Where}", SearchTargets.Badge(target), null));
        }

        return rows;
    }

    /// <summary>The rows for a search's results: commands first, then each group's title, results and "show all".</summary>
    internal static List<PaletteRow> BuildRows(SearchResults results, SearchGroup? only)
    {
        var rows = new List<PaletteRow>();
        SearchQuery query = results.Query;
        string? word = query.Words.Count > 0 ? Encoding.UTF8.GetString(query.Words.MaxBy(w => w.Length)!) : null;
        if (only is null && query.Coordinates is { } at)
        {
            var point = new CoordinatesTarget(at.X, at.Y, float.IsNaN(at.Z) ? null : at.Z);
            rows.Add(new PaletteHeaderRow("Go to", string.Empty));
            rows.Add(new PaletteItemRow(point, $"{point.Title} on the map", point.Z is null ? "centres the 2D map there" : "flies the 3D view there", "XYZ", null));
        }

        if (only is { } group)
        {
            SearchGroupResult? whole = results.Groups.FirstOrDefault(g => g.Group == group);
            rows.Add(new PaletteMoreRow("← All results", back: true));
            rows.Add(new PaletteHeaderRow(group.Title(), $"{whole?.Count ?? 0:N0}") { Group = group });
            AddHits(rows, whole?.Hits ?? [], group, word);
            if (whole is { } shown && shown.Count > shown.Hits.Count)
            {
                rows.Add(new PaletteNoteRow($"The best {shown.Hits.Count:N0} of {shown.Count:N0}; type more to narrow them."));
            }

            return rows;
        }

        // Groups with a result named as typed (or starting so) first; otherwise in the usual order.
        foreach (SearchGroupResult result in results.Groups.OrderByDescending(g => g.HasStrongHit).ThenBy(g => g.Group))
        {
            rows.Add(new PaletteHeaderRow(result.Group.Title(), $"{result.Count:N0}") { Group = result.Group });
            AddHits(rows, result.Hits, result.Group, word);
            if (result.Count > result.Hits.Count)
            {
                rows.Add(new PaletteMoreRow($"Show all {result.Count:N0} {result.Group.Title().ToLowerInvariant()} →", back: false) { Group = result.Group });
            }
        }

        if (results.Groups.Count == 0 && query.Coordinates is null)
        {
            rows.Add(new PaletteNoteRow(query.IsInitial
                ? "Nothing starts with that letter."
                : "Nothing matches. Words may come in any order; -word leaves out what has it."));
        }

        if (query.Joaat is { } joaat && query.AssetKey is { } key)
        {
            string text = query.Text.Trim();
            rows.Add(new PaletteHeaderRow("Hashes", string.Empty));
            rows.Add(new PaletteCommandRow($"joaat 0x{joaat:X8} · asset key 0x{key:X16}", $"of “{text}”; Enter copies both", $"{text}\tjoaat 0x{joaat:X8}\tasset key 0x{key:X16}"));
        }

        return rows;
    }

    private static void AddHits(List<PaletteRow> rows, IReadOnlyList<SearchHit> hits, SearchGroup group, string? word)
    {
        foreach (SearchHit hit in hits)
        {
            (NavTarget target, string name, string context) = SearchTargets.Describe(hit);
            rows.Add(new PaletteItemRow(target, name, context, SearchTargets.Badge(hit.Kind), word) { Group = group });
        }
    }

    // ---- Keyboard ----

    /// <summary>Moves the selection by <paramref name="step"/> selectable rows, stopping at the ends.</summary>
    public void Move(int step)
    {
        int at = SelectedRow is null ? -1 : IndexOf(SelectedRow);
        PaletteRow? row = null;
        for (int i = 0; i < Math.Abs(step); i++)
        {
            PaletteRow? next = Next(at, Math.Sign(step));
            if (next is null)
            {
                break;
            }

            row = next;
            at = IndexOf(next);
        }

        if (row is not null)
        {
            SelectedRow = row;
        }
    }

    /// <summary>Selects the first result of the next group (or the previous one), wrapping round.</summary>
    public void NextGroup(bool backwards = false)
    {
        var starts = new List<PaletteRow>();
        SearchGroup? previous = null;
        foreach (PaletteRow row in Rows)
        {
            if (row.IsSelectable && row.Group is { } group && group != previous)
            {
                starts.Add(row);
                previous = group;
            }
        }

        if (starts.Count == 0)
        {
            return;
        }

        SearchGroup? current = SelectedRow?.Group;
        int index = current is null ? -1 : starts.FindIndex(r => r.Group == current);
        int next = index < 0 ? (backwards ? starts.Count - 1 : 0) : (index + (backwards ? -1 : 1) + starts.Count) % starts.Count;
        SelectedRow = starts[next];
    }

    /// <summary>Does what the row is for: goes to a result (closing the palette), shows a group whole or all again, copies.</summary>
    public async Task ActivateAsync(PaletteRow? row = null)
    {
        row ??= SelectedRow;
        switch (row)
        {
            case PaletteItemRow item:
                IsOpen = false;
                await _navigator.GoAsync(item.Target);
                break;

            case PaletteMoreRow { Back: true }:
                ExpandedGroup = null;
                Refresh();
                break;

            case PaletteMoreRow { Group: { } group }:
                ExpandedGroup = group;
                Refresh();
                break;

            case PaletteCommandRow command:
                CopyRequested?.Invoke(this, command.Copy);
                StatusText = "Copied the name and its hashes.";
                break;

            case PaletteActionRow action:
                IsOpen = false;
                await action.Command.Run();
                break;
        }
    }

    /// <summary>Escape: from a group shown whole back to all groups; otherwise closes.</summary>
    public void Escape()
    {
        if (ExpandedGroup is not null)
        {
            ExpandedGroup = null;
            Refresh();
        }
        else
        {
            IsOpen = false;
        }
    }

    private int IndexOf(PaletteRow row)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            if (ReferenceEquals(Rows[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    private PaletteRow? Next(int from, int direction)
    {
        for (int i = from + direction; i >= 0 && i < Rows.Count; i += direction)
        {
            if (Rows[i].IsSelectable)
            {
                return Rows[i];
            }
        }

        return null;
    }
}
