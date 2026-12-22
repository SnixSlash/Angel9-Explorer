using Angel9.Formats.Imaging;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <summary>
/// Decodes small previews of textures in the background, the most recently asked for first,
/// so the tiles in view fill in before ones scrolled past. Keeps at most <see cref="MaxKept"/>
/// previews; the oldest are dropped and decoded again if asked for later.
/// </summary>
public sealed class ThumbnailLoader : IDisposable
{
    /// <summary>A preview uses the largest level of at most this many pixels.</summary>
    public const long MaxPixels = 128 * 128;

    public const int MaxKept = 1500;

    private const int Workers = 3;

    private readonly ITextureSource _source;
    private readonly TilingRules _rules;
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly Lock _gate = new();
    private readonly List<TextureRowViewModel> _waiting = [];
    private readonly Queue<TextureRowViewModel> _kept = new();
    private readonly CancellationTokenSource _stop = new();
    private int _running;

    public ThumbnailLoader(ITextureSource source, TilingRules rules)
    {
        _source = source;
        _rules = rules;
    }

    /// <summary>Finishes when nothing is waiting or being decoded; for tests.</summary>
    public Task Idle => _idle.Task;

    private TaskCompletionSource _idle = Completed();

    /// <summary>Asks for a row's preview; it arrives through the row's Thumbnail property.</summary>
    public void Request(TextureRowViewModel row)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            _waiting.Add(row);
            if (_idle.Task.IsCompleted)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (_running < Workers)
            {
                _running++;
                _ = Task.Run(Work);
            }
        }
    }

    public void Dispose() => _stop.Cancel();

    private void Work()
    {
        while (true)
        {
            TextureRowViewModel row;
            lock (_gate)
            {
                if (_waiting.Count == 0 || _stop.IsCancellationRequested)
                {
                    _running--;
                    if (_running == 0)
                    {
                        _waiting.Clear();
                        _idle.TrySetResult();
                    }

                    return;
                }

                // Newest first: those are the tiles in view now.
                row = _waiting[^1];
                _waiting.RemoveAt(_waiting.Count - 1);
            }

            DecodedImage? image = null;
            string? problem = null;
            TextureInfo info = row.Info;
            try
            {
                if (info.Problem is { } why)
                {
                    problem = why;
                }
                else if (!info.Format.CanDecode)
                {
                    problem = $"{info.Format.Name} cannot be shown yet.";
                }
                else if (info.Shape == TextureShape.Cube)
                {
                    // All six faces as a cross, each face small enough that the cross fits a preview.
                    int mip = TextureExport.PreviewMip(info, MaxPixels / (CubeFaces.CrossColumns * CubeFaces.CrossRows));
                    (byte[] rgba, int width, int height) = CubeFaces.DecodeCross(_source, info, mip, _rules);
                    image = Shrink(new DecodedImage(rgba, width, height));
                }
                else
                {
                    int mip = TextureExport.PreviewMip(info, MaxPixels);
                    byte[] rgba = TextureExport.DecodeRgba(_source, info, mip, _rules);
                    image = Shrink(new DecodedImage(rgba, TextureExport.LevelWidth(info, mip), TextureExport.LevelHeight(info, mip)));
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or IOException or ObjectDisposedException)
            {
                problem = ex.Message;
            }

            Deliver(row, image, problem);
        }
    }

    private void Deliver(TextureRowViewModel row, DecodedImage? image, string? problem)
    {
        void Set()
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            row.SetThumbnail(image, problem);
            if (image is null)
            {
                return;
            }

            _kept.Enqueue(row);
            while (_kept.Count > MaxKept)
            {
                _kept.Dequeue().DropThumbnail();
            }
        }

        if (_context is null)
        {
            lock (_gate)
            {
                Set();
            }
        }
        else
        {
            _context.Post(_ => Set(), null);
        }
    }

    /// <summary>The longest side a kept preview has.</summary>
    public const int MaxSide = 128;

    /// <summary>
    /// Averages blocks of pixels so the longer side is at most <see cref="MaxSide"/>. Textures
    /// with a single level would otherwise keep their full size (up to 2048×2048 in real pools).
    /// </summary>
    public static DecodedImage Shrink(DecodedImage image)
    {
        int factor = (Math.Max(image.Width, image.Height) + MaxSide - 1) / MaxSide;
        if (factor <= 1)
        {
            return image;
        }

        int width = Math.Max(1, image.Width / factor), height = Math.Max(1, image.Height / factor);
        byte[] small = new byte[width * height * 4];
        int samples = factor * factor;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int dy = 0; dy < factor; dy++)
                    {
                        int row = ((y * factor) + dy) * image.Width;
                        for (int dx = 0; dx < factor; dx++)
                        {
                            sum += image.Rgba[((row + (x * factor) + dx) * 4) + c];
                        }
                    }

                    small[(((y * width) + x) * 4) + c] = (byte)((sum + (samples / 2)) / samples);
                }
            }
        }

        return new DecodedImage(small, width, height);
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }
}
