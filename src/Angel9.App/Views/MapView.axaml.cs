using System.ComponentModel;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Angel9.App.Controls;
using Angel9.App.ViewModels;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;
using Angel9.Render.World;

namespace Angel9.App.Views;

/// <summary>
/// The map explorer's view: the 2D map, the 3D view (made the first time it is shown, then kept
/// so its loaded models stay), the search and views panel and the inspector. The 3D view is a
/// native window, so nothing is drawn over it: its controls sit above it and its readout below.
/// </summary>
public partial class MapView : UserControl
{
    private MapViewModel? _viewModel;
    private GpuViewport? _world;
    private bool _cameraPlaced;

    // Fires once the 3D view has drawn nothing new for a few seconds: then memory is given back.
    private readonly DispatcherTimer _settled = new() { Interval = TimeSpan.FromSeconds(3) };

    // The 3D view's width over its height, kept for the streaming thread (which must not read the UI's bounds).
    private volatile float _aspect = 1.5f;

    // Where the pointer last was on the 2D map, for clicks on its layers.
    private Vector2? _lastPointer;

    // A camera asked for before the 3D view was ready (it waits for the textures to be found first).
    private WorldViewpoint? _pendingView;

    public MapView()
    {
        InitializeComponent();
        _settled.Tick += (_, _) =>
        {
            // Too soon after the last trim: ask again once it may run, if the view is still idle then.
            _settled.Stop();
            if (MemoryTrim.AfterLoading() is { } wait)
            {
                _settled.Interval = wait;
                _settled.Start();
            }
        };
        Map2D.PlacementClicked += (_, placement) =>
        {
            if (_viewModel is { } vm)
            {
                // With a layer on, what it has under the pointer comes first.
                if (_lastPointer is { } point && vm.PickOverlay2D(point, Map2D.View.MetresPerPixel))
                {
                    return;
                }

                vm.Selected = placement;
            }
        };
        Map2D.FlyRequested += (_, point) => _viewModel?.FlyToPoint(point);
        Map2D.PointerWorldChanged += (_, point) =>
        {
            _lastPointer = point ?? _lastPointer;
            UpdatePointerText(point);
        };
        Map2D.ViewChanged += (_, _) => UpdatePointerText(null);
        Map2D.ReadBatch = batch => _viewModel?.ReadBatch(batch) ?? [];
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        MapColumns.SizeChanged += (_, _) => ApplyPanels();
        MapColumns.ColumnDefinitions[2].MinWidth = 360;
        ApplyPanels();
    }

    private UiSettings _layout = new();
    private bool _relatedShown = true;

    /// <summary>The window's remembered layout: the side panels' widths and whether they show, and Related's height.</summary>
    public UiSettings Layout
    {
        get => _layout;
        set
        {
            _layout = value;
            ApplyPanels();
        }
    }

    /// <summary>Gives Related under the inspector its view model (the window's, shared with the sidebar's Related).</summary>
    public void AttachRelated(object related) => MapRelated.DataContext = related;

    /// <summary>
    /// Shows or hides Related under the inspector: <paramref name="on"/> is the window's Related
    /// switch; it takes room only once it has something to say. While on it keeps looking at the
    /// selection (at no height), so it can tell when it has.
    /// </summary>
    public void SetRelatedShown(bool on, bool hasSubject)
    {
        _relatedOn = on;
        _relatedShown = on && hasSubject;
        ApplyPanels();
    }

    private bool _relatedOn = true;

    /// <summary>Puts the keys in the box that finds placed models (Ctrl+F on the map).</summary>
    public void FocusSearch()
    {
        if (!LeftPanel.IsVisible)
        {
            // Folded away: show it, even if the right panel has to fold for it.
            ShowPanel(left: true);
        }

        MapSearchBox.Focus();
        MapSearchBox.SelectAll();
    }

    /// <summary>
    /// Sizes the side panels: each as wide as it was left, shown if wanted and if the view keeps
    /// at least <see cref="UiSettings.MinMapViewWidth"/> beside it (the left folds first).
    /// </summary>
    private void ApplyPanels()
    {
        double width = MapColumns.Bounds.Width > 0 ? MapColumns.Bounds.Width : double.MaxValue / 4;
        (bool left, bool right) = _layout.MapPanelsFor(width);
        ColumnDefinitions columns = MapColumns.ColumnDefinitions;
        columns[0].Width = new GridLength(left ? _layout.MapLeftWidth : 0);
        columns[1].Width = new GridLength(left ? 4 : 0);
        columns[3].Width = new GridLength(right ? 4 : 0);
        columns[4].Width = new GridLength(right ? _layout.MapRightWidth : 0);
        LeftPanel.IsVisible = left;
        LeftSplitter.IsVisible = left;
        RightPanel.IsVisible = right;
        RightSplitter.IsVisible = right;
        LeftPanelToggle.IsChecked = left;
        RightPanelToggle.IsChecked = right;

        RowDefinitions rows = RightPanel.RowDefinitions;
        rows[1].Height = new GridLength(_relatedShown ? 4 : 0);
        rows[2].Height = new GridLength(_relatedShown ? _layout.RelatedHeight : 0);
        MapRelatedSplitter.IsVisible = _relatedShown;
        MapRelated.IsVisible = _relatedOn;
    }

    private void OnLeftPanelToggleClick(object? sender, RoutedEventArgs e) => TogglePanel(left: true, LeftPanelToggle.IsChecked == true);

    private void OnRightPanelToggleClick(object? sender, RoutedEventArgs e) => TogglePanel(left: false, RightPanelToggle.IsChecked == true);

    private void TogglePanel(bool left, bool show)
    {
        if (show)
        {
            ShowPanel(left);
        }
        else
        {
            if (left)
            {
                _layout.MapLeftShown = false;
            }
            else
            {
                _layout.MapRightShown = false;
            }

            ApplyPanels();
            _layout.Save();
        }
    }

    /// <summary>Shows a side panel; if the window is too narrow for both, the other one folds away.</summary>
    private void ShowPanel(bool left)
    {
        if (left)
        {
            _layout.MapLeftShown = true;
        }
        else
        {
            _layout.MapRightShown = true;
        }

        double width = MapColumns.Bounds.Width;
        (bool l, bool r) = _layout.MapPanelsFor(width);
        if (width > 0 && (left ? !l : !r))
        {
            if (left)
            {
                _layout.MapRightShown = false;
            }
            else
            {
                _layout.MapLeftShown = false;
            }
        }

        ApplyPanels();
        _layout.Save();
    }

    private void OnSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        ColumnDefinitions columns = MapColumns.ColumnDefinitions;
        if (ReferenceEquals(sender, LeftSplitter))
        {
            _layout.MapLeftWidth = columns[0].ActualWidth;
        }
        else
        {
            _layout.MapRightWidth = columns[4].ActualWidth;
        }

        ApplyPanels();
        _layout.Save();
    }

    private void OnRelatedSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        _layout.RelatedHeight = RightPanel.RowDefinitions[2].ActualHeight;
        ApplyPanels();
        _layout.Save();
    }

    /// <summary>How many layers are on, for the Layers button: those the mode shows.</summary>
    private void UpdateLayerCount()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        int on = (vm.ShowCollision ? 1 : 0) + (vm.ShowNavMesh ? 1 : 0) + (vm.ShowPaths ? 1 : 0);
        on += vm.Is3D
            ? (vm.ShowWorldModels ? 1 : 0) + (vm.MarkLights ? 1 : 0) + (vm.ShowShadows ? 1 : 0) + (vm.ShowLampLight ? 1 : 0) + (vm.ShowBloom ? 1 : 0) + (vm.ShowGrass ? 1 : 0) + (vm.ShowGameColors ? 1 : 0)
            : (vm.ShowDetailed ? 1 : 0) + (vm.ShowLod ? 1 : 0) + (vm.ShowSlod ? 1 : 0) + (vm.ShowProps ? 1 : 0)
                + (vm.ShowInteriors ? 1 : 0) + (vm.ShowWater ? 1 : 0) + (vm.ShowMapFiles ? 1 : 0) + (vm.ShowRelief ? 1 : 0);
        LayerCountText.Text = on.ToString(System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>The 3D view, once it has been shown (for checks and screenshots).</summary>
    public GpuViewport? WorldViewport => _world;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is { } old)
        {
            old.PropertyChanged -= OnViewModelChanged;
            old.FlyToRequested -= OnFlyToRequested;
            old.CenterRequested -= OnCenterRequested;
        }

        _viewModel = DataContext as MapViewModel;
        if (_viewModel is { } vm)
        {
            vm.PropertyChanged += OnViewModelChanged;
            vm.FlyToRequested += OnFlyToRequested;
            vm.CenterRequested += OnCenterRequested;
            UpdateLayerCount();
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        if (e.PropertyName is { } name && (name.StartsWith("Show", StringComparison.Ordinal) || name is nameof(MapViewModel.MarkLights) or nameof(MapViewModel.Is3D)))
        {
            UpdateLayerCount();
        }

        switch (e.PropertyName)
        {
            case nameof(MapViewModel.Is3D) when vm.Is3D:
                ShowWorld();
                break;
            case nameof(MapViewModel.Is3D):
                // Back on the map: show where the camera went.
                if (_world is { } world && _cameraPlaced)
                {
                    Vector3 eye = world.Camera.Fly.Position;
                    Map2D.CenterOn(eye.X, eye.Y);
                }

                Map2D.Focus();
                break;
            case nameof(MapViewModel.Settings3D) when _world is { } shown:
                shown.Settings = vm.Settings3D;
                break;
            case nameof(MapViewModel.FlySpeed) when _world is { } flying:
                if (Math.Abs(flying.Camera.Fly.Speed - vm.FlySpeed) > vm.FlySpeed * 0.01)
                {
                    flying.Camera.SetFlySpeed((float)vm.FlySpeed);
                }

                break;
            case nameof(MapViewModel.State) when vm.State != MapState.Ready:
                ForgetWorld();
                break;
        }
    }

    /// <summary>Makes the 3D view (once), gives it the streamed world, and starts the camera where the map is.</summary>
    private async void ShowWorld()
    {
        if (_viewModel is not { } vm || vm.World is null)
        {
            return;
        }

        if (!vm.TexturesReady.IsCompleted)
        {
            vm.Readout = "Finding the textures in the game's pools…";
            await vm.TexturesReady;
        }

        if (vm.EnsureStreamer() is not { } streamer)
        {
            return;
        }

        if (_world is null)
        {
            var world = new GpuViewport
            {
                CanFrame = false,
                Settings = vm.Settings3D,
            };
            ToolTip.SetTip(world, "W A S D fly, Q and E go down and up, drag to look around, wheel for speed, Shift for four times as fast. Click selects.");
            world.Clicked += OnWorldClicked;
            world.PropertyChanged += (_, e) =>
            {
                if (e.Property == GpuViewport.StatsProperty)
                {
                    UpdateReadout();
                }
                else if (e.Property == BoundsProperty && world.Bounds.Height > 0)
                {
                    _aspect = (float)(world.Bounds.Width / world.Bounds.Height);
                }
            };
            world.Failed += (_, reason) =>
            {
                if (_viewModel is { } model)
                {
                    model.Readout = $"The 3D view cannot use the GPU here: {reason}";
                }
            };
            _world = world;

            // The camera goes where it should start before the streamer and the renderer see it, or
            // they load the default view's surroundings first and keep them (about 0.5 GB of GPU memory).
            PlaceStartCamera(vm);
            world.SetScene(streamer.Scene, frame: false);
            streamer.Eye = () => world.Camera.View(1).Eye;
            streamer.View = () =>
            {
                CameraView view = world.Camera.View(_aspect);
                return ViewCone.Of(view.Eye, view.Forward, view.FieldOfView, view.Aspect);
            };
            streamer.Updated += () => world.View?.Invalidate();
            world.Bind(IsVisibleProperty, new Avalonia.Data.Binding(nameof(MapViewModel.Is3D)));
            ViewHost.Children.Add(world);
        }

        PlaceStartCamera(vm);

        Dispatcher.UIThread.Post(() => _world?.Focus(), DispatcherPriority.Background);
    }

    /// <summary>Puts the camera where a fly-to asked for, or, the first time, above the middle of the 2D map.</summary>
    private void PlaceStartCamera(MapViewModel vm)
    {
        if (_pendingView is { } pending)
        {
            _pendingView = null;
            PlaceCamera(pending);
        }
        else if (!_cameraPlaced)
        {
            // From the middle of the 2D map, looking north.
            (double x, double y) = Map2D.View.ToWorld(Map2D.View.Width / 2.0, Map2D.View.Height / 2.0);
            float ground = vm.Raster?.GroundNear((float)x, (float)y) ?? 0;
            PlaceCamera(WorldViews.Above(new Vector3((float)x, (float)y, ground)));
        }
    }

    private void PlaceCamera(WorldViewpoint view)
    {
        if (_world is not { } world)
        {
            return;
        }

        world.Camera.PlaceFly(view.ToCamera());
        _cameraPlaced = true;
        world.View?.Invalidate();
        _viewModel?.Streamer?.Refresh();
        UpdateReadout();

        // The keys fly at once, without clicking into the view first.
        Dispatcher.UIThread.Post(() => _world?.Focus(), DispatcherPriority.Background);
    }

    private void OnFlyToRequested(object? sender, WorldViewpoint view)
    {
        if (_world is null)
        {
            // Placed once the 3D view is made.
            _pendingView = view;
            ShowWorld();
            return;
        }

        PlaceCamera(view);
    }

    private void OnCenterRequested(object? sender, (Vector2 Point, double? Scale) request) =>
        Map2D.CenterOn(request.Point.X, request.Point.Y, request.Scale);

    private async void OnWorldClicked(object? sender, Point point)
    {
        if (_world?.View is not { } view || _viewModel is not { } vm)
        {
            return;
        }

        double scaling = _world.RenderScaling;
        try
        {
            PickResult? pick = await view.PickAsync((int)(point.X * scaling), (int)(point.Y * scaling));
            if (pick is not null && WorldStreamer.OverlayOf(pick) is OverlayHit hit && _world is { } shown)
            {
                await vm.PickOverlayAsync(hit, pick.Point, shown.Camera.Fly.Position);
                return;
            }

            vm.Selected = pick is null ? null : WorldStreamer.PlacementOf(pick);
        }
        catch (InvalidOperationException ex)
        {
            vm.Readout = $"Picking failed: {ex.Message}";
        }
    }

    /// <summary>Frame rate and costs from the renderer, what the streamer chose, and where the camera is.</summary>
    private void UpdateReadout()
    {
        if (_world is not { } world || _viewModel is not { } vm)
        {
            return;
        }

        FlyCamera fly = world.Camera.Fly;
        if (Math.Abs(fly.Speed - vm.FlySpeed) > vm.FlySpeed * 0.01)
        {
            vm.FlySpeed = fly.Speed; // the wheel changed it
        }

        vm.CameraMarker = new MapCameraMarker(fly.Position.X, fly.Position.Y, fly.Yaw);
        FrameStats stats = world.Stats;
        // Restarted by every new frame (loading draws frames as content arrives, and so does flying),
        // so it fires only once the view has been quiet for a few seconds.
        _settled.Stop();
        if (stats.Width > 0)
        {
            _settled.Interval = TimeSpan.FromSeconds(3);
            _settled.Start();
        }

        WorldStreamStats stream = vm.Streamer?.Stats ?? WorldStreamStats.Empty;
        string frame = stats.Width == 0 ? "Starting the GPU…" : stats.Summary;
        vm.Readout = $"{frame} · chosen {stream.Entities:N0} entities + {stream.Props:N0} props of {stream.Archetypes:N0} models"
            + (stream.HeldInView > 0 ? $", {stream.HeldInView:N0} stand-ins waiting" : string.Empty)
            + (stream.Grass > 0 ? $" · grass {stream.Grass:N0}" : string.Empty)
            + (vm.Lights is { } lights ? $" · lights {vm.Streamer?.PlacedLights ?? 0:N0} near + {lights.Distant.Length:N0} far" : vm.Streamer is not null ? " · reading the lights…" : string.Empty)
            + $" · at {fly.Position.X:0}, {fly.Position.Y:0}, {fly.Position.Z:0}";
    }

    private void UpdatePointerText(Vector2? point)
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        double metresPerPixel = Map2D.View.MetresPerPixel * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        string scale = metresPerPixel >= 1 ? $"{metresPerPixel:0.#} m per pixel" : $"{1 / metresPerPixel:0.#} pixels per metre";
        vm.PointerText = point is { } p ? $"{p.X:0}, {p.Y:0} · {scale}" : scale;
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel is { } vm && e.Source is not TextBox)
        {
            vm.Selected = null;
        }
    }

    private void ForgetWorld()
    {
        if (_world is { } world)
        {
            ViewHost.Children.Remove(world);
            _world = null;
        }

        _cameraPlaced = false;
    }

    private void OnOpenGameClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window)
        {
            window.OpenFolderFromMap();
        }
    }

    private void OnStartViewClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WorldViewpoint view })
        {
            _viewModel?.FlyTo(view);
        }
    }

    private void OnAddBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        if (vm.Is3D && _world is { } world)
        {
            vm.AddBookmark(WorldViewpoint.From("Bookmark", world.Camera.Fly));
        }
        else
        {
            (double x, double y) = Map2D.View.ToWorld(Map2D.View.Width / 2.0, Map2D.View.Height / 2.0);
            float ground = vm.Raster?.GroundNear((float)x, (float)y) ?? 0;
            vm.AddBookmark(WorldViews.Above(new Vector3((float)x, (float)y, ground)));
        }
    }

    private void OnBookmarkGoClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MapBookmarkRow row })
        {
            _viewModel?.FlyTo(row.View);
        }
    }

    private void OnBookmarkRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MapBookmarkRow row })
        {
            _viewModel?.RemoveBookmark(row);
        }
    }

    private void OnBookmarkRenamed(object? sender, RoutedEventArgs e) => _viewModel?.SaveBookmarks();

    private void OnOpenModelClick(object? sender, RoutedEventArgs e) => _viewModel?.OpenSelectedModel();

    private void OnFlyHereClick(object? sender, RoutedEventArgs e) => _viewModel?.FlyToSelection();

    private void OnShowOnMapClick(object? sender, RoutedEventArgs e) => _viewModel?.ShowSelectionOnMap();

    private void OnOpenMapFileClick(object? sender, RoutedEventArgs e) => _viewModel?.OpenSelectedMapFile();

    private async void OnCopyPositionClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.SelectionPositionText is { } text && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void OnPlacementLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MapPlacementRow row } && _viewModel is { } vm)
        {
            vm.Selected = row.Placement;
            if (vm.Is3D)
            {
                vm.FlyToSelection();
            }
            else
            {
                vm.ShowSelectionOnMap();
            }
        }
    }
}
