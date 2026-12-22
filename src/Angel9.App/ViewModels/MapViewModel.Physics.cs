using System.ComponentModel;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.Archives;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Formats.Resources;
using Angel9.Render.World;

namespace Angel9.App.ViewModels;

/// <summary>The map's collision, navmesh and path layers, in 2D and 3D, and what a click on them hit.</summary>
public sealed partial class MapViewModel
{
    private PhysicsCatalogueViewModel? _physics;
    private PhysicsOverlay? _overlay;
    private int _overlayCatalogues = -1;

    /// <summary>The collision and navmesh catalogues of the open archives, and the road graph.</summary>
    public PhysicsCatalogueViewModel? Physics
    {
        get => _physics;
        set
        {
            if (_physics is not null)
            {
                _physics.PropertyChanged -= OnPhysicsChanged;
            }

            _physics = value;
            if (_physics is not null)
            {
                _physics.PropertyChanged += OnPhysicsChanged;
            }

            PropertyChanged -= OnOwnChanged;
            PropertyChanged += OnOwnChanged;
        }
    }

    /// <summary>Collision near the camera in 3D; bounds' boxes, and close up their polygons, on the 2D map.</summary>
    [ObservableProperty]
    public partial bool ShowCollision { get; set; }

    /// <summary>Navmesh tiles near the camera in 3D, and on the 2D map.</summary>
    [ObservableProperty]
    public partial bool ShowNavMesh { get; set; }

    /// <summary>The road graph's paths, in 3D and on the 2D map.</summary>
    [ObservableProperty]
    public partial bool ShowPaths { get; set; }

    /// <summary>False hides the map's models in 3D, leaving collision and navmeshes on their own.</summary>
    [ObservableProperty]
    public partial bool ShowWorldModels { get; set; } = true;

    /// <summary>What a click on collision, a navmesh or a path hit; null for nothing.</summary>
    [ObservableProperty]
    public partial PickedItem? Picked { get; private set; }

    public bool HasPicked => Picked is not null;

    /// <summary>Where the layers stand, for the readout: what is drawn, and why something is not.</summary>
    [ObservableProperty]
    public partial string LayerStatus { get; private set; } = string.Empty;

    /// <summary>The 2D map's layer, once any layer was turned on.</summary>
    [ObservableProperty]
    public partial PhysicsMapRaster? MapOverlay { get; private set; }

    public bool AnyLayer => ShowCollision || ShowNavMesh || ShowPaths;

    /// <summary>Shows what a click in 3D on the overlay hit: the polygon under the point.</summary>
    public async Task PickOverlayAsync(OverlayHit hit, Vector3 point, Vector3 eye)
    {
        if (_overlay is not { } overlay)
        {
            return;
        }

        try
        {
            PickedItem? item = await Task.Run(() =>
            {
                OverlayData data = overlay.DataOf(hit.Item) ?? overlay.Load(hit.Item);
                Vector3 direction = Vector3.Normalize(point - eye);
                return data.Shown.Pick(eye, direction) is { } triangle && data.Shown.SourceOf(triangle.Mesh, triangle.Triangle) is { } source
                    ? data.Describe(source, eye + (direction * triangle.Distance))
                    : null;
            });
            ShowPicked(item);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            LayerStatus = $"Could not read {hit.Item.Name}: {ex.Message}";
        }
    }

    /// <summary>Shows what a click on the 2D map hit, if a layer is on and has something there. Returns false otherwise.</summary>
    public bool PickOverlay2D(Vector2 point, double metresPerPixel)
    {
        if (!AnyLayer || MapOverlay is not { } layer || layer.Pick(point, Math.Max(2, metresPerPixel * 7)) is not { } item)
        {
            return false;
        }

        ShowPicked(item);
        return true;
    }

    /// <summary>Clears the overlay's selection (when a placement is selected instead).</summary>
    public void ClearPicked() => ShowPicked(null);

    partial void OnShowCollisionChanged(bool value) => UpdateLayers();

    partial void OnShowNavMeshChanged(bool value) => UpdateLayers();

    partial void OnShowPathsChanged(bool value) => UpdateLayers();

    partial void OnShowWorldModelsChanged(bool value)
    {
        if (Streamer is { } streamer)
        {
            streamer.ShowWorld = value;
        }

        // Collision on its own reads better opaque: the overlay is made again in that style.
        if (AnyLayer)
        {
            UpdateLayers();
        }
    }

    partial void OnPickedChanged(PickedItem? value) => OnPropertyChanged(nameof(HasPicked));

    /// <summary>Called when the 3D view's streamer is made.</summary>
    partial void OnStreamerCreated(WorldStreamer streamer);

    /// <summary>Called when the 3D view's streamer is made: it draws the layers too.</summary>
    partial void OnStreamerCreated(WorldStreamer streamer)
    {
        streamer.ShowWorld = ShowWorldModels;
        streamer.Overlay = AnyLayer ? _overlay : null;
    }

    private void ShowPicked(PickedItem? item)
    {
        Picked = item;
        if (item is not null && Selected is not null)
        {
            Selected = null;
        }

        if (_overlay is { } overlay)
        {
            overlay.Extra = item is null ? [] : ModelPreviewViewModel.Outline(item.Outline, 0xFF1A8CFF);
            Streamer?.Refresh();
        }

        SelectionPoint = item is null ? SelectionPoint : new Vector2(item.Point.X, item.Point.Y);
    }

    // A placement selected elsewhere (the map, the search lists) replaces what the layers picked.
    private void OnOwnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Selected) && Selected is not null && Picked is not null)
        {
            ShowPicked(null);
        }
    }

    private void OnPhysicsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PhysicsCatalogueViewModel.Catalogues) && AnyLayer)
        {
            UpdateLayers();
        }
        else if (e.PropertyName == nameof(PhysicsCatalogueViewModel.IsBuilding) && AnyLayer)
        {
            UpdateStatus();
        }
    }

    private async void UpdateLayers()
    {
        OnPropertyChanged(nameof(AnyLayer));
        if (!AnyLayer)
        {
            if (_overlay is not null)
            {
                _overlay.ShowCollision = _overlay.ShowNavMesh = _overlay.ShowPaths = false;
            }

            if (MapOverlay is { } off)
            {
                off.ShowCollision = off.ShowNavMesh = off.ShowPaths = false;
            }

            if (Streamer is { } streamer)
            {
                streamer.Overlay = null;
            }

            MapOverlay = null;
            LayerStatus = string.Empty;
            return;
        }

        PhysicsOverlay? overlay = EnsureOverlay();
        if (overlay is null)
        {
            UpdateStatus();
            return;
        }

        overlay.ShowCollision = ShowCollision;
        overlay.ShowNavMesh = ShowNavMesh;
        overlay.ShowPaths = ShowPaths;
        PhysicsMapRaster layer = MapOverlay ?? new PhysicsMapRaster(overlay);
        layer.ShowCollision = ShowCollision;
        layer.ShowNavMesh = ShowNavMesh;
        layer.ShowPaths = ShowPaths;
        MapOverlay = null; // set again so the map draws with the new settings
        MapOverlay = layer;
        if (Streamer is { } streamer3D)
        {
            streamer3D.Overlay = overlay;
            streamer3D.Refresh();
        }

        UpdateStatus();
        if (ShowPaths && overlay.Roads is null && _physics is { } physics)
        {
            LayerStatus = "Reading the road graph…";
            RoadGraph? roads = await physics.RoadsAsync();
            if (roads is not null && ReferenceEquals(overlay, _overlay))
            {
                overlay.Roads = roads;
                Streamer?.Refresh();
                MapOverlay = null;
                MapOverlay = layer;
            }

            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        if (_physics is not { } physics)
        {
            LayerStatus = "Collision and navmeshes need the game folder's archives open in the Files view.";
            return;
        }

        int bounds = _overlay?.Items.Count(i => i.Kind == PhysicsKind.Bounds) ?? 0;
        int tiles = _overlay?.Items.Count(i => i.Kind == PhysicsKind.NavMesh) ?? 0;
        var parts = new List<string>();
        if (ShowCollision)
        {
            parts.Add(bounds > 0 ? $"collision: {bounds:N0} bounds" : "collision: levels.rpf not catalogued yet");
        }

        if (ShowNavMesh)
        {
            parts.Add(tiles > 0 ? $"navmesh: {tiles:N0} tiles" : "navmesh: navmeshes.rpf not catalogued yet");
        }

        if (ShowPaths)
        {
            parts.Add(_overlay?.Roads is { } roads ? $"paths: {roads.Nodes.Length:N0} nodes" : "paths: not read yet");
        }

        LayerStatus = string.Join(" · ", parts) + (physics.IsBuilding ? $" · {physics.StatusText}" : string.Empty);
    }

    /// <summary>The overlay over every catalogued archive's world-space bounds and tiles; made again when catalogues arrive.</summary>
    private PhysicsOverlay? EnsureOverlay()
    {
        if (_physics is not { } physics)
        {
            return null;
        }

        IReadOnlyList<PhysicsCatalogue> catalogues = physics.Catalogues;
        int stamp = catalogues.Sum(c => c.Items.Length + c.ArchivePath.Length) * 2 + (ShowWorldModels ? 0 : 1);
        if (_overlay is not null && stamp == _overlayCatalogues)
        {
            return _overlay;
        }

        var items = new List<OverlayItem>();
        foreach (PhysicsCatalogue catalogue in catalogues)
        {
            // One tile per area: the copies of a tile in other places are the same.
            var tiles = new Dictionary<uint, PhysicsItem>();
            foreach (PhysicsItem item in catalogue.Items)
            {
                if (!item.InWorld)
                {
                    continue;
                }

                if (item.Kind == PhysicsKind.NavMesh)
                {
                    if (!tiles.TryGetValue(item.AreaId, out PhysicsItem kept) || item.Count > kept.Count)
                    {
                        tiles[item.AreaId] = item;
                    }
                }
                else if (item.Kind == PhysicsKind.Bounds)
                {
                    items.Add(new OverlayItem((catalogue.ArchivePath, item.Offset), item.Kind, item.Min, item.Max, item.Label ?? "collision"));
                }
            }

            foreach (PhysicsItem tile in tiles.Values)
            {
                items.Add(new OverlayItem((catalogue.ArchivePath, tile.Offset), tile.Kind, tile.Min, tile.Max, tile.Label ?? "navmesh"));
            }
        }

        RoadGraph? roads = _overlay?.Roads;
        _overlay = new PhysicsOverlay(items, Load) { Roads = roads, Opaque = !ShowWorldModels };
        _overlayCatalogues = stamp;
        MapOverlay = null;
        return _overlay;
    }

    /// <summary>Reads and builds one bound or tile (on a loader thread).</summary>
    private OverlayData Load(OverlayItem item, CancellationToken cancellationToken)
    {
        (string path, long offset) = ((string, long))item.Key;
        if (_physics?.SourceOf(path) is not { } open)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is no longer open.");
        }

        ArchiveEntry entry = Find(open.Index, offset) ?? throw new InvalidDataException($"There is no entry at 0x{offset:X}.");
        SurfaceNames names = _physics.Names;
        if (item.Kind == PhysicsKind.Bounds)
        {
            CollisionBounds bounds = CollisionBounds.TryRead(CollisionBounds.Assemble(open.Source, open.Index, entry, cancellationToken))
                ?? throw new InvalidDataException($"{item.Name} is not a collision bound.");
            string where = $"{item.Name} in {Path.GetFileName(path)} at 0x{offset:X}";
            return new OverlayData(CollisionModel.Build(bounds, item.Name, names), (source, point) => PhysicsInspector.Describe(bounds, source, names, point, where));
        }

        NavMesh tile = NavMesh.TryRead(ResourceAssembler.Assemble(open.Source, open.Index, entry, cancellationToken, includeGraphics: false))
            ?? throw new InvalidDataException($"{item.Name} is not a navmesh tile.");
        return new OverlayData(NavMeshModel.Build(tile, item.Name, lift: 0.12f), (source, point) => PhysicsInspector.Describe(tile, source.Item, point));
    }

    private static ArchiveEntry? Find(ArchiveIndex index, long offset)
    {
        int lo = 0, hi = index.Entries.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            long at = index.Entries[mid].Offset;
            if (at == offset)
            {
                return index.Entries[mid];
            }

            if (at < offset)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return null;
    }
}
