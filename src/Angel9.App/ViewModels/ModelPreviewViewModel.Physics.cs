using System.Collections.ObjectModel;
using System.Numerics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Angel9.Formats.Models;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Render.Scene;

namespace Angel9.App.ViewModels;

/// <summary>A line of the Model tab's legend: a colour, what it is, how many polygons have it, and whether they are shown.</summary>
public sealed partial class LegendRowViewModel : ObservableObject
{
    private readonly Action _changed;

    public LegendRowViewModel(LegendRow row, Action changed)
    {
        Row = row;
        _changed = changed;
        Brush = new SolidColorBrush(Color.FromRgb((byte)(row.Color >> 16), (byte)(row.Color >> 8), (byte)row.Color));
    }

    public LegendRow Row { get; }

    public string Name => Row.Name;

    public string Detail => Row.Detail;

    public string CountText => Row.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);

    public IBrush Brush { get; }

    [ObservableProperty]
    public partial bool IsShown { get; set; } = true;

    partial void OnIsShownChanged(bool value) => _changed();
}

/// <summary>Collision bounds or a navmesh tile in the Model tab, with what it can say about a polygon.</summary>
/// <param name="Build">The data as a model, leaving out the legend keys given.</param>
/// <param name="Describe">What the triangle a click hit belongs to.</param>
public sealed record PhysicsPresentation(string Kind, string LegendTitle, Func<IReadOnlySet<long>, ShownData> Build, Func<SourceRef, Vector3, PickedItem> Describe);

/// <summary>The Model tab showing collision bounds or a navmesh tile: the legend and what a click hit.</summary>
public sealed partial class ModelPreviewViewModel
{
    private PhysicsPresentation? _physics;
    private ShownData? _shown;
    private int _physicsVersion;

    /// <summary>The legend of what is shown: surfaces of a bound, kinds of a navmesh's polygons.</summary>
    public ObservableCollection<LegendRowViewModel> Legend { get; } = [];

    [ObservableProperty]
    public partial bool ShowingPhysics { get; private set; }

    [ObservableProperty]
    public partial string LegendTitle { get; private set; } = string.Empty;

    /// <summary>What the last click in the view hit; null for nothing.</summary>
    [ObservableProperty]
    public partial PickedItem? Picked { get; private set; }

    /// <summary>The outline of what was picked, drawn over the model.</summary>
    [ObservableProperty]
    public partial LineVertex[]? HighlightLines { get; private set; }

    public bool HasPicked => Picked is not null;

    /// <summary>Shows collision bounds or a navmesh tile; the legend lists its colours.</summary>
    public void ShowPhysics(PhysicsPresentation presentation, string caption)
    {
        _resource = null;
        _archivePath = null;
        _entryOffset = -1;
        _version++;
        ShowingDictionary = false;
        _physics = presentation;
        Caption = caption;
        Drawables = [];
        OnPropertyChanged(nameof(HasDrawables));
        SelectedDrawable = null;
        LegendTitle = presentation.LegendTitle;
        Picked = null;
        HighlightLines = null;
        ShowingPhysics = true;
        Legend.Clear();
        Decoding = BuildPhysicsAsync(firstTime: true);
    }

    /// <summary>Finds what a ray (from a click in the view) hits, and shows it.</summary>
    public void Pick(Vector3 origin, Vector3 direction)
    {
        if (!ShowingPhysics || _shown is not { } shown || _physics is not { } physics)
        {
            return;
        }

        if (shown.Pick(origin, direction) is not { } hit || shown.SourceOf(hit.Mesh, hit.Triangle) is not { } source)
        {
            Picked = null;
            HighlightLines = null;
            return;
        }

        PickedItem item = physics.Describe(source, origin + (direction * hit.Distance));
        Picked = item;
        HighlightLines = Outline(item.Outline, 0xFF1A8CFF);
    }

    /// <summary>Shows every legend line again.</summary>
    [RelayCommand]
    private void ShowAllLegend()
    {
        foreach (LegendRowViewModel row in Legend)
        {
            row.IsShown = true;
        }
    }

    /// <summary>Shows only the given legend line.</summary>
    public void ShowOnly(LegendRowViewModel only)
    {
        foreach (LegendRowViewModel row in Legend)
        {
            row.IsShown = ReferenceEquals(row, only);
        }
    }

    partial void OnPickedChanged(PickedItem? value) => OnPropertyChanged(nameof(HasPicked));

    partial void OnShowingPhysicsChanged(bool value) => OnPropertyChanged(nameof(HasContent));

    /// <summary>Lines around a loop of corners (two corners: a segment), lifted a little so they show over the surface.</summary>
    internal static LineVertex[] Outline(IReadOnlyList<Vector3> corners, uint rgba)
    {
        if (corners.Count < 2)
        {
            return [];
        }

        var lift = new Vector3(0, 0, 0.02f);
        var lines = new List<LineVertex>();
        int count = corners.Count == 2 ? 1 : corners.Count;
        for (int i = 0; i < count; i++)
        {
            lines.Add(new LineVertex(corners[i] + lift, rgba));
            lines.Add(new LineVertex(corners[(i + 1) % corners.Count] + lift, rgba));
        }

        return [.. lines];
    }

    /// <summary>Clears what the physics view keeps, when something else is shown.</summary>
    private void LeavePhysics()
    {
        _physics = null;
        _shown = null;
        Picked = null;
        HighlightLines = null;
        Legend.Clear();
        ShowingPhysics = false;
    }

    private async Task BuildPhysicsAsync(bool firstTime)
    {
        if (_physics is not { } physics)
        {
            return;
        }

        int version = ++_physicsVersion;
        HashSet<long> hidden = [.. Legend.Where(r => !r.IsShown).Select(r => r.Row.Key)];
        ModelCaption = firstTime ? "Building the mesh…" : ModelCaption;
        ShownData shown;
        try
        {
            shown = await Task.Run(() => physics.Build(hidden));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            if (version == _physicsVersion)
            {
                Model = null;
                ModelCaption = $"Could not build the mesh: {ex.Message}";
            }

            return;
        }

        if (version != _physicsVersion || !ReferenceEquals(_physics, physics))
        {
            return;
        }

        _shown = shown;
        if (firstTime)
        {
            Legend.Clear();
            foreach (LegendRow row in shown.Legend)
            {
                Legend.Add(new LegendRowViewModel(row, () => Decoding = BuildPhysicsAsync(firstTime: false)));
            }
        }

        Model model = shown.Model;
        Model = model;
        int total = shown.Legend.Sum(r => r.Count);
        ModelCaption = $"{physics.Kind}: {total:N0} polygons, {model.TriangleCount:N0} triangles drawn, {shown.Legend.Count} {(shown.Legend.Count == 1 ? "colour" : "colours")}"
            + (hidden.Count == 0 ? "." : $", {hidden.Count} hidden.")
            + (model.Notes.Count == 0 ? string.Empty : " " + string.Join(" ", model.Notes))
            + " Click a polygon to see what it is.";
        Details =
        [
            new("Name", model.Name),
            new("Size", $"{model.BoundsMax.X - model.BoundsMin.X:0.##} × {model.BoundsMax.Y - model.BoundsMin.Y:0.##} × {model.BoundsMax.Z - model.BoundsMin.Z:0.##} m"),
            new("From", PhysicsInspector.Format(model.BoundsMin)),
            new("To", PhysicsInspector.Format(model.BoundsMax)),
        ];
    }
}
