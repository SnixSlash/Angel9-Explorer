# Makes the app's icon and logo layers from the brand files in this folder.
# Run with Windows PowerShell 5.1 (it uses WPF's image codecs):
#   powershell -NoProfile -ExecutionPolicy Bypass -File assets\branding\make-app-assets.ps1
# Writes to src\Angel9.App\Assets: angel9.ico (the winged-9 mark, 16-256 px), and angel9-logo-mark.png
# plus angel9-logo-text.png (the wide logo split in two, alpha only, so the app can colour each part
# to suit the light or dark theme).
# With -Banner <full-size dark banner.png> it also writes angel9-banner-dark.png here, 1600 px wide.
param([string]$Banner)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

Add-Type -ReferencedAssemblies PresentationCore, WindowsBase, System.Xaml -TypeDefinition @'
using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static class BrandAssets
{
    // The brand files are one colour on a transparent background, with solid parts at about
    // 97% alpha and faint specks around them. Only the shape (alpha) is kept.
    public static float[] LoadAlpha(string path, out int width, out int height)
    {
        BitmapSource frame;
        using (var stream = File.OpenRead(path))
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        }

        width = frame.PixelWidth;
        height = frame.PixelHeight;
        var pixels = new byte[width * height * 4];
        frame.CopyPixels(pixels, width * 4, 0);
        var alpha = new float[width * height];
        for (int i = 0; i < alpha.Length; i++)
        {
            int a = pixels[(i * 4) + 3];
            alpha[i] = a < 12 ? 0f : Math.Min(1f, a / 248f);
        }

        return alpha;
    }

    // The box holding everything at least a quarter opaque: x, y, width, height.
    public static int[] Bounds(float[] alpha, int width, int height)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (alpha[(y * width) + x] >= 0.25f)
                {
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
            }
        }

        return new[] { minX, minY, maxX - minX + 1, maxY - minY + 1 };
    }

    // Area-averages the source window (left, top, w, h) into outW x outH. Outside the source is empty.
    public static float[] Resample(float[] src, int sw, int sh, double left, double top, double w, double h, int outW, int outH)
    {
        var rows = new float[sh * outW];
        double sx = w / outW;
        for (int y = 0; y < sh; y++)
        {
            for (int ox = 0; ox < outW; ox++)
            {
                double a = left + (ox * sx), b = a + sx, sum = 0;
                for (int i = (int)Math.Floor(a); i < b; i++)
                {
                    double overlap = Math.Min(b, i + 1) - Math.Max(a, i);
                    if (overlap > 0 && i >= 0 && i < sw) sum += overlap * src[(y * sw) + i];
                }

                rows[(y * outW) + ox] = (float)(sum / sx);
            }
        }

        var result = new float[outW * outH];
        double sy = h / outH;
        for (int oy = 0; oy < outH; oy++)
        {
            double a = top + (oy * sy), b = a + sy;
            for (int ox = 0; ox < outW; ox++)
            {
                double sum = 0;
                for (int j = (int)Math.Floor(a); j < b; j++)
                {
                    double overlap = Math.Min(b, j + 1) - Math.Max(a, j);
                    if (overlap > 0 && j >= 0 && j < sh) sum += overlap * rows[(j * outW) + ox];
                }

                result[(oy * outW) + ox] = (float)Math.Min(1.0, sum / sy);
            }
        }

        return result;
    }

    // Straight (not premultiplied) BGRA in one colour.
    public static byte[] Colour(float[] alpha, byte r, byte g, byte b)
    {
        var pixels = new byte[alpha.Length * 4];
        for (int i = 0; i < alpha.Length; i++)
        {
            byte a = (byte)Math.Round(alpha[i] * 255);
            if (a == 0) continue;
            pixels[i * 4] = b; pixels[(i * 4) + 1] = g; pixels[(i * 4) + 2] = r; pixels[(i * 4) + 3] = a;
        }

        return pixels;
    }

    // An opaque picture (the dark banner) area-averaged to the given width, saved as 24-bit PNG.
    public static void ScaleOpaque(string source, string target, int outW)
    {
        BitmapSource frame;
        using (var stream = File.OpenRead(source))
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgr24, null, 0);
        }

        int w = frame.PixelWidth, h = frame.PixelHeight;
        int outH = (int)Math.Round((double)h * outW / w);
        var pixels = new byte[w * h * 3];
        frame.CopyPixels(pixels, w * 3, 0);
        var result = new byte[outW * outH * 3];
        for (int c = 0; c < 3; c++)
        {
            var channel = new float[w * h];
            for (int i = 0; i < channel.Length; i++) channel[i] = pixels[(i * 3) + c] / 255f;
            float[] scaled = Resample(channel, w, h, 0, 0, w, h, outW, outH);
            for (int i = 0; i < scaled.Length; i++) result[(i * 3) + c] = (byte)Math.Round(scaled[i] * 255);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgr24, null, result, outW * 3)));
        using (var stream = File.Create(target)) encoder.Save(stream);
    }

    public static byte[] Png(byte[] bgra, int width, int height)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4)));
        using (var stream = new MemoryStream())
        {
            encoder.Save(stream);
            return stream.ToArray();
        }
    }

    // One icon image as a 32-bit DIB: bottom-up BGRA, then the 1-bit mask (set where fully clear).
    static byte[] Dib(byte[] bgra, int size)
    {
        int maskStride = ((size + 31) / 32) * 4;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(40); writer.Write(size); writer.Write(size * 2);
            writer.Write((short)1); writer.Write((short)32); writer.Write(0);
            writer.Write((size * size * 4) + (maskStride * size));
            writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
            for (int y = size - 1; y >= 0; y--) writer.Write(bgra, y * size * 4, size * 4);
            for (int y = size - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (int x = 0; x < size; x++)
                {
                    if (bgra[(((y * size) + x) * 4) + 3] == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                }

                writer.Write(row);
            }

            writer.Flush();
            return stream.ToArray();
        }
    }

    // Small sizes as DIBs, 256 as PNG: what Windows and every icon reader handle.
    public static byte[] Ico(int[] sizes, byte[][] images)
    {
        var data = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++) data[i] = sizes[i] >= 256 ? Png(images[i], sizes[i], sizes[i]) : Dib(images[i], sizes[i]);
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((short)0); writer.Write((short)1); writer.Write((short)sizes.Length);
            int offset = 6 + (16 * sizes.Length);
            for (int i = 0; i < sizes.Length; i++)
            {
                writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                writer.Write((byte)0); writer.Write((byte)0);
                writer.Write((short)1); writer.Write((short)32);
                writer.Write(data[i].Length); writer.Write(offset);
                offset += data[i].Length;
            }

            foreach (byte[] image in data) writer.Write(image);
            writer.Flush();
            return stream.ToArray();
        }
    }
}
'@

$here = $PSScriptRoot
$out = Join-Path $here '..\..\src\Angel9.App\Assets'
New-Item -ItemType Directory -Force $out | Out-Null
# The brand blue-violet, measured from the solid parts of angel9-lockup.png (the app's accent too).
$r = 0x4B; $g = 0x35; $b = 0xE6

# Icon: the square mark, centred with a little room, at the sizes Windows asks for.
$w = 0; $h = 0
$mark = [BrandAssets]::LoadAlpha((Join-Path $here 'angel9-mark.png'), [ref]$w, [ref]$h)
$box = [BrandAssets]::Bounds($mark, $w, $h)
$side = [Math]::Max($box[2], $box[3]) * 1.04
$left = $box[0] - (($side - $box[2]) / 2)
$top = $box[1] - (($side - $box[3]) / 2)
$sizes = [int[]](16, 20, 24, 32, 40, 48, 64, 128, 256)
$images = foreach ($size in $sizes) {
    , [BrandAssets]::Colour([BrandAssets]::Resample($mark, $w, $h, $left, $top, $side, $side, $size, $size), $r, $g, $b)
}
[IO.File]::WriteAllBytes((Join-Path $out 'angel9.ico'), [BrandAssets]::Ico($sizes, [byte[][]]$images))

# Logo: the wide lockup (one colour), cropped, 192 px high, split between the mark and "Angel9".
$logo = [BrandAssets]::LoadAlpha((Join-Path $here 'angel9-lockup.png'), [ref]$w, [ref]$h)
$box = [BrandAssets]::Bounds($logo, $w, $h)
$split = 790  # an empty column between the wing tip of the 9 (752) and the A (827)
$markPart = $logo.Clone(); $textPart = $logo.Clone()
for ($y = 0; $y -lt $h; $y++) {
    [Array]::Clear($markPart, ($y * $w) + $split, $w - $split)
    [Array]::Clear($textPart, $y * $w, $split)
}
$outH = 192
$outW = [int][Math]::Round($box[2] * $outH / $box[3])
foreach ($part in @(@{ Name = 'angel9-logo-mark.png'; Alpha = $markPart }, @{ Name = 'angel9-logo-text.png'; Alpha = $textPart })) {
    $alpha = [BrandAssets]::Resample($part.Alpha, $w, $h, $box[0], $box[1], $box[2], $box[3], $outW, $outH)
    [IO.File]::WriteAllBytes((Join-Path $out $part.Name), [BrandAssets]::Png([BrandAssets]::Colour($alpha, $r, $g, $b), $outW, $outH))
}

"Wrote angel9.ico ($($sizes -join ', ') px) and the logo layers ($outW x $outH) to $((Resolve-Path $out).Path)"

if ($Banner) {
    [BrandAssets]::ScaleOpaque($Banner, (Join-Path $here 'angel9-banner-dark.png'), 1600)
    "Wrote angel9-banner-dark.png (1600 px wide) from $Banner"
}
