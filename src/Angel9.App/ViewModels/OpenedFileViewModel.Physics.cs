using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;

namespace Angel9.App.ViewModels;

/// <summary>An archive's collision bounds and navmesh tiles: typed from the physics catalogue, shown in the Model tab.</summary>
public sealed partial class OpenedFileViewModel
{
    /// <summary>The collision and navmesh catalogues of every open archive, and the surface names.</summary>
    public PhysicsCatalogueViewModel? Physics { get; set; }

    /// <summary>
    /// Names and types this archive's collision bounds, navmesh tiles and ray-tracing BVHs from its
    /// catalogue (in memory only: the scan cannot tell them apart, and the scan cache stays as it is).
    /// </summary>
    public void ApplyPhysics(PhysicsCatalogue catalogue)
    {
        if (Index is null || catalogue.Items.Length == 0 || !string.Equals(System.IO.Path.GetFullPath(Path), catalogue.ArchivePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        EntryRowViewModel? selected = SelectedEntry;
        EntryRowViewModel? reselect = null;
        EntryRowViewModel[] rows = [.. _sortedEntries];
        bool changed = false;
        for (int i = 0; i < rows.Length; i++)
        {
            ArchiveEntry entry = rows[i].Entry;
            if (PhysicsCatalogue.IsCandidate(entry) && catalogue.ItemAt(entry.Offset) is { } item)
            {
                var row = new EntryRowViewModel(entry.Relabel(item.Label ?? entry.Label, item.Content));
                reselect = ReferenceEquals(rows[i], selected) ? row : reselect;
                rows[i] = row;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        _sortVersion++;
        _sortedEntries = rows;
        BuildCategories(rows.Select(r => r.Entry));
        Refresh();
        if (reselect is not null && VisibleEntries.Contains(reselect))
        {
            SelectedEntry = reselect;
        }
    }

    /// <summary>Shows a collision bound or a navmesh tile in the Model tab, coloured, with its legend.</summary>
    private async Task LoadPhysicsAsync(ArchiveEntry entry, ArchiveIndex index, int version)
    {
        if (entry.Content == ContentKind.RayTracingBvh)
        {
            ModelPreview.ShowMessage($"{entry.DisplayName} is a ray-tracing BVH: the GPU builds it from the model when the game runs, and it holds no geometry of its own (most of its bytes are zero). Collision is in levels.rpf, under Collisions.");
            return;
        }

        SurfaceNames names = Physics?.Names ?? SurfaceNames.Default;
        try
        {
            (CollisionBounds? bounds, NavMesh? tile, IReadOnlyList<string> notes) = await Task.Run(() =>
            {
                ResourceData data = CollisionBounds.Assemble(_source, index, entry);
                if (CollisionBounds.TryRead(data) is { } read)
                {
                    return (read, (NavMesh?)null, data.Notes);
                }

                // A tile has no stored block to take: read it as it is.
                return ((CollisionBounds?)null, NavMesh.TryRead(data), data.Notes);
            });
            if (version != _modelVersion)
            {
                return;
            }

            string assembly = notes.Count == 0 ? string.Empty : " " + string.Join(" ", notes);
            string name = entry.Label ?? entry.DisplayName;
            if (bounds is not null)
            {
                string place = bounds.IsPlacedInWorld ? $"in the world at {PhysicsInspector.Format(bounds.Centre)}" : "around a model's origin (placed with the model)";
                var presentation = new PhysicsPresentation(
                    "Collision",
                    "Surfaces",
                    hidden => CollisionModel.Build(bounds, name, names, hidden.Select(h => (ushort)h).ToHashSet()),
                    (source, point) => PhysicsInspector.Describe(bounds, source, names, point));
                ModelPreview.ShowPhysics(presentation, $"{entry.DisplayName}: collision bounds, {bounds.Children.Count:N0} geometries, {bounds.PolygonCount:N0} polygons, {place}.{assembly}");
            }
            else if (tile is not null)
            {
                string place = tile.IsVehicle ? "a vehicle's navmesh, in its own space" : $"tile {tile.TileX}, {tile.TileY} at {tile.Min.X:0}, {tile.Min.Y:0}";
                var presentation = new PhysicsPresentation(
                    "Navmesh",
                    "Polygon kinds",
                    hidden => NavMeshModel.Build(tile, name, hidden),
                    (source, point) => PhysicsInspector.Describe(tile, source.Item, point));
                ModelPreview.ShowPhysics(presentation, $"{entry.DisplayName}: navmesh, {tile.Polygons.Length:N0} polygons, {place}.{assembly}");
            }
            else
            {
                ModelPreview.ShowMessage($"{entry.DisplayName} is neither collision nor a navmesh tile.{assembly}");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            if (version == _modelVersion)
            {
                ModelPreview.ShowMessage($"Could not read it: {ex.Message}");
            }
        }
    }
}
