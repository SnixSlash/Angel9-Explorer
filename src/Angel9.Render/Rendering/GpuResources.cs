using System.Runtime.InteropServices;
using Angel9.Render.Gpu;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;
using Buffer = Silk.NET.WebGPU.Buffer;

namespace Angel9.Render.Rendering;

/// <summary>Small helpers over the raw WebGPU calls.</summary>
internal static unsafe class Gpu
{
    /// <summary>A buffer filled with <paramref name="data"/> (padded to 4 bytes, as copies require).</summary>
    public static Buffer* CreateBuffer<T>(GpuDevice device, BufferUsage usage, ReadOnlySpan<T> data, string? label = null)
        where T : unmanaged
    {
        ulong bytes = (ulong)(data.Length * sizeof(T));
        Buffer* buffer = CreateBuffer(device, usage | BufferUsage.CopyDst, Math.Max(16, (bytes + 3) & ~3UL), label);
        Write(device, buffer, 0, data);
        return buffer;
    }

    public static Buffer* CreateBuffer(GpuDevice device, BufferUsage usage, ulong size, string? label = null)
    {
        nint name = label is null ? 0 : Marshal.StringToCoTaskMemUTF8(label);
        try
        {
            var descriptor = new BufferDescriptor { Label = (byte*)name, Usage = usage, Size = (size + 3) & ~3UL };
            return device.Api.DeviceCreateBuffer(device.Device, &descriptor);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>Writes data at a byte offset; the length is padded to a multiple of 4 from a copy if needed.</summary>
    public static void Write<T>(GpuDevice device, Buffer* buffer, ulong offset, ReadOnlySpan<T> data)
        where T : unmanaged
    {
        int bytes = data.Length * sizeof(T);
        if (bytes == 0)
        {
            return;
        }

        if (bytes % 4 == 0)
        {
            fixed (T* pointer = data)
            {
                device.Api.QueueWriteBuffer(device.Queue, buffer, offset, pointer, (nuint)bytes);
            }

            return;
        }

        byte[] padded = new byte[(bytes + 3) & ~3];
        MemoryMarshal.AsBytes(data).CopyTo(padded);
        fixed (byte* pointer = padded)
        {
            device.Api.QueueWriteBuffer(device.Queue, buffer, offset, pointer, (nuint)padded.Length);
        }
    }

    public static void Release(GpuDevice device, Buffer* buffer)
    {
        if (buffer is not null)
        {
            device.Api.BufferDestroy(buffer);
            device.Api.BufferRelease(buffer);
        }
    }
}

/// <summary>A mesh's buffers on the GPU.</summary>
internal sealed unsafe class GpuMesh : IDisposable
{
    private readonly GpuDevice _device;

    public GpuMesh(GpuDevice device, MeshData data)
    {
        _device = device;
        Name = data.Name;
        Lods = data.Lods;
        Bytes = data.ByteSize;
        VertexCount = data.Vertices.Length;
        Vertices = Gpu.CreateBuffer<MeshVertex>(device, BufferUsage.Vertex, data.Vertices, data.Name);
        Indices = Gpu.CreateBuffer<uint>(device, BufferUsage.Index, data.Indices, data.Name);
        Edges = Gpu.CreateBuffer<uint>(device, BufferUsage.Index, data.Edges, data.Name);
    }

    public string Name { get; }

    public IReadOnlyList<MeshLod> Lods { get; }

    public long Bytes { get; }

    public int VertexCount { get; }

    public Buffer* Vertices { get; }

    public Buffer* Indices { get; }

    public Buffer* Edges { get; }

    public void Dispose()
    {
        Gpu.Release(_device, Vertices);
        Gpu.Release(_device, Indices);
        Gpu.Release(_device, Edges);
    }
}

/// <summary>A texture on the GPU with a view of all its levels.</summary>
internal sealed unsafe class GpuTexture : IDisposable
{
    private readonly GpuDevice _device;

    private GpuTexture(GpuDevice device, Texture* texture, TextureView* view, GpuFormat format, long bytes, bool decoded)
    {
        _device = device;
        Texture = texture;
        View = view;
        Format = format;
        Bytes = bytes;
        Decoded = decoded;
    }

    public Texture* Texture { get; }

    public TextureView* View { get; }

    public GpuFormat Format { get; }

    public long Bytes { get; }

    /// <summary>Decoded on the CPU (a format the GPU cannot take as stored).</summary>
    public bool Decoded { get; }

    /// <summary>Creates the texture and copies every level into it.</summary>
    public static GpuTexture Upload(GpuDevice device, PreparedTexture prepared)
    {
        GpuFormat format = prepared.Format;
        var descriptor = new TextureDescriptor
        {
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst,
            Dimension = TextureDimension.Dimension2D,
            Size = new Extent3D((uint)prepared.Width, (uint)prepared.Height, 1),
            Format = format.Format,
            MipLevelCount = (uint)prepared.Levels.Count,
            SampleCount = 1,
        };
        Texture* texture = device.Api.DeviceCreateTexture(device.Device, &descriptor);
        for (int level = 0; level < prepared.Levels.Count; level++)
        {
            int width = prepared.LevelWidth(level), height = prepared.LevelHeight(level);
            byte[] data = prepared.Levels[level];
            var destination = new ImageCopyTexture { Texture = texture, MipLevel = (uint)level, Aspect = TextureAspect.All };
            var layout = new TextureDataLayout { BytesPerRow = (uint)format.RowBytes(width), RowsPerImage = (uint)format.Rows(height) };

            // Block-compressed levels are copied in whole blocks, even below 4×4.
            var extent = new Extent3D((uint)(format.Rows(width) * format.BlockSize), (uint)(format.Rows(height) * format.BlockSize), 1);
            long needed = format.LevelBytes(width, height);
            fixed (byte* pointer = data)
            {
                device.Api.QueueWriteTexture(device.Queue, &destination, pointer, (nuint)Math.Min(needed, data.Length), &layout, &extent);
            }
        }

        var viewDescriptor = new TextureViewDescriptor
        {
            Format = format.Format,
            Dimension = TextureViewDimension.Dimension2D,
            MipLevelCount = (uint)prepared.Levels.Count,
            ArrayLayerCount = 1,
            Aspect = TextureAspect.All,
        };
        TextureView* view = device.Api.TextureCreateView(texture, &viewDescriptor);
        return new GpuTexture(device, texture, view, format, prepared.ByteSize, prepared.Decoded);
    }

    public void Dispose()
    {
        _device.Api.TextureViewRelease(View);
        _device.Api.TextureDestroy(Texture);
        _device.Api.TextureRelease(Texture);
    }
}

/// <summary>A render target the renderer draws into: MSAA colour and depth, resolved into the frame's texture.</summary>
internal sealed unsafe class GpuTargets : IDisposable
{
    private readonly GpuDevice _device;

    public GpuTargets(GpuDevice device, TextureFormat format, int width, int height, int samples)
    {
        _device = device;
        (Format, Width, Height, Samples) = (format, width, height, samples);
        if (samples > 1)
        {
            (Color, ColorView) = Create(format, TextureUsage.RenderAttachment);
        }

        (Depth, DepthView) = Create(TextureFormat.Depth32float, TextureUsage.RenderAttachment);

        (Pointer<Texture>, Pointer<TextureView>) Create(TextureFormat textureFormat, TextureUsage usage)
        {
            var descriptor = new TextureDescriptor
            {
                Usage = usage,
                Dimension = TextureDimension.Dimension2D,
                Size = new Extent3D((uint)width, (uint)height, 1),
                Format = textureFormat,
                MipLevelCount = 1,
                SampleCount = (uint)samples,
            };
            Texture* texture = device.Api.DeviceCreateTexture(device.Device, &descriptor);
            TextureView* view = device.Api.TextureCreateView(texture, null);
            return (new(texture), new(view));
        }
    }

    public TextureFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    public int Samples { get; }

    public Pointer<Texture> Color { get; }

    public Pointer<TextureView> ColorView { get; }

    public Pointer<Texture> Depth { get; }

    public Pointer<TextureView> DepthView { get; }

    public bool Fits(TextureFormat format, int width, int height, int samples) =>
        format == Format && width == Width && height == Height && samples == Samples;

    public void Dispose()
    {
        foreach ((Pointer<Texture> texture, Pointer<TextureView> view) in new[] { (Color, ColorView), (Depth, DepthView) })
        {
            if (view.Value is not null)
            {
                _device.Api.TextureViewRelease(view.Value);
            }

            if (texture.Value is not null)
            {
                _device.Api.TextureDestroy(texture.Value);
                _device.Api.TextureRelease(texture.Value);
            }
        }
    }
}

/// <summary>A native pointer that can sit in fields of managed types and tuples.</summary>
internal readonly unsafe struct Pointer<T>(T* value)
    where T : unmanaged
{
    public T* Value { get; } = value;
}
