using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Naming;
using Angel9.Formats.Imaging;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>Decoded pixels ready for display: RGBA, 8 bits per channel, straight alpha.</summary>
public sealed record DecodedImage(byte[] Rgba, int Width, int Height);

/// <summary>One texture in the list or the grid.</summary>
/// <param name="loader">Decodes the grid's preview when it is first asked for; null for none.</param>
/// <param name="usage">Which models use which textures, for <see cref="UsedByText"/>; null for none.</param>
public sealed partial class TextureRowViewModel(TextureInfo info, NameDictionary? names = null, ThumbnailLoader? loader = null, string? placeholderName = null, TextureUsageViewModel? usage = null) : ObservableObject
{
    private DecodedImage? _thumbnail;
    private bool _requested;
    private string? _usedByText;

    public TextureInfo Info { get; } = info;

    /// <summary>
    /// The stored name, or the known name of its asset key when only the key is stored; failing
    /// both, <paramref name="placeholderName"/> if given (in a set of pools, the pool and index).
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = NameFor(info, names, placeholderName);

    /// <summary>True when <see cref="Name"/> is a real name rather than a placeholder.</summary>
    public bool HasName => !string.Equals(Name, placeholderName, StringComparison.Ordinal) && !Name.StartsWith("texture_", StringComparison.Ordinal);

    /// <summary>"in prop_bin_01 +2": the first model that uses the texture, and how many more; empty if none (or not known yet).</summary>
    public string UsedByText => _usedByText ??= DescribeUse(Info, usage?.Index);

    private static string NameFor(TextureInfo info, NameDictionary? names, string? placeholderName)
    {
        string shown = TextureNames.Display(info, names ?? NameDictionary.Empty);
        return placeholderName is not null && shown.StartsWith("texture_", StringComparison.Ordinal) ? placeholderName : shown;
    }

    private static string DescribeUse(TextureInfo info, TextureUsageIndex? index)
    {
        if (index is null || info.AssetKey is not { } key || index.FirstUserOf(key) is not { } first)
        {
            return string.Empty;
        }

        int more = index.UserCount(key) - 1;
        return more > 0 ? $"in {first.Name} +{more:N0}" : $"in {first.Name}";
    }

    /// <summary>Takes the name again from <paramref name="names"/>, and the use from the current usage index.</summary>
    internal void Refresh(NameDictionary names)
    {
        Name = NameFor(Info, names, placeholderName);
        OnPropertyChanged(nameof(HasName));
        if (_usedByText is not null)
        {
            _usedByText = null;
            OnPropertyChanged(nameof(UsedByText));
        }
    }

    public string Size => Info.Width == 0 ? "?" : Info.Depth > 1 ? $"{Info.Width}×{Info.Height}×{Info.Depth}" : $"{Info.Width}×{Info.Height}";

    public string Format => Info.Format.Name.Replace("_UNORM", string.Empty, StringComparison.Ordinal);

    public string Mips => Info.MipCount.ToString("N0");

    /// <summary>A warning sign when the texture cannot be shown or something about it is odd.</summary>
    public string Flag => !Info.CanDecode ? "⛔" : Info.Note is not null ? "⚠" : string.Empty;

    /// <summary>A small preview for the grid. Reading it the first time starts decoding; it arrives later.</summary>
    public DecodedImage? Thumbnail
    {
        get
        {
            if (!_requested && loader is not null)
            {
                _requested = true;
                loader.Request(this);
            }

            return _thumbnail;
        }
    }

    /// <summary>Why there is no preview, once decoding has failed or cannot start.</summary>
    [ObservableProperty]
    public partial string? ThumbnailProblem { get; private set; }

    public bool HasThumbnailProblem => ThumbnailProblem is not null;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    internal void SetThumbnail(DecodedImage? image, string? problem)
    {
        _thumbnail = image;
        ThumbnailProblem = problem;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnailProblem));
    }

    /// <summary>Frees the preview; it is decoded again if the tile comes back into view.</summary>
    internal void DropThumbnail()
    {
        _thumbnail = null;
        _requested = false;
        OnPropertyChanged(nameof(Thumbnail));
    }

    public override string ToString() => UsedByText.Length == 0 ? $"{Name}, {Size}, {Format}" : $"{Name}, {Size}, {Format}, {UsedByText}";
}

/// <summary>A model in a texture's "Used by" list.</summary>
public sealed record TextureUserRow(TextureUser User)
{
    public string Name => User.Name;

    public string Where => User.ArchiveName;

    public override string ToString() => $"{Name} in {Where}";
}

/// <summary>One row of the grid: as many textures as fit across.</summary>
public sealed record TextureTileRow(IReadOnlyList<TextureRowViewModel> Tiles);

/// <summary>
/// The Textures tab: the textures of a dictionary or pool, one of them decoded, and export.
/// Decoding runs in the background; a newer request makes older results be dropped.
/// </summary>
public sealed partial class TexturePreviewViewModel : ObservableObject
{
    /// <summary>Levels larger than this are previewed at a smaller mip; export always uses the full size.</summary>
    public const long MaxPreviewPixels = 4096L * 4096;

    private ITextureSource? _source;

    /// <summary>Where the listed textures come from: a pool, or a dictionary or model.</summary>
    public ITextureSource? Source => _source;

    /// <summary>Known names, for textures that store only a hash or key.</summary>
    public NameDictionary Names { get; set; } = NameDictionary.Empty;
    private int _version;

    /// <summary>The most models listed under "Used by"; the title gives the full count.</summary>
    public const int MaxUsersListed = 500;

    private TextureUsageViewModel? _usage;

    /// <summary>Which models use which textures, shared by every open file; null for none.</summary>
    public TextureUsageViewModel? Usage
    {
        get => _usage;
        set
        {
            if (ReferenceEquals(_usage, value))
            {
                return;
            }

            if (_usage is not null)
            {
                _usage.PropertyChanged -= OnUsageChanged;
            }

            _usage = value;
            if (_usage is not null)
            {
                _usage.PropertyChanged += OnUsageChanged;
            }

            OnPropertyChanged();
            RefreshUsage();
        }
    }

    /// <summary>The models that use the selected texture (at most <see cref="MaxUsersListed"/>).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TextureUserRow> UsedBy { get; private set; } = [];

    /// <summary>"Used by 3 models", or why none are listed.</summary>
    [ObservableProperty]
    public partial string UsedByTitle { get; private set; } = string.Empty;

    public bool HasUsedBy => UsedBy.Count > 0;

    /// <summary>Raised when a texture is selected from elsewhere (a model's texture list), so the view scrolls to it.</summary>
    public event EventHandler<TextureRowViewModel>? RevealRequested;

    /// <summary>
    /// Selects the texture with this asset key, clearing the filter if it hides it, and asks the
    /// view to scroll to it. Returns the texture's row, or null if none here has the key.
    /// </summary>
    public TextureRowViewModel? SelectKey(ulong key)
    {
        TextureRowViewModel? row = Textures.FirstOrDefault(r => r.Info.AssetKey == key);
        if (row is null)
        {
            return null;
        }

        if (IndexOf(Visible, row) < 0)
        {
            Filter = string.Empty;
        }

        SelectedTexture = row;
        RevealRequested?.Invoke(this, row);
        return row;
    }

    /// <summary>
    /// Names the listed textures again from <paramref name="names"/> (and their use from the usage
    /// index), keeping the selection, the filter and the previews already decoded.
    /// </summary>
    public void Rename(NameDictionary names)
    {
        Names = names;
        RefreshRows();
    }

    private void RefreshRows()
    {
        foreach (TextureRowViewModel row in Textures)
        {
            row.Refresh(Names);
        }

        if (Filter.Length > 0)
        {
            TextureRowViewModel? selected = SelectedTexture;
            ApplyFilter();
            if (selected is not null && IndexOf(Visible, selected) < 0)
            {
                SelectedTexture = Visible.FirstOrDefault(r => r.Info.CanDecode) ?? Visible.FirstOrDefault();
            }
        }

        if (SelectedTexture is { } current)
        {
            Details = DetailsFor(current);
        }
    }

    private void OnUsageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TextureUsageViewModel.Index))
        {
            RefreshUsage();
        }
        else if (e.PropertyName == nameof(TextureUsageViewModel.IsBuilding))
        {
            UpdateUsedBy();
        }
    }

    private void RefreshUsage()
    {
        if (Textures.Count > 0)
        {
            RefreshRows();
        }

        UpdateUsedBy();
    }

    private void UpdateUsedBy()
    {
        if (SelectedTexture?.Info is not { } info || _usage is not { } usage)
        {
            UsedBy = [];
            UsedByTitle = string.Empty;
            return;
        }

        if (info.AssetKey is not { } key || key == 0)
        {
            UsedBy = [];
            UsedByTitle = "It has no asset key, so the models that use it cannot be found.";
            return;
        }

        IReadOnlyList<TextureUser> users = usage.Index.UsersOf(key);
        UsedBy = [.. users.Take(MaxUsersListed).Select(user => new TextureUserRow(user))];
        string sofar = usage.IsBuilding ? " so far" : string.Empty;
        UsedByTitle = users.Count switch
        {
            0 when usage.IsBuilding => "Finding the models that use it…",
            0 when usage.Index.ModelCount == 0 => "Open archives with models to see which use it.",
            0 => "Not used by any model in the open archives.",
            1 => $"Used by 1 model{sofar}",
            _ when users.Count > MaxUsersListed => $"Used by {users.Count:N0} models{sofar}; the first {MaxUsersListed:N0} are listed",
            _ => $"Used by {users.Count:N0} models{sofar}",
        };
    }

    partial void OnUsedByChanged(IReadOnlyList<TextureUserRow> value) => OnPropertyChanged(nameof(HasUsedBy));

    [ObservableProperty]
    public partial string Caption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<TextureRowViewModel> Textures { get; set; } = [];

    [ObservableProperty]
    public partial TextureRowViewModel? SelectedTexture { get; set; }

    /// <summary>"0: 1024×1024" and so on, one per mip.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> MipChoices { get; set; } = [];

    [ObservableProperty]
    public partial int SelectedMip { get; set; } = -1;

    /// <summary>
    /// "Slice 0", "Face 1 (−X)" and so on, for arrays, cubes and volumes; empty for a plain
    /// texture. A cube's list starts with all six faces together, as a cross.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> SliceChoices { get; set; } = [];

    [ObservableProperty]
    public partial int SelectedSlice { get; set; }

    public bool HasSlices => SliceChoices.Count > 1;

    /// <summary>What each slice choice shows: a slice (or face), or for <c>Cross</c> the six faces of the cube that starts there.</summary>
    private IReadOnlyList<(int Slice, bool Cross)> _sliceTargets = [];

    /// <summary>True while the image is a cube's six faces as a cross; clicking a face (<see cref="ShowFaceAt"/>) shows it alone.</summary>
    public bool ShowsCross => SelectedSlice >= 0 && SelectedSlice < _sliceTargets.Count && _sliceTargets[SelectedSlice].Cross;

    /// <summary>Tiling patterns: AMD's, which every format and tile size in the game was checked against.</summary>
    private static TilingRules Rules => TilingRules.Default;

    [ObservableProperty]
    public partial DecodedImage? Image { get; set; }

    /// <summary>What the image shows, or why there is none.</summary>
    [ObservableProperty]
    public partial string ImageCaption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> Details { get; set; } = [];

    public bool HasTextures => Textures.Count > 0;

    /// <summary>Finishes when the image for the current selection has been decoded (or failed).</summary>
    public Task Decoding { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Narrows the textures shown: words that must each appear in the name, format, size or shape
    /// ("normal", "bc7", "2048", "array"); a leading - excludes.
    /// </summary>
    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    /// <summary>The textures the filter lets through.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TextureRowViewModel> Visible { get; set; } = [];

    /// <summary>"1.234 of 8.946 textures" when filtered.</summary>
    [ObservableProperty]
    public partial string VisibleText { get; set; } = string.Empty;

    /// <summary>Thumbnails in a grid (true) or a list of names.</summary>
    [ObservableProperty]
    public partial bool ShowGrid { get; set; } = true;

    public bool ShowList
    {
        get => !ShowGrid;
        set => ShowGrid = !value;
    }

    /// <summary>How many tiles fit across the grid; set by the view from its width.</summary>
    [ObservableProperty]
    public partial int Columns { get; set; } = 4;

    /// <summary>The visible textures in rows of <see cref="Columns"/>.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TextureTileRow> GridRows { get; set; } = [];

    private ThumbnailLoader? _thumbnails;

    /// <summary>The loader for the current textures' previews, if any; for tests.</summary>
    public ThumbnailLoader? Thumbnails => _thumbnails;

    /// <summary>Shows the textures of <paramref name="source"/>.</summary>
    public void Show(ITextureSource source, string caption)
    {
        _source = source;
        Caption = caption;
        _thumbnails?.Dispose();
        _thumbnails = new ThumbnailLoader(source, Rules);
        Textures = [.. source.Textures.Select(info => new TextureRowViewModel(info, Names, _thumbnails, PlaceholderFor(info), _usage))];
        ApplyFilter();
        SelectedTexture = Visible.FirstOrDefault(row => row.Info.CanDecode) ?? Visible.FirstOrDefault();
        OnPropertyChanged(nameof(HasTextures));
    }


    /// <summary>
    /// In a set of pools, an unnamed texture is called by its pool and index ("terrain_0_7 #000123"):
    /// the placeholder names repeat from pool to pool.
    /// </summary>
    private string? PlaceholderFor(TextureInfo info) =>
        _source is TextureSetSource set && set.PoolOf(info) is { } pool
            ? $"{pool.Replace("ttdb_", string.Empty, StringComparison.Ordinal)} #{info.Index:D6}"
            : null;
    /// <summary>Clears the tab and says why.</summary>
    public void ShowMessage(string caption)
    {
        _source = null;
        _version++;
        _thumbnails?.Dispose();
        _thumbnails = null;
        Caption = caption;
        Textures = [];
        ApplyFilter();
        SelectedTexture = null;
        OnPropertyChanged(nameof(HasTextures));
    }

    /// <summary>
    /// Moves the selection by <paramref name="step"/> textures (±1 across, ±<see cref="Columns"/>
    /// down the grid), staying within the visible ones. Returns the grid row now holding it.
    /// </summary>
    public TextureTileRow? MoveSelection(int step)
    {
        if (Visible.Count == 0)
        {
            return null;
        }

        int at = SelectedTexture is { } current ? IndexOf(Visible, current) : -1;
        int next = at < 0 ? 0 : Math.Clamp(at + step, 0, Visible.Count - 1);
        SelectedTexture = Visible[next];
        int row = next / Math.Max(1, Columns);
        return row < GridRows.Count ? GridRows[row] : null;
    }

    /// <summary>The grid row holding the selected texture, to scroll to.</summary>
    public TextureTileRow? SelectedRow =>
        SelectedTexture is { } selected && IndexOf(Visible, selected) is var at and >= 0 && at / Math.Max(1, Columns) < GridRows.Count
            ? GridRows[at / Math.Max(1, Columns)]
            : null;

    private static int IndexOf(IReadOnlyList<TextureRowViewModel> rows, TextureRowViewModel row)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    partial void OnFilterChanged(string value)
    {
        ApplyFilter();

        // Keep something in the large view: the first texture shown, if the filter hid the selected one.
        if (SelectedTexture is null || IndexOf(Visible, SelectedTexture) < 0)
        {
            SelectedTexture = Visible.FirstOrDefault(row => row.Info.CanDecode) ?? Visible.FirstOrDefault();
        }
    }

    partial void OnColumnsChanged(int value) => BuildRows();

    partial void OnShowGridChanged(bool value) => OnPropertyChanged(nameof(ShowList));

    private void ApplyFilter()
    {
        string[] terms = Filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        // usedby:<model> once per filter: the keys of every texture those models use.
        var usedBy = new Dictionary<string, HashSet<ulong>>(StringComparer.OrdinalIgnoreCase);
        foreach (string term in terms)
        {
            string word = term.Length > 1 && term[0] == '-' ? term[1..] : term;
            if (word.StartsWith(UsedByPrefix, StringComparison.OrdinalIgnoreCase) && word.Length > UsedByPrefix.Length && !usedBy.ContainsKey(word[UsedByPrefix.Length..]))
            {
                string model = word[UsedByPrefix.Length..];
                usedBy[model] = _usage?.Index.KeysUsedBy(model).Keys ?? [];
            }
        }

        TextureUsageIndex? index = _usage?.Index;
        Visible = terms.Length == 0 ? Textures : [.. Textures.Where(row => terms.All(term => Matches(row, term, usedBy, index)))];
        VisibleText = Visible.Count == Textures.Count ? $"{Textures.Count:N0} textures" : $"{Visible.Count:N0} of {Textures.Count:N0} textures";
        BuildRows();
    }

    private const string UsedByPrefix = "usedby:";

    /// <summary>
    /// A word matches the name, format, size or shape. <c>usedby:&lt;model&gt;</c> matches textures
    /// used by a model whose name contains the text; <c>is:named</c>, <c>is:unnamed</c>,
    /// <c>is:used</c> and <c>is:unused</c> match what they say. A leading - excludes.
    /// </summary>
    private static bool Matches(TextureRowViewModel row, string term, Dictionary<string, HashSet<ulong>> usedBy, TextureUsageIndex? index)
    {
        bool negated = term.Length > 1 && term[0] == '-';
        string word = negated ? term[1..] : term;
        bool? special = word.ToLowerInvariant() switch
        {
            "is:named" => row.HasName,
            "is:unnamed" => !row.HasName,
            "is:used" => row.Info.AssetKey is { } key && index?.UserCount(key) > 0,
            "is:unused" => !(row.Info.AssetKey is { } key && index?.UserCount(key) > 0),
            _ when word.StartsWith(UsedByPrefix, StringComparison.OrdinalIgnoreCase) && word.Length > UsedByPrefix.Length =>
                row.Info.AssetKey is { } key && usedBy[word[UsedByPrefix.Length..]].Contains(key),
            _ => null,
        };
        bool found = special ?? (row.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
            || row.Info.Format.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
            || row.Size.Contains(word, StringComparison.OrdinalIgnoreCase)
            || row.Info.ShapeText.Contains(word, StringComparison.OrdinalIgnoreCase));
        return found != negated;
    }

    private void BuildRows()
    {
        int columns = Math.Max(1, Columns);
        var rows = new List<TextureTileRow>((Visible.Count + columns - 1) / columns);
        for (int i = 0; i < Visible.Count; i += columns)
        {
            rows.Add(new TextureTileRow([.. Visible.Skip(i).Take(columns)]));
        }

        GridRows = rows;
    }

    /// <summary>Writes the selected texture to <paramref name="path"/> and returns a message for the status bar.</summary>
    /// <param name="dds">DDS with every level as stored; otherwise PNG of the selected level.</param>
    public async Task<string> ExportAsync(string path, bool dds)
    {
        if (_source is not { } source || SelectedTexture is not { Info: { } info })
        {
            return "Select a texture first.";
        }

        int mip = Math.Max(0, SelectedMip);
        int slice = SliceFor(info, mip);
        bool cross = ShowsCross;
        string shown = HasSlices ? SliceChoices[Math.Clamp(SelectedSlice, 0, SliceChoices.Count - 1)].ToLowerInvariant() : string.Empty;
        TilingRules rules = Rules;
        try
        {
            string written = await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                if (dds)
                {
                    int first = TextureExport.WriteDds(stream, source, info, rules);
                    string levels = first == 0 ? "every level" : $"levels {first} and smaller (the larger ones could not be read)";
                    return info.Shape == TextureShape.Cube ? $"a cube with all six faces, {levels}" : levels;
                }

                // What is shown: a cube's six faces as one cross, or the chosen slice or face.
                if (cross)
                {
                    CubeFaces.WriteCrossPng(stream, source, info, mip, rules, slice / CubeFaces.Count);
                }
                else
                {
                    TextureExport.WritePng(stream, source, info, mip, rules, slice);
                }

                return shown.Length > 0 ? $"mip {mip}, {shown}" : $"mip {mip}";
            });
            return $"Saved {SelectedTexture?.Name ?? TextureNames.Display(info, Names)} ({written}) to {path}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return $"Could not export {SelectedTexture?.Name ?? TextureNames.Display(info, Names)}: {ex.Message}";
        }
    }

    partial void OnSelectedTextureChanged(TextureRowViewModel? value)
    {
        if (value is not { Info: { } info })
        {
            MipChoices = [];
            SelectedMip = -1;
            Details = [];
            UpdateUsedBy();
            Image = null;
            ImageCaption = Textures.Count == 0 ? string.Empty : "Select a texture.";
            return;
        }

        Details = DetailsFor(value);
        UpdateUsedBy();
        (SliceChoices, _sliceTargets) = SlicesOf(info);

        // Through −1 (nothing to pick), so the picker always hears of the new choice: it loses
        // its selection with its old choices, and setting an unchanged 0 would not tell it.
        _settingSlice = true;
        SelectedSlice = -1;
        SelectedSlice = SliceChoices.Count > 0 ? 0 : -1;
        _settingSlice = false;
        MipChoices = [.. Enumerable.Range(0, Math.Max(0, info.MipCount)).Select(m => $"{m}: {TextureExport.LevelWidth(info, m)}×{TextureExport.LevelHeight(info, m)}")];
        int preview = info.MipCount > 0 ? TextureExport.PreviewMip(info, MaxPreviewPixels) : -1;
        if (SelectedMip == preview)
        {
            Decoding = DecodeAsync();
        }
        else
        {
            SelectedMip = preview; // decodes through OnSelectedMipChanged
        }
    }

    partial void OnSelectedMipChanged(int value) => Decoding = DecodeAsync();

    // Set while a new texture resets the slice, so only one decode starts.
    private bool _settingSlice;

    partial void OnSliceChoicesChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasSlices));

    partial void OnSelectedSliceChanged(int value)
    {
        OnPropertyChanged(nameof(ShowsCross));
        if (!_settingSlice && value >= 0)
        {
            Decoding = DecodeAsync();
        }
    }

    /// <summary>
    /// One choice per array slice, cube face or volume slice. A cube's faces are preceded by a
    /// choice that shows all six of them as a cross; that is the one chosen first.
    /// </summary>
    private static (IReadOnlyList<string> Labels, IReadOnlyList<(int Slice, bool Cross)> Targets) SlicesOf(TextureInfo info)
    {
        var labels = new List<string>();
        var targets = new List<(int, bool)>();
        if (info.Shape == TextureShape.Cube)
        {
            for (int face = 0; face < info.Depth; face++)
            {
                if (face % CubeFaces.Count == 0 && info.Depth - face >= CubeFaces.Count)
                {
                    labels.Add(info.Depth == CubeFaces.Count ? "All six faces" : $"Cube {face / CubeFaces.Count}, all six faces");
                    targets.Add((face, true));
                }

                labels.Add(CubeFaces.SliceName(face, info.Depth));
                targets.Add((face, false));
            }
        }
        else if (info.Depth > 1)
        {
            for (int slice = 0; slice < info.Depth; slice++)
            {
                labels.Add($"Slice {slice}");
                targets.Add((slice, false));
            }
        }

        return (labels, targets);
    }

    /// <summary>The selected slice or face, kept inside what the level has (a volume's levels have fewer slices).</summary>
    private int SliceFor(TextureInfo info, int mip)
    {
        int slice = SelectedSlice >= 0 && SelectedSlice < _sliceTargets.Count ? _sliceTargets[SelectedSlice].Slice : Math.Max(0, SelectedSlice);
        return info.Shape == TextureShape.Volume
            ? Math.Clamp(slice, 0, Math.Max(1, info.Depth >> mip) - 1)
            : Math.Clamp(slice, 0, Math.Max(1, info.Slices) - 1);
    }

    /// <summary>The face of the shown cross at pixel (<paramref name="x"/>, <paramref name="y"/>) of <see cref="Image"/>, or −1.</summary>
    public int FaceAt(double x, double y)
    {
        if (!ShowsCross || Image is not { } image || x < 0 || y < 0)
        {
            return -1;
        }

        int column = (int)(x / (image.Width / (double)CubeFaces.CrossColumns));
        int row = (int)(y / (image.Height / (double)CubeFaces.CrossRows));
        return column < CubeFaces.CrossColumns && row < CubeFaces.CrossRows ? CubeFaces.FaceAt(column, row) : -1;
    }

    /// <summary>
    /// Shows the face of the cross at pixel (<paramref name="x"/>, <paramref name="y"/>) of <see cref="Image"/>
    /// on its own, keeping the level. Returns false where there is no face.
    /// </summary>
    public bool ShowFaceAt(double x, double y)
    {
        int face = FaceAt(x, y);
        if (face < 0)
        {
            return false;
        }

        int first = _sliceTargets[SelectedSlice].Slice;
        int choice = IndexOfTarget((first + face, false));
        if (choice < 0)
        {
            return false;
        }

        SelectedSlice = choice;
        return true;
    }

    private int IndexOfTarget((int Slice, bool Cross) target)
    {
        for (int i = 0; i < _sliceTargets.Count; i++)
        {
            if (_sliceTargets[i] == target)
            {
                return i;
            }
        }

        return -1;
    }

    partial void OnSelectedTextureChanged(TextureRowViewModel? oldValue, TextureRowViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        OnPropertyChanged(nameof(SelectedRow));
    }

    private async Task DecodeAsync()
    {
        int version = ++_version;
        if (_source is not { } source || SelectedTexture is not { Info: { } info } || SelectedMip < 0)
        {
            Image = null;
            return;
        }

        if (info.Problem is { } problem)
        {
            Image = null;
            ImageCaption = problem;
            return;
        }

        if (!info.Format.CanDecode)
        {
            Image = null;
            ImageCaption = $"{info.Format.Name} cannot be shown yet; it can still be exported as DDS.";
            return;
        }

        int requested = SelectedMip;
        int mip = requested;
        int[] slices = [.. Enumerable.Range(0, info.MipCount).Select(level => SliceFor(info, level))];
        bool cross = ShowsCross;
        TilingRules rules = Rules;
        ImageCaption = "Decoding…";
        try
        {
            // A level that cannot be decoded at all (BCPack BC6H) gives way to the largest smaller one that can.
            (byte[] rgba, int imageWidth, int imageHeight, mip, string? skipped) = await Task.Run(() =>
            {
                string? reason = null;
                for (int level = requested; ; level++)
                {
                    try
                    {
                        (byte[] pixels, int w, int h) = cross
                            ? CubeFaces.DecodeCross(source, info, level, rules, slices[level] / CubeFaces.Count)
                            : (TextureExport.DecodeRgba(source, info, level, rules, slices[level]), TextureExport.LevelWidth(info, level), TextureExport.LevelHeight(info, level));
                        return (pixels, w, h, level, reason);
                    }
                    catch (NotSupportedException ex) when (level + 1 < info.MipCount)
                    {
                        reason ??= ex.Message;
                    }
                }
            });
            if (version != _version)
            {
                return;
            }

            int width = TextureExport.LevelWidth(info, mip);
            int height = TextureExport.LevelHeight(info, mip);
            Image = new DecodedImage(rgba, imageWidth, imageHeight);
            string name = SelectedTexture?.Name ?? TextureNames.Display(info, Names);
            string where = HasSlices ? $", {SliceChoices[Math.Clamp(SelectedSlice, 0, SliceChoices.Count - 1)].ToLowerInvariant()}" : string.Empty;
            string instead = skipped is null ? string.Empty
                : $" (mip {requested}{(mip - 1 > requested ? $"–{mip - 1}" : string.Empty)} cannot be shown: {skipped})";
            ImageCaption = cross
                ? $"{name}, mip {mip}{instead}{where}, {width}×{height} each, {info.Format.Name}; click a face to show it alone"
                : $"{name}, mip {mip}{instead}{where}, {width}×{height}, {info.Format.Name}";
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            if (version == _version)
            {
                Image = null;
                ImageCaption = $"Could not decode mip {mip}: {ex.Message}";
            }
        }
    }

    /// <summary>The details pane for a row: its pool, name (and where the name came from) and the record's fields.</summary>
    private List<PropertyRow> DetailsFor(TextureRowViewModel row)
    {
        TextureInfo info = row.Info;
        var rows = new List<PropertyRow>();
        if (_source is TextureSetSource set && set.PoolOf(info) is { } pool)
        {
            rows.Add(new("Pool", pool));
        }

        foreach (PropertyRow detail in BuildDetails(info, Names))
        {
            rows.Add(detail.Label == "Name" ? detail with { Value = row.Name } : detail);
            if (detail.Label == "Name" && NameOrigin(row) is { } origin)
            {
                rows.Add(new("Named by", origin));
            }
        }

        return rows;
    }

    /// <summary>Where a name that the texture does not store came from, or null.</summary>
    private string? NameOrigin(TextureRowViewModel row)
    {
        if (!row.HasName || !PlaceholderStored(row.Info) || row.Info.AssetKey is not { } key)
        {
            return null;
        }

        if (_usage?.Index is { } index && string.Equals(index.NameOf(key), row.Name, StringComparison.OrdinalIgnoreCase))
        {
            return index.NameOriginOf(key) switch
            {
                TextureNameOrigin.Guessed => "guessed from the models that use it; both stored hashes match",
                TextureNameOrigin.Embedded => "a dictionary or model that embeds it",
                TextureNameOrigin.Material => "a material that keeps it as text",
                _ => null,
            };
        }

        return "the name lists";
    }

    private static bool PlaceholderStored(TextureInfo info) => info.Name.StartsWith("texture_", StringComparison.Ordinal);

    private static List<PropertyRow> BuildDetails(TextureInfo info, NameDictionary names)
    {
        var rows = new List<PropertyRow>
        {
            new("Name", TextureNames.Display(info, names)),
            new("Size", $"{info.Width}×{info.Height}"),
            new("Shape", info.ShapeText),
            new("Format", $"{info.Format.Name} (DXGI {info.Format.Code})"),
            new("Mips", $"{info.MipCount}"),
            new("Tiles", $"{info.TileBytes / 1024} KiB"),
            new("Data", $"{Format.Offset(info.DataOffset)}, {Format.SizeWithBytes(info.DataLength)}"),
        };
        if (info.NameHash is { } hash)
        {
            rows.Add(new("Name hash", names.Find(hash) is { } hashName ? $"0x{hash:X8} ({hashName})" : $"0x{hash:X8}"));
        }

        if (info.AssetKey is { } key)
        {
            rows.Add(new("Asset key", names.Find(key) is { } keyName ? $"0x{key:X16} ({keyName})" : $"0x{key:X16}"));
        }

        if (info.Problem is { } problem)
        {
            rows.Add(new("Problem", problem));
        }

        if (info.Note is { } note)
        {
            rows.Add(new("Note", note));
        }

        return rows;
    }
}

/// <summary>How textures are named for display.</summary>
public static class TextureNames
{
    /// <summary>
    /// The texture's own name, unless it only has a placeholder (texture_…), in which case
    /// a known name for its asset key or name hash.
    /// </summary>
    public static string Display(TextureInfo info, NameDictionary names)
    {
        bool placeholder = info.Name.StartsWith("texture_", StringComparison.Ordinal);
        if (!placeholder)
        {
            return info.Name;
        }

        return (info.AssetKey is { } key ? names.Find(key) : null)
            ?? (info.NameHash is { } hash and not 0 ? names.Find(hash) : null)
            ?? info.Name;
    }
}
