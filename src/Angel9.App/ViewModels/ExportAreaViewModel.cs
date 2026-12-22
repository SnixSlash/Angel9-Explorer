using System.Globalization;
using System.Numerics;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using Angel9.Formats.World;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Angel9.App.ViewModels;

/// <summary>
/// Export a map area: an area (from what the 2D map shows, or around the selected placement,
/// and editable), which placements, the format and the folder. It counts what the area holds
/// as it changes, and queues a job.
/// </summary>
public sealed partial class ExportAreaViewModel : ObservableObject
{
    private readonly WorldIndex _world;
    private readonly (float X0, float Y0, float X1, float Y1) _shown;
    private readonly Vector2? _selection;
    private int _version;

    /// <param name="shown">What the 2D map shows, in metres.</param>
    /// <param name="selection">Where the selected placement is, if one is.</param>
    public ExportAreaViewModel(WorldIndex world, (float X0, float Y0, float X1, float Y1) shown, Vector2? selection, ModelFileFormat models, string output)
    {
        _world = world;
        _shown = shown;
        _selection = selection;
        Format = models switch { ModelFileFormat.Fbx => 1, ModelFileFormat.Obj => 2, _ => 0 };
        Output = output;
        if (selection is not null)
        {
            UseSelection();
        }
        else
        {
            UseShown();
        }
    }

    [ObservableProperty]
    public partial string X0 { get; set; } = "0";

    [ObservableProperty]
    public partial string Y0 { get; set; } = "0";

    [ObservableProperty]
    public partial string X1 { get; set; } = "0";

    [ObservableProperty]
    public partial string Y1 { get; set; } = "0";

    /// <summary>Metres around the selected placement.</summary>
    [ObservableProperty]
    public partial string Radius { get; set; } = "100";

    [ObservableProperty]
    public partial bool DetailedOnly { get; set; } = true;

    /// <summary>0 GLB, 1 FBX, 2 OBJ.</summary>
    [ObservableProperty]
    public partial int Format { get; set; }

    [ObservableProperty]
    public partial string Output { get; set; }

    /// <summary>"2,345 placements, 312 models" once counted.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "Counting…";

    [ObservableProperty]
    public partial bool CanQueue { get; private set; }

    public bool HasSelection => _selection is not null;

    /// <summary>Finishes when the summary is up to date; for tests.</summary>
    public Task Counting { get; private set; } = Task.CompletedTask;

    public ModelFileFormat Models => Format switch { 1 => ModelFileFormat.Fbx, 2 => ModelFileFormat.Obj, _ => ModelFileFormat.Glb };

    /// <summary>The area typed in, or null with a reason in <see cref="Summary"/>.</summary>
    public WorldBox? Area
    {
        get
        {
            if (!TryParse(X0, out float x0) || !TryParse(Y0, out float y0) || !TryParse(X1, out float x1) || !TryParse(Y1, out float y1))
            {
                return null;
            }

            return x0 == x1 || y0 == y1 ? null : WorldBox.Area(x0, y0, x1, y1);
        }
    }

    public void UseShown() => Set(_shown.X0, _shown.Y0, _shown.X1, _shown.Y1);

    public void UseSelection()
    {
        if (_selection is { } at)
        {
            float r = TryParse(Radius, out float radius) && radius > 0 ? radius : 100;
            Set(at.X - r, at.Y - r, at.X + r, at.Y + r);
        }
    }

    /// <summary>Makes the job (writing placements.csv into the output folder) and returns it.</summary>
    public Task<ExportJob> PlanAsync(string root, Core.Naming.NameDictionary names)
    {
        WorldBox area = Area ?? throw new InvalidOperationException("The area is not valid.");
        var settings = new ExportJobSettings(Output, Models, TextureFileFormat.Png);
        bool detailed = DetailedOnly;
        return Task.Run(() => ExportJobPlanner.MapArea(root, _world, area, detailed, settings, names));
    }

    partial void OnX0Changed(string value) => Recount();

    partial void OnY0Changed(string value) => Recount();

    partial void OnX1Changed(string value) => Recount();

    partial void OnY1Changed(string value) => Recount();

    partial void OnDetailedOnlyChanged(bool value) => Recount();

    partial void OnOutputChanged(string value) => Recount();

    private void Set(float x0, float y0, float x1, float y1)
    {
        X0 = Text(MathF.Min(x0, x1));
        Y0 = Text(MathF.Min(y0, y1));
        X1 = Text(MathF.Max(x0, x1));
        Y1 = Text(MathF.Max(y0, y1));
    }

    private void Recount()
    {
        int version = ++_version;
        if (Area is not { } area)
        {
            Summary = "Give the area as two corners, x and y in metres.";
            CanQueue = false;
            return;
        }

        bool detailed = DetailedOnly;
        Summary = "Counting…";
        CanQueue = false;
        SynchronizationContext? ui = SynchronizationContext.Current;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Counting = shown.Task;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150); // typing: count once it pauses
            if (version != _version)
            {
                shown.TrySetResult();
                return;
            }

            ExportJobPlanner.AreaSummary summary = ExportJobPlanner.Measure(_world, area, detailed);
            void Show()
            {
                if (version == _version)
                {
                    float width = area.Max.X - area.Min.X, height = area.Max.Y - area.Min.Y;
                    Summary = $"{width:N0} × {height:N0} m: {summary.Placements:N0} placements of {summary.Models:N0} models"
                        + (summary.WithoutModel > 0 ? $" ({summary.WithoutModel:N0} placements have no model found)" : string.Empty) + ".";
                    CanQueue = summary.Models > 0 && Output.Trim().Length > 0;
                }

                shown.TrySetResult();
            }

            if (ui is null)
            {
                Show();
            }
            else
            {
                ui.Post(_ => Show(), null);
            }
        });
    }

    private static string Text(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static bool TryParse(string text, out float value) =>
        float.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
