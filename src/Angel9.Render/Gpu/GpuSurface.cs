using System.Runtime.InteropServices;
using Silk.NET.WebGPU;

namespace Angel9.Render.Gpu;

/// <summary>What kind of native window a surface draws into.</summary>
public enum NativeWindowKind
{
    /// <summary>A Win32 HWND.</summary>
    Win32,

    /// <summary>An X11 window id, with the Display* it belongs to.</summary>
    Xlib,

    /// <summary>A CAMetalLayer* (macOS).</summary>
    MetalLayer,

    /// <summary>A wl_surface*, with the wl_display*.</summary>
    Wayland,
}

/// <param name="Display">The X11 or Wayland display; unused on Windows and macOS.</param>
public readonly record struct NativeWindow(NativeWindowKind Kind, nint Handle, nint Display = 0);

/// <summary>A swap chain on a native window. Configure and present from the render thread.</summary>
public sealed unsafe partial class GpuSurface : IDisposable
{
    private readonly GpuDevice _device;
    private readonly PresentMode[] _presentModes;
    private int _width, _height;
    private bool _vsync = true;
    private bool _configured;

    private GpuSurface(GpuDevice device, Surface* surface, TextureFormat format, PresentMode[] presentModes)
    {
        _device = device;
        Handle = surface;
        Format = format;
        _presentModes = presentModes;
    }

    public Surface* Handle { get; }

    public TextureFormat Format { get; }

    public int Width => _width;

    public int Height => _height;

    /// <summary>The present mode used when not waiting for vertical sync (Immediate, else Mailbox, else FIFO).</summary>
    public PresentMode Unsynced => _presentModes.Contains(PresentMode.Immediate) ? PresentMode.Immediate
        : _presentModes.Contains(PresentMode.Mailbox) ? PresentMode.Mailbox : PresentMode.Fifo;

    /// <exception cref="InvalidOperationException">The window cannot take a surface.</exception>
    public static GpuSurface Create(GpuDevice device, NativeWindow window)
    {
        WebGPU api = device.Api;
        Surface* surface;
        switch (window.Kind)
        {
            case NativeWindowKind.Win32:
                var win32 = new SurfaceDescriptorFromWindowsHWND
                {
                    Chain = new ChainedStruct { SType = SType.SurfaceDescriptorFromWindowsHwnd },
                    Hinstance = (void*)GetModuleHandleW(null),
                    Hwnd = (void*)window.Handle,
                };
                var winDescriptor = new SurfaceDescriptor { NextInChain = (ChainedStruct*)&win32 };
                surface = api.InstanceCreateSurface(device.Instance, &winDescriptor);
                break;
            case NativeWindowKind.Xlib:
                var xlib = new SurfaceDescriptorFromXlibWindow
                {
                    Chain = new ChainedStruct { SType = SType.SurfaceDescriptorFromXlibWindow },
                    Display = (void*)window.Display,
                    Window = (ulong)window.Handle,
                };
                var xDescriptor = new SurfaceDescriptor { NextInChain = (ChainedStruct*)&xlib };
                surface = api.InstanceCreateSurface(device.Instance, &xDescriptor);
                break;
            case NativeWindowKind.MetalLayer:
                var metal = new SurfaceDescriptorFromMetalLayer
                {
                    Chain = new ChainedStruct { SType = SType.SurfaceDescriptorFromMetalLayer },
                    Layer = (void*)window.Handle,
                };
                var metalDescriptor = new SurfaceDescriptor { NextInChain = (ChainedStruct*)&metal };
                surface = api.InstanceCreateSurface(device.Instance, &metalDescriptor);
                break;
            case NativeWindowKind.Wayland:
                var wayland = new SurfaceDescriptorFromWaylandSurface
                {
                    Chain = new ChainedStruct { SType = SType.SurfaceDescriptorFromWaylandSurface },
                    Display = (void*)window.Display,
                    Surface = (void*)window.Handle,
                };
                var waylandDescriptor = new SurfaceDescriptor { NextInChain = (ChainedStruct*)&wayland };
                surface = api.InstanceCreateSurface(device.Instance, &waylandDescriptor);
                break;
            default:
                throw new InvalidOperationException($"Unknown window kind {window.Kind}.");
        }

        if (surface is null)
        {
            throw new InvalidOperationException("The GPU cannot draw into this window.");
        }

        SurfaceCapabilities capabilities = default;
        api.SurfaceGetCapabilities(surface, device.Adapter, &capabilities);
        var formats = new TextureFormat[(int)capabilities.FormatCount];
        for (int i = 0; i < formats.Length; i++)
        {
            formats[i] = capabilities.Formats[i];
        }

        var modes = new PresentMode[(int)capabilities.PresentModeCount];
        for (int i = 0; i < modes.Length; i++)
        {
            modes[i] = capabilities.PresentModes[i];
        }

        api.SurfaceCapabilitiesFreeMembers(capabilities);
        if (formats.Length == 0)
        {
            api.SurfaceRelease(surface);
            throw new InvalidOperationException("The GPU offers no formats for this window.");
        }

        // Stored values go to the screen unchanged, as in the software renderer: prefer 8-bit UNORM.
        TextureFormat format = formats.Contains(TextureFormat.Bgra8Unorm) ? TextureFormat.Bgra8Unorm
            : formats.Contains(TextureFormat.Rgba8Unorm) ? TextureFormat.Rgba8Unorm
            : formats[0];
        return new GpuSurface(device, surface, format, modes);
    }

    /// <summary>(Re)configures for a size and sync mode; cheap when nothing changed.</summary>
    public void Configure(int width, int height, bool vsync)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (_configured && width == _width && height == _height && vsync == _vsync)
        {
            return;
        }

        var configuration = new SurfaceConfiguration
        {
            Device = _device.Device,
            Format = Format,
            Usage = TextureUsage.RenderAttachment,
            AlphaMode = CompositeAlphaMode.Auto,
            Width = (uint)width,
            Height = (uint)height,
            PresentMode = vsync ? PresentMode.Fifo : Unsynced,
        };
        _device.Api.SurfaceConfigure(Handle, &configuration);
        (_width, _height, _vsync, _configured) = (width, height, vsync, true);
    }

    /// <summary>Forces the next <see cref="Configure"/> to reconfigure (after a lost or outdated surface).</summary>
    public void Invalidate() => _configured = false;

    /// <summary>The texture to draw this frame into, or null if the surface needs reconfiguring or is gone.</summary>
    public Texture* Acquire(out SurfaceGetCurrentTextureStatus status)
    {
        SurfaceTexture texture = default;
        _device.Api.SurfaceGetCurrentTexture(Handle, &texture);
        status = texture.Status;
        if (status != SurfaceGetCurrentTextureStatus.Success || texture.Texture is null)
        {
            if (texture.Texture is not null)
            {
                _device.Api.TextureRelease(texture.Texture);
            }

            return null;
        }

        if (texture.Suboptimal)
        {
            _configured = false; // next frame reconfigures
        }

        return texture.Texture;
    }

    public void Present() => _device.Api.SurfacePresent(Handle);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    public void Dispose()
    {
        if (_configured)
        {
            _device.Api.SurfaceUnconfigure(Handle);
        }

        _device.Api.SurfaceRelease(Handle);
    }
}
