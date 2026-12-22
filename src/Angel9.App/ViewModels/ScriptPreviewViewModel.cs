using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.ViewModels.Search;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Scripts;

namespace Angel9.App.ViewModels;

/// <summary>One line of the Script tab's tree: a script-data node or an object-graph record.</summary>
public sealed partial class ScriptRowViewModel : ObservableObject
{
    private readonly Func<ScriptRowViewModel, IReadOnlyList<ScriptRowViewModel>>? _expand;
    private IReadOnlyList<ScriptRowViewModel>? _children;

    internal ScriptRowViewModel(int depth, string title, string detail, object item, Vector3? position, IReadOnlyList<ScriptRowViewModel>? children, Func<ScriptRowViewModel, IReadOnlyList<ScriptRowViewModel>>? expand, bool hasChildren)
    {
        Depth = depth;
        Title = title;
        Detail = detail;
        Item = item;
        Position = position;
        _children = children;
        _expand = expand;
        HasChildren = hasChildren;
    }

    public int Depth { get; }

    public double Indent => Depth * 14;

    public string Title { get; }

    /// <summary>The attributes or words, in one line.</summary>
    public string Detail { get; }

    /// <summary>A <see cref="ScriptDataNode"/> or a <see cref="GraphRecord"/>.</summary>
    public object Item { get; }

    /// <summary>Where the node is in the world, for a node with a position.</summary>
    public Vector3? Position { get; }

    public bool HasPosition => Position is not null;

    public bool HasChildren { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public string Glyph => !HasChildren ? string.Empty : IsExpanded ? "▾" : "▸";

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(Glyph));

    /// <summary>The rows under this one, built the first time they are asked for.</summary>
    public IReadOnlyList<ScriptRowViewModel> Children => _children ??= _expand?.Invoke(this) ?? [];

    // Screen readers announce list items by this.
    public override string ToString() => Detail.Length == 0 ? Title : $"{Title}, {Detail}";
}

/// <summary>One attribute of the selected node, or one word of the selected record.</summary>
/// <param name="Target">Where the value leads (a model, a texture, a place), if anywhere.</param>
public sealed record ScriptFieldRow(string Name, string Kind, string Value, string? Key, NavTarget? Target, GraphRecord? Record = null)
{
    public bool CanOpen => Target is not null || Record is not null;

    public string OpenLabel => Record is not null ? "Go to" : Target is null ? string.Empty : $"Open {SearchTargets.Badge(Target)}";

    public override string ToString() => $"{Name}, {Kind}, {Value}";
}

/// <summary>
/// The Script tab: a script-data tree (nodes and typed attributes, with positions to show on the
/// map), the object graph (records and their words), or a protected file (where it is; the game
/// encrypts it and Angel9 does not decrypt it).
/// </summary>
public sealed partial class ScriptPreviewViewModel : ObservableObject
{
    /// <summary>Lines of XML shown at most; the rest is exported.</summary>
    private const int MaxXmlNodes = 5000;

    private int _version;
    private string[] _xml = [];
    private NameDictionary _names = NameDictionary.Empty;
    private List<ScriptRowViewModel> _roots = [];
    private IReadOnlyDictionary<ulong, NavTarget> _links = new Dictionary<ulong, NavTarget>();

    /// <summary>One line saying what is shown.</summary>
    [ObservableProperty]
    public partial string Caption { get; set; } = string.Empty;

    /// <summary>Shown instead of the tree: why there is nothing, or what a protected file is.</summary>
    [ObservableProperty]
    public partial string Message { get; set; } = "Select an entry under Scripts to see it here.";

    [ObservableProperty]
    public partial bool HasMessage { get; set; } = true;

    [ObservableProperty]
    public partial bool IsProtected { get; set; }

    [ObservableProperty]
    public partial bool HasTree { get; set; }

    /// <summary>A script-data tree (it has XML and places), not the object graph.</summary>
    [ObservableProperty]
    public partial bool IsData { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<ScriptRowViewModel> Rows { get; set; } = [];

    [ObservableProperty]
    public partial ScriptRowViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<ScriptFieldRow> Fields { get; set; } = [];

    [ObservableProperty]
    public partial string FieldsCaption { get; set; } = string.Empty;

    /// <summary>Show the tree as XML text rather than as a tree.</summary>
    [ObservableProperty]
    public partial bool ShowXml { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> XmlLines { get; set; } = [];

    /// <summary>The XML shown, as one text (what Copy XML copies).</summary>
    public string Xml => string.Join(Environment.NewLine, _xml);

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>The script-data tree shown, if one is.</summary>
    public ScriptDataTree? Tree { get; private set; }

    /// <summary>What it is about, for the Related panel: the places and the hashes it names.</summary>
    public ScriptDataSummary? Summary { get; private set; }

    public ScriptObjectGraph? Graph { get; private set; }

    /// <summary>The entry shown, its archive and what was decoded; compared by reference to tell a new load.</summary>
    public object? Loaded { get; private set; }

    public string? ArchivePath { get; private set; }

    public ArchiveEntry? Entry { get; private set; }

    /// <summary>How long the last load took on the worker, in milliseconds.</summary>
    public double LoadMilliseconds { get; private set; }

    /// <summary>The tree's rows are shown (not the XML).</summary>
    public bool ShowRows => HasTree && !(ShowXml && IsData);

    /// <summary>The XML is shown instead of the rows.</summary>
    public bool ShowXmlText => HasTree && ShowXml && IsData;

    partial void OnHasTreeChanged(bool value) => OnViewChanged();

    partial void OnShowXmlChanged(bool value)
    {
        // The XML goes into the text box only while it is shown: a long text costs the UI thread even hidden.
        XmlLines = value ? _xml : [];
        OnViewChanged();
    }

    partial void OnIsDataChanged(bool value) => OnViewChanged();

    private void OnViewChanged()
    {
        OnPropertyChanged(nameof(ShowRows));
        OnPropertyChanged(nameof(ShowXmlText));
    }

    /// <summary>The selected row has a position to show on the map.</summary>
    public bool CanShowOnMap => SelectedRow?.Position is not null;

    public bool CanExport => Tree is not null || Graph is not null;

    /// <summary>Asks for the entry's bytes in the Hex tab.</summary>
    public event Action? HexRequested;

    public void RequestHex() => HexRequested?.Invoke();

    /// <summary>Where hashes in the tree lead (filled in once the search index has been looked through), by joaat and by asset key.</summary>
    public IReadOnlyDictionary<ulong, NavTarget> Links
    {
        get => _links;
        set
        {
            _links = value;
            UpdateFields();
        }
    }

    partial void OnSelectedRowChanged(ScriptRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanShowOnMap));
        UpdateFields();
    }

    partial void OnFilterTextChanged(string value) => RebuildRows();

    public void ShowMessage(string message)
    {
        _version++;
        Clear();
        Message = message;
        HasMessage = true;
    }

    private void Clear()
    {
        Tree = null;
        Graph = null;
        Summary = null;
        Loaded = null;
        Entry = null;
        _roots = [];
        _links = new Dictionary<ulong, NavTarget>();
        Rows = [];
        SelectedRow = null;
        Fields = [];
        FieldsCaption = string.Empty;
        XmlLines = [];
        _xml = [];
        HasTree = false;
        IsData = false;
        IsProtected = false;
        Caption = string.Empty;
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>Shows a script entry: decodes it on a worker and lists it.</summary>
    public async Task ShowAsync(IByteSource source, string archivePath, ArchiveEntry entry, NameDictionary names, ProtectedFile? protectedFile, int nestedArchives)
    {
        int version = ++_version;
        Clear();
        _names = names;
        ArchivePath = archivePath;
        Entry = entry;

        if (entry.Content == ContentKind.ProtectedScript)
        {
            IsProtected = true;
            Loaded = entry;
            string where = protectedFile is { } file
                ? $"in nested archive {file.Archive + 1} of {nestedArchives}, "
                : string.Empty;
            Caption = $"{entry.DisplayName} · protected · {Format.Size(entry.StoredSize)}";
            Message = $"This file is stored encrypted ({Format.Size(entry.StoredSize)} {where}at {Format.Offset(entry.Offset)}). "
                + "The game keeps its compiled scripts in files like this, and decrypting them needs the game's keys, "
                + "so Angel9 lists them but does not decrypt or disassemble them. Show bytes opens them in the Hex tab, as stored.";
            HasMessage = true;
            return;
        }

        Message = $"Reading {entry.DisplayName}…";
        HasMessage = true;
        try
        {
            var clock = Stopwatch.StartNew();
            LoadResult result = await Task.Run(() => Load(source, entry, names));
            clock.Stop();
            if (version != _version)
            {
                return;
            }

            LoadMilliseconds = clock.Elapsed.TotalMilliseconds;
            Tree = result.Tree;
            Graph = result.Graph;
            Summary = result.Summary;
            Loaded = result;
            _roots = result.Roots;
            IsData = result.Tree is not null;
            _xml = result.Xml;
            XmlLines = ShowXml ? _xml : [];
            Caption = result.Caption;
            HasTree = true;
            HasMessage = false;
            RebuildRows();
            SelectedRow = Rows.FirstOrDefault();
            OnPropertyChanged(nameof(CanExport));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            if (version == _version)
            {
                Message = $"{entry.DisplayName} could not be read: {ex.Message}";
                HasMessage = true;
            }
        }
    }

    private sealed record LoadResult(ScriptDataTree? Tree, ScriptObjectGraph? Graph, ScriptDataSummary? Summary, List<ScriptRowViewModel> Roots, string[] Xml, string Caption);

    private static LoadResult Load(IByteSource source, ArchiveEntry entry, NameDictionary names)
    {
        using var data = new MemoryStream();
        new EntryDecoder(source).CopyTo(entry, data);
        if (entry.Content == ContentKind.ScriptObjectGraph)
        {
            ScriptObjectGraph graph = ScriptObjectGraph.Read(data.GetBuffer().AsMemory(0, (int)data.Length));
            List<ScriptRowViewModel> roots = [.. graph.Roots.Select(r => GraphRow(graph, r, 0, names))];
            string caption = $"Object graph · {graph.Records.Count:N0} records in {graph.Roots.Count:N0} trees, {graph.PointerCount:N0} pointers"
                + (graph.Notes.Count > 0 ? $" · {graph.Notes[0]}" : string.Empty);
            return new LoadResult(null, graph, null, roots, [], caption);
        }

        PsinFile file = PsinFile.Read(data.ToArray());
        if (file.Document is not { } document || ScriptDataTree.TryRead(document) is not { } tree)
        {
            throw new InvalidDataException("it is not script data");
        }

        ScriptDataSummary summary = ScriptDataSummary.Of(tree, names);
        var positions = summary.Positions.ToDictionary(p => p.Node, p => p.Position);
        List<ScriptRowViewModel> rows = tree.Root is { } root ? [DataRow(tree, root, positions, names)] : [];
        string[] xml = ScriptDataXml.Write(tree, names, MaxXmlNodes).Split(["\r\n", "\n"], StringSplitOptions.None);
        string dataCaption = $"Script data · {tree.Nodes.Count:N0} nodes, {tree.Attributes.Count:N0} attributes, {summary.Positions.Count:N0} places · "
            + $"{summary.NamedHashes:N0} of {summary.Hashes:N0} names known"
            + (tree.Notes.Count > 0 ? $" · {tree.Notes[0]}" : string.Empty);
        return new LoadResult(tree, null, summary, rows, xml, dataCaption);
    }

    private static ScriptRowViewModel DataRow(ScriptDataTree tree, ScriptDataNode node, Dictionary<ScriptDataNode, Vector3> positions, NameDictionary names)
    {
        string detail = string.Join("  ", node.Attributes.Select(a => $"{names.Find(a.Name) ?? $"0x{a.Name:X8}"}={tree.ValueText(a, names.Find)}"));
        var children = node.Children.Select(c => DataRow(tree, c, positions, names)).ToList();
        string title = ScriptDataSummary.NodeLabel(tree, node, names);
        return new ScriptRowViewModel(node.Depth, title, detail, node, positions.TryGetValue(node, out Vector3 at) ? at : null, children, null, children.Count > 0)
        {
            IsExpanded = true,
        };
    }

    private static ScriptRowViewModel GraphRow(ScriptObjectGraph graph, GraphRecord record, int depth, NameDictionary names)
    {
        string detail = string.Join("  ", graph.Words(record).Where(w => !w.IsPointer && w.Value != 0).Take(8).Select(w => $"+{w.At:X2} {ScriptGraphText.Word(w.Value)}"));
        bool hasChildren = graph.Children(record).Any();
        return new ScriptRowViewModel(
            depth,
            ScriptGraphText.Heading(graph, record, names),
            detail,
            record,
            null,
            null,
            row => [.. graph.Children(record).Select(c => GraphRow(graph, c, depth + 1, names))],
            hasChildren);
    }

    /// <summary>Selects an object-graph record, opening the rows above it.</summary>
    public void Reveal(GraphRecord record)
    {
        if (Graph is not { } graph)
        {
            return;
        }

        var path = new Stack<int>();
        for (GraphRecord? at = record; at is { } r; at = graph.Parent(r))
        {
            path.Push(r.Index);
        }

        FilterText = string.Empty;
        IReadOnlyList<ScriptRowViewModel> level = _roots;
        ScriptRowViewModel? found = null;
        while (path.Count > 0)
        {
            int index = path.Pop();
            found = level.FirstOrDefault(r => r.Item is GraphRecord g && g.Index == index);
            if (found is null)
            {
                return;
            }

            if (path.Count > 0)
            {
                found.IsExpanded = true;
                level = found.Children;
            }
        }

        RebuildRows();
        SelectedRow = found;
    }

    /// <summary>Opens or closes a row's children.</summary>
    public void Toggle(ScriptRowViewModel row)
    {
        if (!row.HasChildren)
        {
            return;
        }

        row.IsExpanded = !row.IsExpanded;
        RebuildRows();
        SelectedRow = row;
    }

    /// <summary>The visible rows: expanded ones with their children, or with a filter, what matches and the rows above it.</summary>
    private void RebuildRows()
    {
        string[] words = FilterText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var visible = new List<ScriptRowViewModel>();
        if (words.Length == 0)
        {
            var stack = new Stack<ScriptRowViewModel>(Enumerable.Reverse(_roots));
            while (stack.Count > 0)
            {
                ScriptRowViewModel row = stack.Pop();
                visible.Add(row);
                if (row.IsExpanded)
                {
                    for (int i = row.Children.Count - 1; i >= 0; i--)
                    {
                        stack.Push(row.Children[i]);
                    }
                }
            }
        }
        else
        {
            // Only rows already built are searched: a filter does not open every record of the object graph.
            foreach (ScriptRowViewModel root in _roots)
            {
                Collect(root, words, visible);
            }
        }

        ScriptRowViewModel? selected = SelectedRow;
        Rows = new ObservableCollection<ScriptRowViewModel>(visible);
        if (selected is not null && visible.Contains(selected))
        {
            SelectedRow = selected;
        }
    }

    /// <summary>Adds a row if it or a row under it matches; returns whether anything was added.</summary>
    private static bool Collect(ScriptRowViewModel row, string[] words, List<ScriptRowViewModel> into)
    {
        int at = into.Count;
        into.Add(row);
        bool any = Matches(row, words);
        if (row.IsExpanded || row.Children.Count < 64)
        {
            foreach (ScriptRowViewModel child in row.Children)
            {
                any |= Collect(child, words, into);
            }
        }

        if (!any)
        {
            into.RemoveRange(at, into.Count - at);
        }

        return any;
    }

    private static bool Matches(ScriptRowViewModel row, string[] words) =>
        words.All(w => w.StartsWith('-') && w.Length > 1
            ? !row.Title.Contains(w[1..], StringComparison.OrdinalIgnoreCase) && !row.Detail.Contains(w[1..], StringComparison.OrdinalIgnoreCase)
            : row.Title.Contains(w, StringComparison.OrdinalIgnoreCase) || row.Detail.Contains(w, StringComparison.OrdinalIgnoreCase));

    private void UpdateFields()
    {
        if (SelectedRow is not { } row)
        {
            Fields = [];
            FieldsCaption = string.Empty;
            return;
        }

        if (row.Item is ScriptDataNode node && Tree is { } tree)
        {
            Fields = [.. node.Attributes.Select(a => Field(tree, a))];
            FieldsCaption = node.Attributes.Count == 0
                ? $"{row.Title}: no attributes"
                : $"{row.Title}: {node.Attributes.Count} attributes";
        }
        else if (row.Item is GraphRecord record && Graph is { } graph)
        {
            Fields = [.. graph.Words(record).Select(w => w.IsPointer
                ? new ScriptFieldRow($"+{w.At:X2}", "pointer", ScriptGraphText.Heading(graph, graph.Records[w.Target], _names), null, null, graph.Records[w.Target])
                : new ScriptFieldRow($"+{w.At:X2}", "value", ScriptGraphText.Word(w.Value), $"0x{w.Value:X16}", null))];
            FieldsCaption = $"{row.Title}: {Format.Size(record.Length)}";
        }
    }

    private ScriptFieldRow Field(ScriptDataTree tree, ScriptAttribute attribute)
    {
        string name = _names.Find(attribute.Name) ?? $"0x{attribute.Name:X8}";
        string value = tree.ValueText(attribute, _names.Find);
        string kind = attribute.Kind switch
        {
            ScriptValueKind.Vector => "vector",
            ScriptValueKind.Float => "float",
            ScriptValueKind.Integer => "integer",
            ScriptValueKind.Boolean => "bool",
            ScriptValueKind.String => "string",
            ScriptValueKind.Hash => "hash",
            _ => $"kind {(int)attribute.Kind}",
        };
        NavTarget? target = null;
        string? key = null;
        if (attribute.Kind == ScriptValueKind.Hash)
        {
            ulong? asset = tree.Hash64(attribute);
            key = asset is { } k ? $"0x{attribute.ValueHash:X8} · 0x{k:X16}" : $"0x{attribute.ValueHash:X8}";
            target = _links.GetValueOrDefault(attribute.ValueHash) ?? (asset is { } a ? _links.GetValueOrDefault(a) : null);
        }
        else if (tree.Vector(attribute) is { } v)
        {
            target = new CoordinatesTarget(v.X, v.Y, null);
        }

        return new ScriptFieldRow(name, kind, value, key, target);
    }

    /// <summary>What to call the export: the entry's name, as XML or text.</summary>
    public string ExportFileName() =>
        (Entry is { } entry ? SafePath.SanitizeSegment(entry.Label ?? entry.Name) : "script") + (Tree is not null ? ".xml" : ".txt");

    /// <summary>Writes the tree as XML, or the object graph as text, every node included.</summary>
    public async Task<string> ExportAsync(string path)
    {
        ScriptDataTree? tree = Tree;
        ScriptObjectGraph? graph = Graph;
        NameDictionary names = _names;
        await Task.Run(() =>
        {
            if (tree is not null)
            {
                File.WriteAllText(path, ScriptDataXml.Write(tree, names));
            }
            else if (graph is not null)
            {
                File.WriteAllLines(path, graph.Roots.SelectMany(r => ScriptGraphText.Lines(graph, r, names, int.MaxValue)));
            }
        });
        return path;
    }
}
