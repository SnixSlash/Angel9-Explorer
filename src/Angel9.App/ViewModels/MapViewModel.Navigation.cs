using System.Globalization;
using System.Numerics;
using Angel9.Formats.World;
using Angel9.Render.World;

namespace Angel9.App.ViewModels;

/// <summary>Jumps into the map from elsewhere: global search, the Related panel, history.</summary>
public sealed partial class MapViewModel
{
    /// <summary>
    /// Shows a placed model as the map's own search does: its name in the search box, the model
    /// picked, its placements listed and marked, the 2D map framing them.
    /// </summary>
    public void ShowPlacedModel(uint hash, string name)
    {
        Is3D = false;
        SearchText = name;
        MapModelRow? row = SearchResults.FirstOrDefault(r => r.Hit.Hash == hash);
        if (row is null && Search?.Get(hash) is { } hit)
        {
            row = new MapModelRow(hit);
            SearchResults.Insert(0, row);
        }

        SelectedModel = row;
    }

    /// <summary>Selects a placement and flies to it in 3D (or shows it on the 2D map). Returns false if the world has no such placement.</summary>
    public bool GoToPlacement(WorldPlacement placement, bool fly)
    {
        if (World is not { } world
            || (placement.IsProp ? (uint)placement.Batch >= (uint)world.Batches.Length : (ulong)placement.Index >= (ulong)world.Entities.Length))
        {
            return false;
        }

        Selected = placement;
        if (fly)
        {
            FlyToSelection();
        }
        else
        {
            ShowSelectionOnMap();
        }

        return true;
    }

    /// <summary>
    /// Shows a map file: the 2D map framing its entities, each marked, and the summary saying
    /// what it is. Found by its archive and entry, or else by its name hash.
    /// </summary>
    public bool ShowMapFile(uint hash, string archivePath, long entryOffset, string name)
    {
        if (World is not { } world || FindMapFile(world, hash, archivePath, entryOffset) is not int index)
        {
            return false;
        }

        MapFile file = world.MapFiles[index];
        var points = new List<Vector2>(file.EntityCount);
        for (int i = file.FirstEntity; i < file.FirstEntity + file.EntityCount && i < world.Entities.Length; i++)
        {
            points.Add(new Vector2(world.Entities[i].Position.X, world.Entities[i].Position.Y));
        }

        for (int b = file.FirstBatch; b < file.FirstBatch + file.BatchCount && b < world.Batches.Length; b++)
        {
            PropBatch batch = world.Batches[b];
            points.Add(new Vector2((batch.Min.X + batch.Max.X) / 2, (batch.Min.Y + batch.Max.Y) / 2));
        }

        Selected = null;
        SelectedModel = null;
        Is3D = false;
        HitPoints = points;
        _shownMapFile = (file.NameHash, name, world.Archives[file.Archive].Path, file.EntryOffset, points);
        SearchSummary = $"{name}: {file.EntityCount:N0} entities and {file.BatchCount:N0} prop batches, marked on the map.";
        if (points.Count > 0)
        {
            Vector2 min = points.Aggregate(Vector2.Min), max = points.Aggregate(Vector2.Max);
            CenterRequested?.Invoke(this, ((min + max) / 2, Math.Clamp(Math.Max(max.X - min.X, max.Y - min.Y) / 600, 0.2, 40)));
        }

        return true;
    }

    private (uint Hash, string Name, string ArchivePath, long EntryOffset, IReadOnlyList<Vector2> Points)? _shownMapFile;

    /// <summary>The map file <see cref="ShowMapFile"/> marked, while its marks are still the ones shown.</summary>
    public (uint Hash, string Name, string ArchivePath, long EntryOffset)? ShownMapFile =>
        _shownMapFile is { } shown && ReferenceEquals(HitPoints, shown.Points) && Selected is null && SelectedModel is null
            ? (shown.Hash, shown.Name, shown.ArchivePath, shown.EntryOffset)
            : null;

    /// <summary>The map file at this archive and entry, else the first with this name hash.</summary>
    public static int? FindMapFile(WorldIndex world, uint hash, string archivePath, long entryOffset)
    {
        string full = Path.GetFullPath(archivePath);
        int? byName = null;
        for (int i = 0; i < world.MapFiles.Length; i++)
        {
            MapFile file = world.MapFiles[i];
            if (file.EntryOffset == entryOffset && (uint)file.Archive < (uint)world.Archives.Count
                && string.Equals(Path.GetFullPath(world.Archives[file.Archive].Path), full, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }

            if (byName is null && file.NameHash == hash)
            {
                byName = i;
            }
        }

        return byName;
    }

    /// <summary>
    /// Goes to a point: without a height (NaN), the 2D map centred on it and marked; with one,
    /// the 3D view above it.
    /// </summary>
    public void GoToPoint(Vector3 point)
    {
        Selected = null;
        string label = float.IsNaN(point.Z)
            ? string.Create(CultureInfo.InvariantCulture, $"{point.X:0.##}, {point.Y:0.##}")
            : string.Create(CultureInfo.InvariantCulture, $"{point.X:0.##}, {point.Y:0.##}, {point.Z:0.##}");
        if (float.IsNaN(point.Z))
        {
            Is3D = false;
            SelectionPoint = new Vector2(point.X, point.Y);
            SearchSummary = $"Marked {label}.";
            CenterRequested?.Invoke(this, (new Vector2(point.X, point.Y), 0.5));
        }
        else
        {
            SelectionPoint = new Vector2(point.X, point.Y);
            FlyTo(WorldViews.Above(point, label));
        }
    }
}
