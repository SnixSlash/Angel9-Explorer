using System.ComponentModel;
using System.Numerics;
using Avalonia.Controls;
using Avalonia.Input;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>The Model tab's collision and navmesh view: picking, and the legend.</summary>
public partial class MainWindow
{
    private ModelPreviewViewModel? _watchedPreview;

    /// <summary>Called once the window has its view model (from OnDataContextChanged).</summary>
    private void HookPhysics(MainViewModel vm)
    {
        vm.PropertyChanged -= OnMainPropertyChangedForPhysics;
        vm.PropertyChanged += OnMainPropertyChangedForPhysics;
        WatchPreview(vm.SelectedFile?.ModelPreview);
    }

    private void OnMainPropertyChangedForPhysics(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedFile) && sender is MainViewModel vm)
        {
            WatchPreview(vm.SelectedFile?.ModelPreview);
        }
    }

    // Shows the legend tab whenever collision or a navmesh comes up, and leaves it when it goes.
    private void WatchPreview(ModelPreviewViewModel? preview)
    {
        if (ReferenceEquals(preview, _watchedPreview))
        {
            return;
        }

        if (_watchedPreview is not null)
        {
            _watchedPreview.PropertyChanged -= OnPreviewPropertyChanged;
        }

        _watchedPreview = preview;
        if (preview is not null)
        {
            preview.PropertyChanged += OnPreviewPropertyChanged;
            SelectLegendTab(preview.ShowingPhysics);
        }
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelPreviewViewModel.ShowingPhysics) && sender is ModelPreviewViewModel preview)
        {
            SelectLegendTab(preview.ShowingPhysics);
        }
    }

    private void SelectLegendTab(bool physics)
    {
        if (this.FindControl<TabControl>("ModelSideTabs") is not { } tabs || this.FindControl<TabItem>("LegendTab") is not { } legend)
        {
            return;
        }

        if (physics)
        {
            tabs.SelectedItem = legend;
        }
        else if (ReferenceEquals(tabs.SelectedItem, legend))
        {
            tabs.SelectedIndex = tabs.Items.IndexOf(this.FindControl<TabItem>("InfoTab"));
        }
    }

    private void OnModelRayClicked(object? sender, (Vector3 Origin, Vector3 Direction) ray) =>
        (DataContext as MainViewModel)?.SelectedFile?.ModelPreview.Pick(ray.Origin, ray.Direction);

    private void OnLegendDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LegendRowViewModel row })
        {
            (DataContext as MainViewModel)?.SelectedFile?.ModelPreview.ShowOnly(row);
        }
    }
}
