using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>One drawable in the Model tab's list.</summary>
public sealed class DrawableRowViewModel(DrawableInfo info)
{
    public DrawableInfo Info { get; } = info;

    public string Name => Info.Name;

    public string Lods => string.Join(" ", Info.Lods.Select(lod => lod.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    public override string ToString() => Name;
}

/// <summary>A texture in the Model tab's list of what the drawable uses.</summary>
/// <param name="Role">The shader parameter it fills ("diffusetex"), or what the material uses it as.</param>
/// <param name="Where">Where it is: a pool and position, "this resource", or that it was not found.</param>
/// <param name="Location">The pool texture to jump to, if a pool holds it.</param>
public sealed record ModelTextureRow(string Name, string Role, string Where, ulong AssetKey, PoolLocation? Location)
{
    public bool CanShow => Location is not null;

    public override string ToString() => $"{Name} ({Role}), {Where}";
}

/// <summary>
/// The Model tab: the drawables of a model resource, one of them decoded at one level of
/// detail, drawn with the textures the resource embeds, and export to OBJ or GLB.
/// </summary>
public sealed partial class ModelPreviewViewModel : ObservableObject
{
    private TextureUsageViewModel? _usage;
    private string? _archivePath;
    private long _entryOffset = -1;

    public ModelPreviewViewModel() => Player.Advanced += OnPlayerAdvanced;

    /// <summary>Which models use which textures, and where pool textures are; null for none.</summary>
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

            UpdateTextureLinks();
        }
    }

    /// <summary>Every texture the selected drawable's materials use, each with where it is.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ModelTextureRow> TextureLinks { get; private set; } = [];

    public bool HasTextureLinks => TextureLinks.Count > 0;

    partial void OnTextureLinksChanged(IReadOnlyList<ModelTextureRow> value) => OnPropertyChanged(nameof(HasTextureLinks));

    private void OnUsageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TextureUsageViewModel.Index) or nameof(TextureUsageViewModel.Pools))
        {
            UpdateTextureLinks();
        }
    }

    /// <summary>
    /// The selected drawable's textures: every slot of its materials when the usage index has the
    /// drawable, otherwise the colour and normal maps of the decoded model.
    /// </summary>
    private void UpdateTextureLinks()
    {
        DrawableInfo? drawable = SelectedDrawable?.Info;
        if (drawable is null)
        {
            TextureLinks = [];
            return;
        }

        var rows = new List<ModelTextureRow>();
        var seen = new HashSet<ulong>();
        PoolKeyIndex pools = _usage?.Pools ?? PoolKeyIndex.Empty;
        if (_usage?.Index is { } index && _archivePath is { } archive)
        {
            foreach (UsedTexture used in index.TexturesOf(archive, _entryOffset, drawable.Index))
            {
                if (used.AssetKey != 0 && seen.Add(used.AssetKey))
                {
                    rows.Add(Row(used.Name ?? Names.Find(used.AssetKey), used.Role, used.AssetKey, used.NameHash));
                }
            }
        }

        foreach (ModelMaterial material in Model?.Materials ?? [])
        {
            // The GPU view keeps textures as stored, so "found" must not depend on a decoded image.
            AddDecoded(material.Diffuse, "colour map", material.HasDiffuse);
            AddDecoded(material.Normal, "normal map", material.HasNormal);
        }

        TextureLinks = rows;

        void AddDecoded(TextureRef? reference, string role, bool found)
        {
            if (reference is null)
            {
                return;
            }

            ulong key = reference.AssetKey ?? (reference.Name is { } name ? Angel9.Core.Hashing.Murmur3.AssetKey(name) : 0);
            if (key == 0 ? rows.Any(r => r.Name == reference.ToString()) : !seen.Add(key))
            {
                return;
            }

            ModelTextureRow row = Row(reference.Name ?? (key == 0 ? null : Names.Find(key)), role, key, reference.NameHash ?? 0);
            rows.Add(row.Location is null && found ? row with { Where = "in this resource or another archive's dictionary" } : row);
        }

        ModelTextureRow Row(string? name, string role, ulong key, uint hash)
        {
            // Unnamed pool textures are called by pool and position, as the Textures tab calls them.
            PoolLocation? location = key == 0 ? null : pools.Find(key);
            string shown = name ?? (location is { } at ? PoolPlace(at).Place : key != 0 ? $"0x{key:X16}" : $"0x{hash:X8}");
            string where = location is { } found ? PoolPlace(found).Folder : pools.Count == 0 ? "no pools are open" : "not in the open pools";
            return new ModelTextureRow(shown, role, where, key, location);
        }
    }

    /// <summary>A pool texture's place as the Texture pools tab shows it: "terrain_0_7 #000123" in folder "terrain".</summary>
    public static (string Place, string Folder) PoolPlace(PoolLocation location)
    {
        (string folder, string title) = PoolLibraryViewModel.Describe(location.PoolPath);
        return ($"{title.Replace("ttdb_", string.Empty, StringComparison.Ordinal)} #{location.Index:D6}", folder);
    }

    /// <summary>Exported textures are taken from the largest mip level no bigger than this.</summary>
    private const long MaxTexturePixels = 1024 * 1024;

    private ModelResource? _resource;
    private int _version;

    [ObservableProperty]
    public partial string Caption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<DrawableRowViewModel> Drawables { get; set; } = [];

    [ObservableProperty]
    public partial DrawableRowViewModel? SelectedDrawable { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<int> Lods { get; set; } = [];

    [ObservableProperty]
    public partial int SelectedLod { get; set; } = -1;

    [ObservableProperty]
    public partial Model? Model { get; set; }

    [ObservableProperty]
    public partial string ModelCaption { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> Details { get; set; } = [];

    [ObservableProperty]
    public partial bool Textured { get; set; } = true;

    [ObservableProperty]
    public partial bool Wireframe { get; set; }

    public NameDictionary Names { get; set; } = NameDictionary.Empty;

    public TilingRules Rules { get; set; } = TilingRules.Default;

    /// <summary>Other files to look in for textures a model does not embed.</summary>
    public TextureLibrary? Textures { get; set; }

    public bool HasDrawables => Drawables.Count > 0;

    /// <summary>Finishes when the selected drawable has been decoded (or failed).</summary>
    public Task Decoding { get; private set; } = Task.CompletedTask;

    /// <param name="archivePath">The archive the resource is in, so the usage index can list every texture its drawables use.</param>
    /// <param name="entryOffset">The resource's entry in that archive.</param>
    public void Show(ModelResource resource, string caption, string? archivePath = null, long entryOffset = -1)
    {
        LeavePhysics();
        LeaveAssembly();
        _resource = resource;
        _archivePath = archivePath;
        _entryOffset = entryOffset;
        _searchedFor = null;
        ShowingDictionary = false;
        Caption = caption;
        Drawables = [.. resource.Drawables.Select(d => new DrawableRowViewModel(d))];
        OnPropertyChanged(nameof(HasDrawables));
        OnPropertyChanged(nameof(HasContent));
        SelectedDrawable = Drawables.FirstOrDefault(d => d.Info.Lods.Count > 0) ?? Drawables.FirstOrDefault();
    }

    public void ShowMessage(string caption)
    {
        LeavePhysics();
        LeaveAssembly();
        _resource = null;
        _archivePath = null;
        _entryOffset = -1;
        _version++;
        ShowingDictionary = false;
        Caption = caption;
        Drawables = [];
        OnPropertyChanged(nameof(HasDrawables));
        OnPropertyChanged(nameof(HasContent));
        SelectedDrawable = null;
        Model = null;
    }

    /// <summary>Writes the shown model and returns a message for the status bar.</summary>
    /// <param name="glb">
    /// GLB (one file, textures inside), with the skeleton and the clip being played; otherwise OBJ
    /// with MTL and PNG files beside it, at rest.
    /// </param>
    public Task<string> ExportAsync(string path, bool glb) => ExportAsync(path, glb ? Formats.Export.ModelFileFormat.Glb : Formats.Export.ModelFileFormat.Obj);

    /// <summary>Writes the shown model as GLB, FBX (both with the skeleton and the clip playing) or OBJ; returns a message for the status bar.</summary>
    public async Task<string> ExportAsync(string path, Formats.Export.ModelFileFormat format)
    {
        if (Model is not { } model)
        {
            return "There is no model to export.";
        }

        bool animated = format != Formats.Export.ModelFileFormat.Obj;
        Formats.Animation.ClipPose? clip = animated && Clip is { } playing && ReferenceEquals(playing.Skeleton, model.Skeleton) && model.IsSkinned ? playing : null;

        // Root motion goes into GLB only; FBX keeps the clip in place.
        bool moving = format == Formats.Export.ModelFileFormat.Glb && RootMotion && clip is { HasRootMotion: true };
        try
        {
            int files = await Task.Run(() =>
            {
                if (!animated)
                {
                    return ModelExport.WriteObj(model.WithImages(MaxTexturePixels), path).Count;
                }

                using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                if (format == Formats.Export.ModelFileFormat.Fbx)
                {
                    ModelExport.WriteFbx(model.WithImages(MaxTexturePixels), stream, clip);
                }
                else
                {
                    ModelExport.WriteGlb(model.WithImages(MaxTexturePixels), stream, clip, moving);
                }

                return 1;
            });
            string with = clip is null ? string.Empty : $" with the clip {clip.Clip.ShortName}{(moving ? ", moving along (root motion)" : string.Empty)}";
            return files == 1 ? $"Saved {model.Name}{with} to {path}." : $"Saved {model.Name} to {path} and {files - 1} files beside it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Could not export {model.Name}: {ex.Message}";
        }
    }

    partial void OnModelChanged(Model? value)
    {
        UpdateTextureLinks();
        OnModelChangedForAnimation(value);
        OnModelChangedForAssembly(value);
    }

    partial void OnSelectedDrawableChanged(DrawableRowViewModel? value)
    {
        UpdateTextureLinks();
        Lods = value?.Info.Lods ?? [];
        int lod = Lods.Count > 0 ? Lods[0] : -1;
        if (SelectedLod == lod)
        {
            Decoding = DecodeAsync();
        }
        else
        {
            SelectedLod = lod;
        }
    }

    partial void OnSelectedLodChanged(int value) => Decoding = DecodeAsync();

    private async Task DecodeAsync()
    {
        int version = ++_version;
        if (_resource is not { } resource || SelectedDrawable is not { Info: { } drawable } || SelectedLod < 0)
        {
            Model = null;
            ModelCaption = SelectedDrawable is null ? string.Empty : "This drawable has no levels of detail with geometry.";
            Details = [];
            return;
        }

        int lod = SelectedLod;
        NameDictionary names = Names;
        TilingRules rules = Rules;
        TextureLibrary? textures = Textures;
        ModelCaption = "Decoding…";
        try
        {
            // Textures are found but not decoded: the GPU renderer uploads them as stored, and
            // the software renderer and the exporters decode what they need.
            Model model = await Task.Run(() => resource.Decode(drawable, lod, names, rules, ModelResource.TexturesUndecoded, textures));
            if (version != _version)
            {
                return;
            }

            Model = model;
            int textured = model.Materials.Count(m => m.HasDiffuse);
            string caption = $"{model.Name}, LOD {lod}: {model.Meshes.Count:N0} meshes, {model.VertexCount:N0} vertices, {model.TriangleCount:N0} triangles, "
                + $"{textured} of {model.Materials.Count} materials textured"
                + (model.Notes.Count == 0 ? "." : $". {string.Join(" ", model.Notes)}");
            ModelCaption = caption;
            Details = BuildDetails(model);

            // Textures still missing and sources not yet indexed: index them, then decode again.
            bool missing = model.Materials.Any(m => (m.Diffuse is not null && !m.HasDiffuse) || (m.Normal is not null && !m.HasNormal));
            if (missing && textures is { HasPending: true })
            {
                var progress = new Progress<string>(text =>
                {
                    if (version == _version)
                    {
                        ModelCaption = $"{caption} {text}";
                    }
                });
                ModelCaption = $"{caption} Looking for textures in other files…";
                await textures.BuildPendingAsync(progress);
                if (version == _version)
                {
                    await (Decoding = DecodeAsync()); // whoever awaits this decode also waits for the second
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            if (version == _version)
            {
                Model = null;
                ModelCaption = $"Could not decode LOD {lod}: {ex.Message}";
                Details = [];
            }
        }
    }

    private static List<PropertyRow> BuildDetails(Model model)
    {
        var rows = new List<PropertyRow>
        {
            new("Name", model.Name),
            new("Size", $"{model.BoundsMax.X - model.BoundsMin.X:0.###} × {model.BoundsMax.Y - model.BoundsMin.Y:0.###} × {model.BoundsMax.Z - model.BoundsMin.Z:0.###}"),
        };
        foreach ((ModelMesh mesh, int index) in model.Meshes.Select((m, i) => (m, i)).Take(64))
        {
            string material = model.MaterialOf(mesh) is { } m
                ? $", {m.Name}" + Texture(m.Diffuse, m.HasDiffuse) + (m.Normal is null ? string.Empty : ", normal map" + Texture(m.Normal, m.HasNormal))
                : string.Empty;
            rows.Add(new($"Mesh {index}", $"{mesh.Positions.Length:N0} vertices, {mesh.TriangleCount:N0} triangles{material}"));
        }

        return rows;
    }

    private static string Texture(TextureRef? reference, bool found) =>
        reference is null ? string.Empty : $" ({reference}{(found ? string.Empty : ", not found")})";
}
