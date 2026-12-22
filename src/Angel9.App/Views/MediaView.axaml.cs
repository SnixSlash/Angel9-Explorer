using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Angel9.App.ViewModels;
using Angel9.Formats.Media;

namespace Angel9.App.Views;

/// <summary>
/// The Media tab. Space plays or pauses, Left and Right seek five seconds, Home goes to the
/// start; a double click plays a stream. While shown, a timer keeps the playhead and meters moving.
/// </summary>
public partial class MediaView : UserControl
{
    private readonly DispatcherTimer _timer;

    public MediaView()
    {
        InitializeComponent();
        // Fast enough to show every frame of a 30 fps video; a tick costs well under a millisecond.
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Background, (_, _) => OnTick());
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    private MediaPreviewViewModel? ViewModel => DataContext as MediaPreviewViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private async void OnPlayClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } media)
        {
            await media.PlayPauseAsync();
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e) => ViewModel?.Stop();

    private void OnFrameBackClick(object? sender, RoutedEventArgs e) => ViewModel?.StepFrame(-1);

    private void OnFrameNextClick(object? sender, RoutedEventArgs e) => ViewModel?.StepFrame(1);

    private void OnTick()
    {
        ViewModel?.Tick();
        Video.Update(ViewModel?.Session);
    }

    private async void OnExportFrameClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { IsVideo: true } media || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the frame shown as PNG",
            SuggestedFileName = media.FrameFileName(),
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG image") { Patterns = ["*.png"] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            ShowStatus($"Saved the frame to {await media.ExportFrameAsync(path)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Could not save the frame: {ex.Message}");
        }
    }

    private async void OnStreamDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { CanPlay: true } media)
        {
            await media.PlayPauseAsync();
        }
    }

    private void OnWaveformSeek(object? sender, double seconds) => ViewModel?.SeekTo(seconds);

    private async void OnTrackDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { SelectedTrack: { } track } media)
        {
            await media.PlayTrackAsync(track);
        }
    }

    private async void OnNextTrackClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } media)
        {
            await media.NextTrackAsync();
        }
    }

    private async void OnPreviousTrackClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } media)
        {
            await media.NextTrackAsync(-1);
        }
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { ShowTransport: true } media || e.KeyModifiers != KeyModifiers.None || e.Source is Slider)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space when media.CanPlay:
                e.Handled = true;
                await media.PlayPauseAsync();
                break;
            case Key.Left:
                e.Handled = true;
                media.SeekBy(-5);
                break;
            case Key.Right:
                e.Handled = true;
                media.SeekBy(5);
                break;
            case Key.OemComma when media.IsVideo:
                e.Handled = true;
                media.StepFrame(-1);
                break;
            case Key.OemPeriod when media.IsVideo:
                e.Handled = true;
                media.StepFrame(1);
                break;
            case Key.Home when e.Source is not ListBoxItem:
                e.Handled = true;
                media.SeekTo(0);
                break;
        }
    }

    private async void OnExportWavClick(object? sender, RoutedEventArgs e) => await ExportAsync(AudioFileFormat.Wav, "WAV audio", "wav");

    private async void OnExportOggClick(object? sender, RoutedEventArgs e) => await ExportAsync(AudioFileFormat.Ogg, "Ogg Opus audio", "ogg");

    private async void OnExportXmaClick(object? sender, RoutedEventArgs e) => await ExportAsync(AudioFileFormat.Xma, "XMA2 audio", "xma");

    private async Task ExportAsync(AudioFileFormat format, string kind, string extension)
    {
        if (ViewModel is not { } media || TopLevel.GetTopLevel(this) is not { } top || media.ExportFormat(format) != format)
        {
            return;
        }

        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Export the stream as {kind}",
            SuggestedFileName = $"{media.ExportName()}.{extension}",
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{extension}"] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            ShowStatus($"Writing {Path.GetFileName(path)}…");
            if (await media.ExportSelectedAsync(path, format) is { } written)
            {
                ShowStatus($"Saved {media.SelectedStream?.Name} to {written}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus($"Could not export the stream: {ex.Message}");
        }
    }

    private void ShowStatus(string message)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
        {
            main.Status = message;
        }
    }
}
