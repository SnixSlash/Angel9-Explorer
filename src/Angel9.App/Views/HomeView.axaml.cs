using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>The overview of the open game. Its numbers are refreshed by the window, which also shows the background work in the status bar.</summary>
public partial class HomeView : UserControl
{
    /// <summary>Below this width the background work and recent places go under what the game holds.</summary>
    private const double TwoColumnWidth = 1000;

    public HomeView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => FitColumns(e.NewSize.Width);
    }

    private void FitColumns(double width)
    {
        bool two = width >= TwoColumnWidth;
        ColumnDefinitions columns = HomeColumns.ColumnDefinitions;
        columns[1].Width = new GridLength(two ? 28 : 0);
        columns[2].Width = two ? new GridLength(370) : new GridLength(0);
        Grid.SetColumn(HomeSide, two ? 2 : 0);
        Grid.SetRow(HomeSide, two ? 0 : 1);
        HomeSide.Margin = two ? default : new Thickness(0, 24, 0, 0);
    }

    private HomeViewModel? ViewModel => DataContext as HomeViewModel;

    private async void OnTileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HomeTile tile } && ViewModel is { } home)
        {
            await home.OpenAsync(tile.Action);
        }
    }

    private async void OnLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HomeLink link } && ViewModel is { } home)
        {
            await home.OpenAsync(link.Action);
        }
    }

    private async void OnWorkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HomeWorkRow { Action: { } action } } && ViewModel is { } home)
        {
            await home.OpenAsync(action);
        }
    }
}
