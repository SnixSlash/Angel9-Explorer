using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Angel9.App.ViewModels;

namespace Angel9.App.Controls;

/// <summary>
/// Shows a playing video's frames, scaled to fit and centred, on a checkerboard where the video
/// has alpha. <see cref="Update"/> copies the newest decoded frame in; the Media tab calls it on
/// its timer.
/// </summary>
public sealed class VideoView : Control
{
    private WriteableBitmap? _bitmap;
    private VideoSession? _session;
    private int _version = -1;

    public VideoView() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);

    /// <summary>Copies the session's newest frame, if there is one, and redraws.</summary>
    public unsafe void Update(VideoSession? session)
    {
        if (session != _session)
        {
            _session = session;
            _version = -1;
            _bitmap?.Dispose();
            _bitmap = session is null ? null : new WriteableBitmap(new PixelSize(session.Width, session.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            InvalidateVisual();
        }

        if (session is null || _bitmap is null)
        {
            return;
        }

        using ILockedFramebuffer frame = _bitmap.Lock();
        int bytes = frame.RowBytes * frame.Size.Height;
        if (frame.RowBytes == session.Width * 4 && session.TakeFrame(new Span<byte>((void*)frame.Address, bytes), ref _version))
        {
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_bitmap is not { } bitmap || Bounds.Width < 2 || Bounds.Height < 2)
        {
            return;
        }

        double scale = Math.Min(Bounds.Width / bitmap.PixelSize.Width, Bounds.Height / bitmap.PixelSize.Height);
        double width = bitmap.PixelSize.Width * scale, height = bitmap.PixelSize.Height * scale;
        var target = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        if (_session?.Video.HasAlpha == true)
        {
            // A checkerboard, so transparent parts show as such.
            var light = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
            var dark = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));
            context.FillRectangle(dark, target);
            using (context.PushClip(target))
            {
                for (double y = target.Y; y < target.Bottom; y += 16)
                {
                    for (double x = target.X + (((int)((y - target.Y) / 16) % 2) * 16); x < target.Right; x += 32)
                    {
                        context.FillRectangle(light, new Rect(x, y, 16, 16));
                    }
                }
            }
        }

        context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), target);
    }
}
